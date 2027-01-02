//! The one place in Rust that sends requests to storage (decision 0118, point 1).
//!
//! Each try of a request is one call of a [`Sender`]. The senders are in this file, and only they can make the calls of the library that
//! send something. So a layer around a sender meets every request.

use std::future;
use std::num::NonZero;
use std::pin::pin;
use std::sync::Arc;

use azure_core::http::pager::PagerOptions;
use azure_core::http::{
    ClientMethodOptions, ClientOptions, Context, Etag, RetryOptions, Transport, Url,
};
use azure_storage_blob::models::{
    BlobClientDownloadOptions, BlobClientGetPropertiesOptions, BlobContainerClientListBlobsOptions,
    HttpRange, ListBlobsResponse,
};
use azure_storage_blob::{BlobContainerClient, BlobContainerClientOptions};
use futures_core::Stream;

use super::Unusable;
use super::answer_error::AnswerError;
use super::answer_head::AnswerHead;
use super::arrived::{Arrived, Missing};
use super::entry_address::EntryAddress;
use super::entry_kind::EntryKind;
use super::file_part::FilePart;
use super::held_place::HeldPlace;
use super::list_page::{ListPage, WhichPage};
use super::lookup::Lookup;
use super::page_bounds::MOST_ENTRIES;
use super::progress::Progress;
use super::token_desk::{GoesOut, Need, Own};
use super::token_keeper::TokenKeeper;
use super::wire::{Fault, NoClient, Watch, Wire};
use crate::date_clock::{DateClock, since_1970};
use crate::retry::RetryFailure;
use crate::retry::clock::TimeLimit;
use crate::retry::run::{NotReady, Sender};
use crate::retry::silence::Hearing;
use crate::retry::steps::TryFailure;
use crate::setting::{SettingFault, check_address};

/// Why there is no container at an address.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum NoContainer {
    /// Spruit does not take the address.
    Address(SettingFault),
    /// The address is right, and no client could be made for it.
    Client,
}

/// A container of a storage account. All requests to it share its connections.
#[derive(Clone)]
pub(crate) struct Container {
    client: Arc<BlobContainerClient>,
    keeper: Arc<TokenKeeper>,
}

impl Container {
    /// Takes the address as the program gave it. Nothing is sent yet. A token goes with each request, so the address has to be one of `https`.
    /// It has nothing in it where a signature could stand (decision 0059, points 4 and 5).
    pub(crate) fn at(address: &str, keeper: Arc<TokenKeeper>) -> Result<Self, NoContainer> {
        check_address(address).map_err(NoContainer::Address)?;
        // The characters are right by now. A host of numbers can still be one that no address has.
        let address = Url::parse(address).map_err(|_| NoContainer::Address(SettingFault::Host))?;
        // The text has shown all this. It is looked at once more in what the requests go to.
        let names_a_user = !address.username().is_empty() || address.password().is_some();
        let has_more = address.query().is_some() || address.fragment().is_some();
        if address.scheme() != "https" || names_a_user || has_more {
            return Err(NoContainer::Client);
        }
        let lookup = Lookup::of_the_system(Arc::clone(keeper.hub()));
        Self::with(address, keeper, lookup, since_1970).map_err(|NoClient| NoContainer::Client)
    }

    /// Checks nothing of the address, and takes `http` too: a server in a test has no certificate. Beside the tests, only `at` calls this.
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
        let context = match &which.marker {
            Some(marker) => context.with_value(marker.clone()),
            None => context,
        };
        let options = BlobContainerClientListBlobsOptions {
            // The library would log it. Our own HTTP client adds it to the address.
            marker: None,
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

    /// Asks for what is missing of a part of a file with one request, on the condition that the file is still the listed one. The bytes go to those that have
    /// come before, and what the library says of them counts for nothing.
    async fn ask_for(&self, missing: &Missing, context: Context<'static>) {
        let part = &missing.part;
        // The library divides what is longer than this into several requests.
        let one_request = usize::try_from(part.length).ok().and_then(NonZero::new);
        if one_request.is_none() {
            return;
        }
        let options = BlobClientDownloadOptions {
            // In quotes, also if it is a star: without them, that would mean any version.
            if_match: Some(Etag::from(format!("\"{}\"", part.etag))),
            method_options: ClientMethodOptions {
                context: context.with_value(missing.clone()),
            },
            parallel: Some(NonZero::<usize>::MIN),
            partition_size: one_request,
            range: Some(HttpRange::new(part.first, part.length)),
            ..BlobClientDownloadOptions::default()
        };
        let file = self.client.blob_client(part.address.name());
        #[expect(
            clippy::disallowed_methods,
            reason = "this file is the one place that sends"
        )]
        let answer = file.download(Some(options));
        drop(answer.await);
    }
}

/// What came of a try: the library's answer, or why there can be another one.
type Said<T> = Result<Result<T, AnswerError>, TryFailure>;

/// What the present try of a request needs and sees.
#[derive(Default)]
struct Attempt {
    /// What it remembers of its last look at the token that is held.
    own: Option<Own>,
    place: HeldPlace,
    /// Of the last try.
    watch: Option<Watch>,
    /// The last try went out with a token that had run out, or that storage had refused to another request.
    went_out_with_a_bad_one: bool,
    /// The request has had its one more try after such a token was refused.
    has_had_its_chance: bool,
}

impl Attempt {
    /// Looks for the token of the try before the strategy is asked how long to wait.
    ///
    /// A circuit breaker can hold the fetch of a token back until a request is over that it has let through. So the strategy hears of the request
    /// only when its token is there (decision 0090, point 5).
    async fn prepares(&mut self, container: &Container, limit: TimeLimit) -> Result<(), NotReady> {
        // If this try has been here before, the strategy has said no to it since then.
        if let Some(own) = &mut self.own {
            own.heard_a_no = true;
        }
        self.looks_for_a_token(container, Need::Fresh, limit).await
    }

    /// Looks once more after the wait, before the strategy is asked whether the try may go. After that, nothing is fetched for this try.
    async fn renews(&mut self, container: &Container, limit: TimeLimit) -> Result<(), NotReady> {
        self.looks_for_a_token(container, Need::Good, limit).await
    }

    async fn looks_for_a_token(
        &mut self,
        container: &Container,
        need: Need,
        limit: TimeLimit,
    ) -> Result<(), NotReady> {
        let keeper = &container.keeper;
        keeper.token(need, &mut self.own, limit, &self.place).await
    }

    /// What goes with the try, down to our own HTTP client. The library sees no token.
    ///
    /// The strategy's `may_send` can have taken long. So the token is the one that is held now, and one look says whether it is still good (decision 0146).
    fn begins(&mut self, container: &Container, hearing: Hearing) -> (Context<'static>, Watch) {
        let watch = Watch::telling(hearing);
        // Kept before the first wait: nothing after that runs if the try is given up.
        self.watch = Some(watch.clone());
        let mut context = Context::new().with_value(watch.clone());
        // The next try looks afresh.
        self.own = None;
        if let Some(GoesOut { token, is_good }) = container.keeper.try_goes_out() {
            self.went_out_with_a_bad_one = !is_good;
            context = context.with_value(token);
        }
        (context, watch)
    }

    /// What came of the try. What the watch has seen goes before what the library made of the answer.
    fn ends<T>(watch: &Watch, answer: impl FnOnce() -> Result<T, Unusable>) -> Said<T> {
        let answer = match watch.fault() {
            Some(Fault::Again(failure)) => return Err(failure),
            Some(Fault::Final(why)) => Err(why),
            None => answer(),
        };
        let head = watch.head();
        Ok(answer.map_err(|why| AnswerError { why, head }))
    }

    /// If storage refuses a token that was known to be bad as the try went out, a new one is all that the request needs. So the try has failed with "no
    /// token", and there can be another one, once for each request (decision 0133, point 8, and decision 0146, point 3).
    fn has_one_more_chance<T>(&mut self, said: Said<T>) -> Said<T> {
        let is_refused = |error: &AnswerError| {
            error.why == Unusable::Refused && error.head.is_some_and(|head| head.status == 401)
        };
        let is_refused = matches!(&said, Ok(Err(error)) if is_refused(error));
        if !is_refused || !self.went_out_with_a_bad_one || self.has_had_its_chance {
            return said;
        }
        self.has_had_its_chance = true;
        // A wait that storage names with it doesn't count: the refusal is about the token.
        Err(TryFailure {
            why: RetryFailure::NoToken,
            http_status: None,
            requested_wait: None,
        })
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
        self.attempt.prepares(&self.container, limit).await
    }

    async fn renew(&mut self, limit: TimeLimit) -> Result<(), NotReady> {
        self.attempt.renews(&self.container, limit).await
    }

    async fn send(&mut self, hearing: Hearing) -> Result<Self::Answer, TryFailure> {
        let (context, watch) = self.attempt.begins(&self.container, hearing);
        let page = self.container.list(&self.which, context).await;
        let said = Attempt::ends(&watch, || {
            page.ok_or(Unusable::Unexpected)
                .and_then(ListPage::try_from)
                .and_then(|page| self.leads_on(page))
        });
        self.attempt.has_one_more_chance(said)
    }

    fn head(&self) -> Option<AnswerHead> {
        self.attempt.head()
    }

    fn place(&self) -> HeldPlace {
        self.attempt.place.clone()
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
        self.attempt.prepares(&self.container, limit).await
    }

    async fn renew(&mut self, limit: TimeLimit) -> Result<(), NotReady> {
        self.attempt.renews(&self.container, limit).await
    }

    async fn send(&mut self, hearing: Hearing) -> Result<Self::Answer, TryFailure> {
        let (context, watch) = self.attempt.begins(&self.container, hearing);
        self.container
            .ask_for_properties(&self.address, context)
            .await;
        // Nothing seen and no failure: the library has not sent the request.
        let said = Attempt::ends(&watch, || watch.kind().ok_or(Unusable::NoRequest));
        let said = self.attempt.has_one_more_chance(said)?;
        Ok(said.map_err(gone_if_not_found))
    }

    fn head(&self) -> Option<AnswerHead> {
        self.attempt.head()
    }

    fn place(&self) -> HeldPlace {
        self.attempt.place.clone()
    }
}

/// Asks for a part of a file. Each further try asks only for the bytes that do not count yet.
pub(crate) struct PartSender {
    container: Container,
    part: FilePart,
    arrived: Arrived,
    attempt: Attempt,
}

impl PartSender {
    /// `progress` hears of what comes.
    pub(super) fn asking(container: Container, part: FilePart, progress: Progress) -> Self {
        Self {
            container,
            arrived: Arrived::none_of(part.length, progress),
            part,
            attempt: Attempt::default(),
        }
    }

    /// Where the bytes are that count if the request fails.
    pub(super) fn arrived(&self) -> Arrived {
        self.arrived.clone()
    }
}

impl Sender for PartSender {
    type Answer = Result<Vec<u8>, AnswerError>;

    async fn prepare(&mut self, limit: TimeLimit) -> Result<(), NotReady> {
        self.attempt.prepares(&self.container, limit).await
    }

    async fn renew(&mut self, limit: TimeLimit) -> Result<(), NotReady> {
        self.attempt.renews(&self.container, limit).await
    }

    async fn send(&mut self, hearing: Hearing) -> Result<Self::Answer, TryFailure> {
        let (context, watch) = self.attempt.begins(&self.container, hearing);
        let missing = self.arrived.missing_of(&self.part);
        self.container.ask_for(&missing, context).await;
        // No whole part and no failure: the library has not sent the request.
        let said = Attempt::ends(&watch, || {
            self.arrived.takes_whole().ok_or(Unusable::NoRequest)
        });
        self.attempt.has_one_more_chance(said)
    }

    fn head(&self) -> Option<AnswerHead> {
        self.attempt.head()
    }

    fn place(&self) -> HeldPlace {
        self.attempt.place.clone()
    }
}
