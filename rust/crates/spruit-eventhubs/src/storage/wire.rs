//! Spruit's own HTTP client below Microsoft's library.
//!
//! The library's own one has time limits of its own and does not say which step has failed. This one sends each request once and has no
//! time limit: the task around the request has them all.

use std::future::Future;
use std::pin::Pin;
use std::sync::{Arc, OnceLock};

use azure_core::error::ErrorKind;
use azure_core::http::headers::Headers;
use azure_core::http::policies::{Policy, PolicyResult};
use azure_core::http::{AsyncRawResponse, Context, Request, StatusCode};
use reqwest::{Client, ClientBuilder, redirect};

use super::NoPage;
use super::page_bounds::{self, MOST_BYTES};
use super::page_shape;
use crate::retry::RetryFailure;
use crate::retry::silence::Hearing;

/// The address is not one of HTTP, or the HTTP client cannot be made, as when the system's encryption is not there.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct NoClient;

/// Why a try has brought no page.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum Fault {
    /// Another try can help.
    Again(RetryFailure),
    /// None would.
    Final(NoPage),
}

/// Goes with one try through the library, down to the HTTP client, and brings back what that one has seen.
#[derive(Debug, Clone)]
pub(super) struct Watch {
    hearing: Hearing,
    fault: Arc<OnceLock<Fault>>,
}

impl Watch {
    pub(super) fn telling(hearing: Hearing) -> Self {
        Self {
            hearing,
            fault: Arc::default(),
        }
    }

    pub(super) fn fault(&self) -> Option<Fault> {
        self.fault.get().copied()
    }
}

/// The last step of the library's pipeline.
#[derive(Debug)]
pub(super) struct Wire {
    client: Client,
}

impl Wire {
    pub(super) fn new() -> Result<Self, NoClient> {
        let client = with_our_encryption(Client::builder())
            // A program can turn on any of these for all that use this HTTP client: by a Cargo feature, or by its environment.
            .no_gzip()
            .no_brotli()
            .no_zstd()
            .no_deflate()
            .no_hickory_dns()
            .no_proxy()
            .http1_only()
            // What would send a request again, or another one.
            .redirect(redirect::Policy::none())
            .retry(reqwest::retry::never());
        let client = without_time_limit(client).build().map_err(|_| NoClient)?;
        Ok(Self { client })
    }

    async fn answer(&self, context: &Context<'_>, request: &Request) -> PolicyResult {
        let watch = context
            .value::<Watch>()
            .ok_or_else(|| ErrorKind::Other.into_error())?;
        match self.page(request, &watch.hearing).await {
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
    async fn page(&self, request: &Request, hearing: &Hearing) -> Result<Vec<u8>, Fault> {
        let body = self.body(request, hearing).await;
        if !matches!(body, Err(Fault::Again(_))) {
            // All that is needed has come. What is done with it is no silence of storage.
            hearing.stands_still();
        }
        let page = body?;
        page_bounds::check(&page)
            .and_then(|()| page_shape::check(&page))
            .map_err(Fault::Final)?;
        Ok(page)
    }

    async fn body(&self, request: &Request, hearing: &Hearing) -> Result<Vec<u8>, Fault> {
        let mut to_send = self.client.get(request.url().clone());
        for (name, value) in request.headers().iter() {
            to_send = to_send.header(name.as_str(), value.as_str());
        }
        let mut answer = to_send.send().await.map_err(|error| why(&error))?;
        hearing.begins_anew();
        let status = answer.status().as_u16();
        // Nobody reads the text of a failure, or waits for it.
        if status != 200 {
            return Err(Fault::Final(NoPage::Status(status)));
        }
        let mut page = Vec::new();
        while let Some(piece) = answer.chunk().await.map_err(|error| why(&error))? {
            hearing.begins_anew();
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
    if error.is_builder() {
        Fault::Final(NoPage::NoRequest)
    } else if error.is_connect() {
        Fault::Again(RetryFailure::NoConnection)
    } else {
        Fault::Again(RetryFailure::BrokenOff)
    }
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
