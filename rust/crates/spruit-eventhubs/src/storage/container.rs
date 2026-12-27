//! The one place in Rust that sends requests to storage (decision 0118, point 1).
//!
//! Each try of a request is one call of a [`Sender`]. The senders are in this file, and only they can make the calls of the library that
//! send something. So a layer around a sender meets every request.

use std::future::{self, Future};
use std::pin::pin;
use std::sync::Arc;

use azure_core::http::pager::PagerOptions;
use azure_core::http::{ClientMethodOptions, ClientOptions, Context, RetryOptions, Transport, Url};
use azure_storage_blob::models::{
    BlobClientGetPropertiesOptions, BlobContainerClientListBlobsOptions, ListBlobsResponse,
};
use azure_storage_blob::{BlobContainerClient, BlobContainerClientOptions};
use futures_core::Stream;

use super::Unusable;
use super::answer_error::AnswerError;
use super::answer_head::AnswerHead;
use super::entry_address::EntryAddress;
use super::entry_kind::EntryKind;
use super::list_page::{ListPage, WhichPage};
use super::lookup::Lookup;
use super::page_bounds::MOST_ENTRIES;
use super::wire::{DateClock, Fault, NoClient, Watch, Wire, since_1970};
use crate::retry::StorageMemory;
use crate::retry::run::{NoToken, Sender};
use crate::retry::silence::Hearing;
use crate::retry::steps::TryFailure;

/// A container of a storage account. All requests to it share its connections.
#[derive(Clone)]
pub(crate) struct Container {
    client: Arc<BlobContainerClient>,
}

impl Container {
    /// Nothing is sent yet. `hub` hears once the account's name is found.
    pub(crate) fn at(address: Url, hub: Arc<StorageMemory>) -> Result<Self, NoClient> {
        Self::with(address, Lookup::of_the_system(hub), since_1970)
    }

    pub(super) fn with(address: Url, lookup: Lookup, date: DateClock) -> Result<Self, NoClient> {
        if !matches!(address.scheme(), "http" | "https") {
            return Err(NoClient);
        }
        let transport = Transport::with_policy(Arc::new(Wire::new(lookup, date)?));
        let options = BlobContainerClientOptions {
            client_options: ClientOptions {
                // Spruit's own rule decides about every retry (decision 0072, point 3).
                retry: RetryOptions::none(),
                transport: Some(transport),
                ..ClientOptions::default()
            },
            ..BlobContainerClientOptions::default()
        };
        let client =
            BlobContainerClient::new(address, None, Some(options)).map_err(|_| NoClient)?;
        Ok(Self {
            client: Arc::new(client),
        })
    }

    /// The library's answer, or `None` if it has none. Its error says nothing that `watch` does not know better.
    async fn list(&self, which: &WhichPage, watch: Watch) -> Option<ListBlobsResponse> {
        let options = BlobContainerClientListBlobsOptions {
            marker: which.marker.clone(),
            maxresults: i32::try_from(MOST_ENTRIES).ok(),
            method_options: PagerOptions {
                context: Context::new().with_value(watch),
                ..PagerOptions::default()
            },
            prefix: Some(which.prefix.clone()),
            start_from: which.start_name.clone(),
            ..BlobContainerClientListBlobsOptions::default()
        };
        #[expect(
            clippy::disallowed_methods,
            reason = "this file is the one place that sends"
        )]
        let pages = self.client.list_blobs(Some(options));
        let mut pages = pin!(pages.ok()?.into_pages());
        let answer = future::poll_fn(|context| pages.as_mut().poll_next(context)).await?;
        answer.ok()?.into_model().ok()
    }

    /// Asks for an entry's properties. `watch` hears what came of it, and the library's answer says nothing more.
    async fn ask_for_properties(&self, address: &EntryAddress, watch: Watch) {
        let options = BlobClientGetPropertiesOptions {
            method_options: ClientMethodOptions {
                context: Context::new().with_value(watch),
            },
            ..BlobClientGetPropertiesOptions::default()
        };
        let entry = self.client.blob_client(address.name());
        #[expect(
            clippy::disallowed_methods,
            reason = "this file is the one place that sends"
        )]
        let answer = entry.get_properties(Some(options));
        drop(answer.await);
    }
}

/// What came of a try. What the watch has seen goes before what the library made of the answer.
fn outcome<T>(
    watch: &Watch,
    answer: impl FnOnce() -> Result<T, Unusable>,
) -> Result<Result<T, AnswerError>, TryFailure> {
    let answer = match watch.fault() {
        Some(Fault::Again(failure)) => return Err(failure),
        Some(Fault::Final(why)) => Err(why),
        None => answer(),
    };
    Ok(answer.map_err(|why| AnswerError {
        why,
        head: watch.head(),
    }))
}

/// Sends the request for one page.
pub(crate) struct PageSender {
    pub(crate) container: Container,
    pub(crate) which: WhichPage,
    /// Of the last try.
    watch: Option<Watch>,
}

impl PageSender {
    pub(crate) fn asking(container: Container, which: WhichPage) -> Self {
        Self {
            container,
            which,
            watch: None,
        }
    }

    /// A page that names itself as the next one would be asked for again and again (decision 0111, point 4).
    fn leads_on(&self, page: ListPage) -> Result<ListPage, Unusable> {
        let is_circle = page.next.is_some() && page.next == self.which.marker;
        (!is_circle).then_some(page).ok_or(Unusable::Unexpected)
    }
}

impl Sender for PageSender {
    type Answer = Result<ListPage, AnswerError>;

    fn prepare(&mut self) -> impl Future<Output = Result<(), NoToken>> + Send {
        future::ready(Ok(()))
    }

    fn renew(&mut self) -> impl Future<Output = Result<(), NoToken>> + Send {
        future::ready(Ok(()))
    }

    async fn send(&mut self, hearing: Hearing) -> Result<Self::Answer, TryFailure> {
        let watch = Watch::telling(hearing);
        // Kept before the first wait: nothing below that runs if the try is given up.
        self.watch = Some(watch.clone());
        let page = self.container.list(&self.which, watch.clone()).await;
        outcome(&watch, || {
            page.ok_or(Unusable::Unexpected)
                .and_then(ListPage::try_from)
                .and_then(|page| self.leads_on(page))
        })
    }

    fn head(&self) -> Option<AnswerHead> {
        self.watch.as_ref()?.head()
    }
}

/// Asks whether an entry is a file or a folder.
pub(crate) struct KindSender {
    container: Container,
    address: EntryAddress,
    /// Of the last try.
    watch: Option<Watch>,
}

impl KindSender {
    pub(crate) fn asking(container: Container, address: EntryAddress) -> Self {
        Self {
            container,
            address,
            watch: None,
        }
    }
}

impl Sender for KindSender {
    type Answer = Result<EntryKind, AnswerError>;

    fn prepare(&mut self) -> impl Future<Output = Result<(), NoToken>> + Send {
        future::ready(Ok(()))
    }

    fn renew(&mut self) -> impl Future<Output = Result<(), NoToken>> + Send {
        future::ready(Ok(()))
    }

    async fn send(&mut self, hearing: Hearing) -> Result<Self::Answer, TryFailure> {
        let watch = Watch::telling(hearing);
        // Kept before the first wait, as for a page.
        self.watch = Some(watch.clone());
        self.container
            .ask_for_properties(&self.address, watch.clone())
            .await;
        // Nothing seen and no failure: the library has not sent the request.
        outcome(&watch, || watch.kind().ok_or(Unusable::NoRequest))
    }

    fn head(&self) -> Option<AnswerHead> {
        self.watch.as_ref()?.head()
    }
}
