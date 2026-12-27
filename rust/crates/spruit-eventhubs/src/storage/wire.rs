//! Spruit's own HTTP client below Microsoft's library.
//!
//! The library's own one has time limits of its own and does not say which step has failed. This one sends each request once and has no
//! time limit: the task around the request has them all.

use std::future::Future;
use std::pin::Pin;
use std::sync::{Arc, OnceLock};
use std::time::{Duration, SystemTime};

use azure_core::error::ErrorKind;
use azure_core::http::headers::Headers;
use azure_core::http::policies::{Policy, PolicyResult};
use azure_core::http::{AsyncRawResponse, Context, Request, StatusCode};
use reqwest::{Client, ClientBuilder, redirect};

use super::NoPage;
use super::answer_head::AnswerHead;
use super::lookup::{Lookup, NameNotFound};
use super::page_bounds::{self, MOST_BYTES};
use super::page_shape;
use crate::retry::RetryFailure;
use crate::retry::silence::Hearing;
use crate::retry::steps::TryFailure;

/// The address is not one of HTTP, or the HTTP client cannot be made, as when the system's encryption is not there.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct NoClient;

/// Why a try has brought no page.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum Fault {
    /// Another try can help.
    Again(TryFailure),
    /// None would.
    Final(NoPage),
}

/// Goes with one try through the library, down to the HTTP client, and brings back what that one has seen.
#[derive(Debug, Clone)]
pub(super) struct Watch {
    hearing: Hearing,
    fault: Arc<OnceLock<Fault>>,
    head: Arc<OnceLock<AnswerHead>>,
}

impl Watch {
    pub(super) fn telling(hearing: Hearing) -> Self {
        Self {
            hearing,
            fault: Arc::default(),
            head: Arc::default(),
        }
    }

    pub(super) fn fault(&self) -> Option<Fault> {
        self.fault.get().copied()
    }

    /// `None` as long as no whole head has come in time.
    pub(super) fn head(&self) -> Option<AnswerHead> {
        self.head.get().copied()
    }
}

/// Says how long 1970 is ago. Storage can name a date until which it asks to wait, and tokio's clock knows no dates.
pub(super) type DateClock = fn() -> Duration;

/// The last step of the library's pipeline.
#[derive(Debug)]
pub(super) struct Wire {
    client: Client,
    since_1970: DateClock,
}

impl Wire {
    pub(super) fn new(lookup: Lookup, since_1970: DateClock) -> Result<Self, NoClient> {
        let client = with_our_encryption(Client::builder())
            // A program can turn on any of these for all that use this HTTP client: by a Cargo feature, or by its environment.
            .no_gzip()
            .no_brotli()
            .no_zstd()
            .no_deflate()
            .no_hickory_dns()
            .dns_resolver(lookup)
            .no_proxy()
            .http1_only()
            // What would send a request again, or another one.
            .redirect(redirect::Policy::none())
            .retry(reqwest::retry::never());
        let client = without_time_limit(client).build().map_err(|_| NoClient)?;
        Ok(Self { client, since_1970 })
    }

    async fn answer(&self, context: &Context<'_>, request: &Request) -> PolicyResult {
        let watch = context
            .value::<Watch>()
            .ok_or_else(|| ErrorKind::Other.into_error())?;
        match self.page(request, watch).await {
            // The library needs none of the headers.
            Ok(page) => Ok(AsyncRawResponse::from_bytes(
                StatusCode::Ok,
                Headers::new(),
                page,
            )),
            Err(fault) => {
                // A second request of the same try does not change what the first one has seen.
                watch.fault.get_or_init(|| fault);
                Err(ErrorKind::Io.into_error())
            }
        }
    }

    /// Sends the request once and reads its page.
    async fn page(&self, request: &Request, watch: &Watch) -> Result<Vec<u8>, Fault> {
        let body = self.body(request, watch).await;
        // It is known what came of the try. What is done with that is no silence of storage, however long it takes.
        watch.hearing.stands_still();
        let page = body?;
        page_bounds::check(&page)
            .and_then(|()| page_shape::check(&page))
            .map_err(Fault::Final)?;
        Ok(page)
    }

    async fn body(&self, request: &Request, watch: &Watch) -> Result<Vec<u8>, Fault> {
        let mut to_send = self.client.get(request.url().clone());
        for (name, value) in request.headers().iter() {
            to_send = to_send.header(name.as_str(), value.as_str());
        }
        let mut answer = to_send.send().await.map_err(|error| why(&error))?;
        let head = AnswerHead::of(answer.status().as_u16(), answer.headers());
        watch.hearing.begins_anew();
        if !watch.hearing.was_too_long() {
            watch.head.get_or_init(|| head);
        }
        // Nobody reads the text of a failure, or waits for it.
        if head.status != 200 {
            let failure = head.failure(answer.headers(), (self.since_1970)());
            // Another success, such as 204, is no refusal. But it brings no listing (decision 0104, point 8).
            let no_page = if answer.status().is_success() {
                NoPage::NotAListing
            } else {
                NoPage::Refused
            };
            return Err(failure.map_or(Fault::Final(no_page), Fault::Again));
        }
        let mut page = Vec::new();
        while let Some(piece) = answer.chunk().await.map_err(|error| why(&error))? {
            watch.hearing.begins_anew();
            if piece.len() > MOST_BYTES.saturating_sub(page.len()) {
                return Err(Fault::Final(NoPage::TooLarge));
            }
            page.try_reserve(piece.len())
                .map_err(|_| Fault::Final(NoPage::NoMemory))?;
            page.extend_from_slice(&piece);
        }
        Ok(page)
    }
}

/// What Windows brings, also if the program has turned on `rustls` for this HTTP client (decision 0099, point 3).
#[cfg(windows)]
fn with_our_encryption(client: ClientBuilder) -> ClientBuilder {
    client.tls_backend_native()
}

/// `rustls`, also if the program has turned on what the system brings. The calculations are done by `aws-lc` (decision 0099, point 3), or by
/// another library if the program has installed one for its whole process.
#[cfg(not(windows))]
fn with_our_encryption(client: ClientBuilder) -> ClientBuilder {
    client.tls_backend_rustls()
}

/// On Linux, the HTTP client would let the system close a connection whose bytes nobody confirms.
#[cfg(target_os = "linux")]
fn without_time_limit(client: ClientBuilder) -> ClientBuilder {
    client.tcp_user_timeout(None)
}

#[cfg(not(target_os = "linux"))]
fn without_time_limit(client: ClientBuilder) -> ClientBuilder {
    client
}

/// Only the kind of the error counts. Its text can hold an address.
pub(super) fn why(error: &reqwest::Error) -> Fault {
    let why = if error.is_builder() {
        return Fault::Final(NoPage::NoRequest);
    } else if NameNotFound::is_below(error) {
        RetryFailure::HostNotFound
    } else if error.is_connect() {
        RetryFailure::NoConnection
    } else {
        RetryFailure::BrokenOff
    };
    Fault::Again(TryFailure {
        why,
        http_status: None,
        requested_wait: None,
    })
}

/// The clock of the machine.
pub(super) fn since_1970() -> Duration {
    #[expect(
        clippy::disallowed_methods,
        reason = "this is the clock that a test replaces"
    )]
    let now = SystemTime::now();
    now.duration_since(SystemTime::UNIX_EPOCH)
        .unwrap_or_default()
}

/// The library writes this trait with the macro of `async-trait`. This is what the macro makes of `async fn send`.
impl Policy for Wire {
    fn send<'wire, 'context, 'request, 'next, 'answer>(
        &'wire self,
        context: &'context Context<'_>,
        request: &'request mut Request,
        _next: &'next [Arc<dyn Policy>],
    ) -> Pin<Box<dyn Future<Output = PolicyResult> + Send + 'answer>>
    where
        Self: 'answer,
        'wire: 'answer,
        'context: 'answer,
        'request: 'answer,
        'next: 'answer,
    {
        Box::pin(self.answer(context, request))
    }
}
