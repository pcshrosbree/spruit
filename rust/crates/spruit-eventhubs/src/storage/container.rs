//! The one place in Rust that sends requests to storage (decision 0118, point 1).
//!
//! Each try of a request is one call of a [`Sender`]. The senders are in this file, and only they can make the calls of the library that
//! send something. So a layer around a sender meets every request.

use std::future;
use std::pin::pin;
use std::sync::Arc;

use azure_core::http::pager::PagerOptions;
use azure_core::http::{ClientMethodOptions, ClientOptions, Context, RetryOptions, Transport, Url};
use azure_storage_blob::models::{
    BlobClientGetPropertiesOptions, BlobContainerClientListBlobsOptions, ListBlobsResponse,
};
use azure_storage_blob::{BlobContainerClient, BlobContainerClientOptions};
use futures_core::Stream;
use tokio::task::yield_now;

use super::Unusable;
use super::answer_error::AnswerError;
use super::answer_head::AnswerHead;
use super::entry_address::EntryAddress;
use super::entry_kind::EntryKind;
use super::list_page::{ListPage, WhichPage};
use super::lookup::Lookup;
use super::page_bounds::MOST_ENTRIES;
use super::token::Token;
use super::token_keeper::TokenKeeper;
use super::wire::{DateClock, Fault, NoClient, Watch, Wire, since_1970};
use crate::retry::clock::TimeLimit;
use crate::retry::run::{NotReady, Sender};
use crate::retry::silence::Hearing;
use crate::retry::steps::TryFailure;

/// A container of a storage account. All requests to it share its connections.
#[derive(Clone)]
pub(crate) struct Container {
    client: Arc<BlobContainerClient>,
    keeper: Arc<TokenKeeper>,
}

impl Container {
    /// Nothing is sent yet. A token goes with each request, so the address has to be one of `https`. It names no user, and has no query and
    /// no fragment: a signature would stand there (decision 0059, point 4).
    pub(crate) fn at(address: Url, keeper: Arc<TokenKeeper>) -> Result<Self, NoClient> {
        let names_a_user = !address.username().is_empty() || address.password().is_some();
        let has_more = address.query().is_some() || address.fragment().is_some();
        if address.scheme() != "https" || names_a_user || has_more {
            return Err(NoClient);
        }
        let lookup = Lookup::of_the_system(Arc::clone(keeper.hub()));
        Self::with(address, keeper, lookup, since_1970)
    }

    /// Takes `http` too: a server in a test has no certificate.
    pub(super) fn with(
        address: Url,
        keeper: Arc<TokenKeeper>,
        lookup: Lookup,
        date: DateClock,
    ) -> Result<Self, NoClient> {
        let transport = Transport::with_policy(Arc::new(Wire::new(&address, lookup, date)?));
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
            keeper,
        })
    }

    /// The library's answer, or `None` if it has none. Its error says nothing that the watch in the context does not know better.
    async fn list(
        &self,
        which: &WhichPage,
        context: Context<'static>,
    ) -> Option<ListBlobsResponse> {
        let options = BlobContainerClientListBlobsOptions {
            marker: which.marker.clone(),
            maxresults: i32::try_from(MOST_ENTRIES).ok(),
            method_options: PagerOptions {
                context,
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

    /// Asks for an entry's properties. The watch in the context hears what came of it, and the library's answer says nothing more.
    async fn ask_for_properties(&self, address: &EntryAddress, context: Context<'static>) {
        let options = BlobClientGetPropertiesOptions {
            method_options: ClientMethodOptions { context },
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

/// What the present try of a request needs and sees.
#[derive(Default)]
struct Attempt {
    token: Option<Token>,
    /// It had run out already when it came, and so had the one before it. The try goes out with it, unless storage refuses it before that or
    /// another one takes its place.
    has_come_too_old: bool,
    /// Of the last try.
    watch: Option<Watch>,
}

impl Attempt {
    /// Looks for the token of the try: before the strategy is asked how long to wait, and once more after the wait, before it is asked whether
    /// the try may go. After that, the try goes out with what it has.
    ///
    /// A token that has already run out when it comes is fetched once more, and the next one is taken as it is (decision 0124, point 4). That
    /// happens at once: a circuit breaker can hold the fetch back until a request is over that it has let through, so the strategy hears of
    /// the request only when its token is there (decision 0090, point 5).
    async fn looks_for_a_token(
        &mut self,
        container: &Container,
        limit: TimeLimit,
    ) -> Result<(), NotReady> {
        let keeper = &container.keeper;
        if self.has_come_too_old && self.token.as_ref().is_some_and(|token| keeper.holds(token)) {
            return Ok(());
        }
        for is_second in [false, true] {
            if is_second {
                // Whoever polls this sees now that the request is over, if it is. Then nobody hears of a second fetch (decision 0126, point 3).
                yield_now().await;
            }
            let token = keeper.token(limit).await?;
            // Not whether it is good: another request can hear at any moment that storage has refused it.
            self.has_come_too_old = keeper.has_run_out(&token);
            self.token = Some(token);
            if !self.has_come_too_old {
                break;
            }
        }
        Ok(())
    }

    /// What goes with the try, down to our own HTTP client. The library sees no token.
    fn begins(&mut self, hearing: Hearing) -> (Context<'static>, Watch) {
        // The next try looks for another one.
        self.has_come_too_old = false;
        let watch = Watch::telling(hearing);
        // Kept before the first wait: nothing after that runs if the try is given up.
        self.watch = Some(watch.clone());
        let mut context = Context::new().with_value(watch.clone());
        if let Some(token) = &self.token {
            context = context.with_value(token.clone());
        }
        (context, watch)
    }

    /// What came of the try. What the watch has seen goes before what the library made of the answer.
    fn ends<T>(
        watch: &Watch,
        answer: impl FnOnce() -> Result<T, Unusable>,
    ) -> Result<Result<T, AnswerError>, TryFailure> {
        let answer = match watch.fault() {
            Some(Fault::Again(failure)) => return Err(failure),
            Some(Fault::Final(why)) => Err(why),
            None => answer(),
        };
        let head = watch.head();
        Ok(answer.map_err(|why| AnswerError { why, head }))
    }

    fn head(&self) -> Option<AnswerHead> {
        self.watch.as_ref()?.head()
    }
}

/// Sends the request for one page.
pub(crate) struct PageSender {
    pub(crate) container: Container,
    pub(crate) which: WhichPage,
    attempt: Attempt,
}

impl PageSender {
    pub(crate) fn asking(container: Container, which: WhichPage) -> Self {
        Self {
            container,
            which,
            attempt: Attempt::default(),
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

    async fn prepare(&mut self, limit: TimeLimit) -> Result<(), NotReady> {
        self.attempt.looks_for_a_token(&self.container, limit).await
    }

    async fn renew(&mut self, limit: TimeLimit) -> Result<(), NotReady> {
        self.attempt.looks_for_a_token(&self.container, limit).await
    }

    async fn send(&mut self, hearing: Hearing) -> Result<Self::Answer, TryFailure> {
        let (context, watch) = self.attempt.begins(hearing);
        let page = self.container.list(&self.which, context).await;
        Attempt::ends(&watch, || {
            page.ok_or(Unusable::Unexpected)
                .and_then(ListPage::try_from)
                .and_then(|page| self.leads_on(page))
        })
    }

    fn head(&self) -> Option<AnswerHead> {
        self.attempt.head()
    }
}

/// What a refusal says to the question about an entry. After a 404 it has gone since it was listed, whatever the error code is.
fn gone_if_not_found(error: AnswerError) -> AnswerError {
    let is_gone = error.head.is_some_and(|head| head.status == 404);
    AnswerError {
        why: if is_gone { Unusable::Gone } else { error.why },
        ..error
    }
}

/// Asks whether an entry is a file or a folder.
pub(crate) struct KindSender {
    container: Container,
    address: EntryAddress,
    attempt: Attempt,
}

impl KindSender {
    pub(crate) fn asking(container: Container, address: EntryAddress) -> Self {
        Self {
            container,
            address,
            attempt: Attempt::default(),
        }
    }
}

impl Sender for KindSender {
    type Answer = Result<EntryKind, AnswerError>;

    async fn prepare(&mut self, limit: TimeLimit) -> Result<(), NotReady> {
        self.attempt.looks_for_a_token(&self.container, limit).await
    }

    async fn renew(&mut self, limit: TimeLimit) -> Result<(), NotReady> {
        self.attempt.looks_for_a_token(&self.container, limit).await
    }

    async fn send(&mut self, hearing: Hearing) -> Result<Self::Answer, TryFailure> {
        let (context, watch) = self.attempt.begins(hearing);
        self.container
            .ask_for_properties(&self.address, context)
            .await;
        // Nothing seen and no failure: the library has not sent the request.
        let said = Attempt::ends(&watch, || watch.kind().ok_or(Unusable::NoRequest))?;
        Ok(said.map_err(gone_if_not_found))
    }

    fn head(&self) -> Option<AnswerHead> {
        self.attempt.head()
    }
}
