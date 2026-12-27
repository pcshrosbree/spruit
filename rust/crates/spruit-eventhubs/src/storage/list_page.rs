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
use super::page_bounds::MOST_ENTRIES;
use super::wire::{Fault, NoClient, Watch, Wire};
use crate::retry::run::{NoToken, Sender};
use crate::retry::silence::Hearing;
use crate::retry::steps::TryFailure;

/// A container of a storage account. All requests to it share its connections.
#[derive(Clone)]
pub(crate) struct Container {
    client: Arc<BlobContainerClient>,
}

impl Container {
    /// Nothing is sent yet.
    pub(crate) fn at(address: Url) -> Result<Self, NoClient> {
        if !matches!(address.scheme(), "http" | "https") {
            return Err(NoClient);
        }
        let transport = Transport::with_policy(Arc::new(Wire::new()?));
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

/// Sends the request for one page.
pub(crate) struct PageSender {
    pub(crate) container: Container,
    pub(crate) which: WhichPage,
}

impl Sender for PageSender {
    type Answer = Result<ListPage, NoPage>;

    fn prepare(&mut self) -> impl Future<Output = Result<(), NoToken>> + Send {
        future::ready(Ok(()))
    }

    fn renew(&mut self) -> impl Future<Output = Result<(), NoToken>> + Send {
        future::ready(Ok(()))
    }

    async fn send(&mut self, hearing: Hearing) -> Result<Self::Answer, TryFailure> {
        let watch = Watch::telling(hearing);
        let page = self.container.list(&self.which, watch.clone()).await;
        match watch.fault() {
            Some(Fault::Again(why)) => Err(TryFailure {
                why,
                http_status: None,
                requested_wait: None,
            }),
            Some(Fault::Final(no_page)) => Ok(Err(no_page)),
            None => Ok(page.ok_or(NoPage::NotAListing).and_then(ListPage::try_from)),
        }
    }
}
