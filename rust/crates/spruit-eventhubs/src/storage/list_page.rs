//! One page of the list of files in a container.

use std::future::{self, Future};
use std::pin::pin;
use std::sync::Arc;

use azure_core::http::pager::PagerOptions;
use azure_core::http::{ClientOptions, Context, RetryOptions, Transport, Url};
use azure_storage_blob::models::{
    AccessTier, BlobContainerClientListBlobsOptions, BlobItem, ListBlobsResponse,
};
use azure_storage_blob::{BlobContainerClient, BlobContainerClientOptions};
use futures_core::Stream;

use super::NoPage;
use super::answer_head::AnswerHead;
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
        let mut pages = pin!(self.client.list_blobs(Some(options)).ok()?.into_pages());
        let answer = future::poll_fn(|context| pages.as_mut().poll_next(context)).await?;
        answer.ok()?.into_model().ok()
    }
}

/// Which page of a listing.
#[derive(Debug, Clone, Default)]
pub(crate) struct WhichPage {
    /// The names begin with it.
    pub(crate) prefix: String,
    /// The listing begins at this name.
    pub(crate) start_name: Option<String>,
    /// Where the page before this one said that it begins. `None` for the first one.
    pub(crate) marker: Option<String>,
}

/// One page of a listing. Folders are among its entries.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct ListPage {
    pub(crate) entries: Vec<Entry>,
    /// The marker of the next page. `None` if this is the last one.
    pub(crate) next: Option<String>,
}

/// What a listing says of a file, or of a folder.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct Entry {
    pub(crate) name: String,
    /// How many bytes it has. A folder has none.
    pub(crate) length: Option<u64>,
    /// Without its quotes. `None` too if they stand in the wrong place.
    pub(crate) etag: Option<String>,
    /// It is in the archive tier, from which nothing can be read.
    pub(crate) is_archived: bool,
}

impl TryFrom<ListBlobsResponse> for ListPage {
    type Error = NoPage;

    fn try_from(page: ListBlobsResponse) -> Result<Self, NoPage> {
        Ok(Self {
            entries: page
                .blob_items
                .into_iter()
                .map(Entry::try_from)
                .collect::<Result<_, _>>()?,
            next: page.next_marker.filter(|marker| !marker.is_empty()),
        })
    }
}

impl TryFrom<BlobItem> for Entry {
    type Error = NoPage;

    fn try_from(item: BlobItem) -> Result<Self, NoPage> {
        let name = item.name.ok_or(NoPage::NotAListing)?;
        let properties = item.properties.unwrap_or_default();
        Ok(Self {
            name,
            length: properties.content_length,
            etag: properties
                .etag
                .and_then(|etag| without_quotes(etag.as_ref())),
            is_archived: matches!(properties.access_tier, Some(AccessTier::Archive)),
        })
    }
}

/// Storage writes an ETag with a pair of quotes or without. One with a quote anywhere else is half understood, so it guards nothing.
fn without_quotes(etag: &str) -> Option<String> {
    let inside = etag
        .strip_prefix('"')
        .and_then(|rest| rest.strip_suffix('"'))
        .unwrap_or(etag);
    (!inside.is_empty() && !inside.contains('"')).then(|| inside.to_owned())
}

/// Storage has answered, and there is no page.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct PageError {
    pub(crate) why: NoPage,
    /// `None` if the request did not go out.
    pub(crate) head: Option<AnswerHead>,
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
    fn leads_on(&self, page: ListPage) -> Result<ListPage, NoPage> {
        let is_circle = page.next.is_some() && page.next == self.which.marker;
        (!is_circle).then_some(page).ok_or(NoPage::NotAListing)
    }
}

impl Sender for PageSender {
    type Answer = Result<ListPage, PageError>;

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
        let page = match watch.fault() {
            Some(Fault::Again(failure)) => return Err(failure),
            Some(Fault::Final(why)) => Err(why),
            None => page
                .ok_or(NoPage::NotAListing)
                .and_then(ListPage::try_from)
                .and_then(|page| self.leads_on(page)),
        };
        Ok(page.map_err(|why| PageError {
            why,
            head: watch.head(),
        }))
    }

    fn head(&self) -> Option<AnswerHead> {
        self.watch.as_ref()?.head()
    }
}
