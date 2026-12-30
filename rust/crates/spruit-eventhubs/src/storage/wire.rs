//! Spruit's own HTTP client below Microsoft's library.
//!
//! The library's own one has time limits of its own and does not say which step has failed. This one sends each request once and has no
//! time limit: the task around the request has them all.

use std::fmt;
use std::future::Future;
use std::pin::Pin;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex, OnceLock, PoisonError};
use std::time::{Duration, SystemTime};

use azure_core::error::ErrorKind;
use azure_core::http::headers::Headers;
use azure_core::http::policies::{Policy, PolicyResult};
use azure_core::http::{AsyncRawResponse, Context, Method, Request, StatusCode, Url};
use reqwest::header::{ACCEPT, AUTHORIZATION, CONTENT_LENGTH, HeaderMap, TRANSFER_ENCODING};
use reqwest::{Client, ClientBuilder, Response, redirect};

use super::Unusable;
use super::answer_head::{AnswerHead, only};
use super::entry_kind::EntryKind;
use super::file_part::{self, FilePart};
use super::lookup::{Lookup, NameNotFound};
use super::page_bounds::{self, MOST_BYTES};
use super::page_shape;
use super::token::Token;
use crate::retry::RetryFailure;
use crate::retry::silence::Hearing;
use crate::retry::steps::TryFailure;

/// The container's address is not one that Spruit takes, or the HTTP client cannot be made, as when the system's encryption is not there.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct NoClient;

/// Why a try has not brought what was asked for.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum Fault {
    /// Another try can help.
    Again(TryFailure),
    /// None would.
    Final(Unusable),
}

/// Goes with one try through the library, down to the HTTP client, and brings back what that one has seen.
#[derive(Debug, Clone)]
pub(super) struct Watch {
    hearing: Hearing,
    fault: Arc<OnceLock<Fault>>,
    head: Arc<OnceLock<AnswerHead>>,
    kind: Arc<OnceLock<EntryKind>>,
    brought: Brought,
    /// A try is one request. The library has a way of its own to send a second one.
    has_asked: Arc<AtomicBool>,
}

/// The bytes of a part of a file, once the whole part is there. They are the program's data, so nothing prints them.
#[derive(Clone, Default)]
struct Brought(Arc<Mutex<Option<Vec<u8>>>>);

impl fmt::Debug for Brought {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("Brought").finish_non_exhaustive()
    }
}

impl Brought {
    /// Nothing can panic while it is locked, so it is never poisoned.
    fn put(&self, bytes: Option<Vec<u8>>) -> Option<Vec<u8>> {
        let mut held = self.0.lock().unwrap_or_else(PoisonError::into_inner);
        std::mem::replace(&mut held, bytes)
    }
}

impl Watch {
    pub(super) fn telling(hearing: Hearing) -> Self {
        Self {
            hearing,
            fault: Arc::default(),
            head: Arc::default(),
            kind: Arc::default(),
            brought: Brought::default(),
            has_asked: Arc::default(),
        }
    }

    pub(super) fn fault(&self) -> Option<Fault> {
        self.fault.get().copied()
    }

    /// `None` as long as no whole head has come in time.
    pub(super) fn head(&self) -> Option<AnswerHead> {
        self.head.get().copied()
    }

    /// `None` as long as no properties of an entry have come.
    pub(super) fn kind(&self) -> Option<EntryKind> {
        self.kind.get().copied()
    }

    /// The bytes of the part that was asked for, once. `None` as long as they have not all come.
    pub(super) fn takes_bytes(&self) -> Option<Vec<u8>> {
        self.brought.put(None)
    }
}

/// Says how long 1970 is ago. Storage can name a date until which it asks to wait, and tokio's clock knows no dates.
pub(super) type DateClock = fn() -> Duration;

/// The last step of the library's pipeline.
#[derive(Debug)]
pub(super) struct Wire {
    client: Client,
    /// Scheme, host and port of the container, and nothing else of its address: this type can be printed. No request goes anywhere else,
    /// since a token goes with each.
    origin: String,
    since_1970: DateClock,
}

impl Wire {
    pub(super) fn new(
        container: &Url,
        lookup: Lookup,
        since_1970: DateClock,
    ) -> Result<Self, NoClient> {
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
        Ok(Self {
            client,
            origin: container.origin().ascii_serialization(),
            since_1970,
        })
    }

    async fn answer(&self, context: &Context<'_>, request: &mut Request) -> PolicyResult {
        let (watch, token) = context
            .value::<Watch>()
            .zip(context.value::<Token>())
            .ok_or_else(|| ErrorKind::Other.into_error())?;
        if watch.has_asked.swap(true, Ordering::Relaxed) {
            return Err(ErrorKind::Other.into_error());
        }
        if let Some(part) = context.value::<FilePart>() {
            match self.part(part, request, watch, token).await {
                Ok(bytes) => drop(watch.brought.put(Some(bytes))),
                Err(fault) => {
                    watch.fault.get_or_init(|| fault);
                }
            }
            // The library gets no byte of the file, and has nothing left to do: an answer would only make it look for more parts.
            return Err(ErrorKind::Io.into_error());
        }
        let body = if request.method() == Method::Head {
            // Such an answer has headers alone.
            self.kind(request, watch, token).await.map(|()| Vec::new())
        } else {
            self.page(request, watch, token).await
        };
        match body {
            // The library needs none of the headers.
            Ok(body) => Ok(AsyncRawResponse::from_bytes(
                StatusCode::Ok,
                Headers::new(),
                body,
            )),
            Err(fault) => {
                // A try is one request. If the library ever sent another one, that would not change what the first one has seen.
                watch.fault.get_or_init(|| fault);
                Err(ErrorKind::Io.into_error())
            }
        }
    }

    /// Sends the request for an entry's properties once, and tells the watch what the entry is.
    async fn kind(&self, request: &Request, watch: &Watch, token: &Token) -> Result<(), Fault> {
        let answer = self.sent(request, watch, token).await;
        watch.hearing.stands_still();
        let kind = EntryKind::of(only(answer?.headers(), "x-ms-resource-type"));
        watch.kind.get_or_init(|| kind);
        Ok(())
    }

    /// Sends the request once and reads its page. It asks for the page as XML, whatever the library asks for: Spruit reads no other form.
    async fn page(
        &self,
        request: &mut Request,
        watch: &Watch,
        token: &Token,
    ) -> Result<Vec<u8>, Fault> {
        request.insert_header(ACCEPT.as_str(), "application/xml");
        let body = self.body(request, watch, token).await;
        // It is known what came of the try. What is done with that is no silence of storage, however long it takes.
        watch.hearing.stands_still();
        let page = body?;
        page_bounds::check(&page)
            .and_then(|()| page_shape::check(&page))
            .map_err(Fault::Final)?;
        Ok(page)
    }

    /// Sends the request once and takes the part in. The bytes belong to this try alone: they go with its future, which the library runs in no task of its own.
    async fn part(
        &self,
        part: &FilePart,
        request: &Request,
        watch: &Watch,
        token: &Token,
    ) -> Result<Vec<u8>, Fault> {
        let bytes = self.bytes(part, request, watch, token).await;
        watch.hearing.stands_still();
        bytes
    }

    async fn bytes(
        &self,
        part: &FilePart,
        request: &Request,
        watch: &Watch,
        token: &Token,
    ) -> Result<Vec<u8>, Fault> {
        let (mut answer, head) = self.heard(request, watch, token).await?;
        if let Some(failure) = head.failure(answer.headers(), (self.since_1970)()) {
            return Err(Fault::Again(failure));
        }
        part.is_brought_by(head, answer.headers())
            .map_err(Fault::Final)?;
        let no_memory = Fault::Final(Unusable::NoMemory);
        let most = usize::try_from(part.length).map_err(|_| no_memory)?;
        let mut bytes = Vec::new();
        // The part is there only once the answer has ended, and not with its last byte (decision 0127, point 5).
        while let Some(piece) = answer.chunk().await.map_err(|error| why(&error))? {
            watch.hearing.begins_anew();
            if piece.len() > most.saturating_sub(bytes.len()) {
                return Err(Fault::Final(Unusable::Unexpected));
            }
            let needed = bytes.len().saturating_add(piece.len());
            if needed > bytes.capacity() {
                // By what has come, and never by what the answer says of its length.
                let room = file_part::room(needed, most);
                bytes
                    .try_reserve_exact(room.saturating_sub(bytes.len()))
                    .map_err(|_| no_memory)?;
            }
            bytes.extend_from_slice(&piece);
        }
        if bytes.len() < most {
            return Err(broken_off());
        }
        Ok(bytes)
    }

    /// Sends the request once. What comes back has the status 200, and nothing of its body has been read.
    async fn sent(
        &self,
        request: &Request,
        watch: &Watch,
        token: &Token,
    ) -> Result<Response, Fault> {
        let (answer, head) = self.heard(request, watch, token).await?;
        // Nobody reads the text of a failure, or waits for it.
        if head.status != 200 {
            let failure = head.failure(answer.headers(), (self.since_1970)());
            // Another success, such as 204, is no refusal. But it does not bring what was asked for (decision 0104, point 8).
            let unusable = if answer.status().is_success() {
                Unusable::Unexpected
            } else {
                Unusable::Refused
            };
            return Err(failure.map_or(Fault::Final(unusable), Fault::Again));
        }
        Ok(answer)
    }

    /// Sends the request once. What comes back has any status, and a length that can be right. Nothing of its body has been read. Its headers have the bound of the
    /// HTTP client, which is the same for each request.
    async fn heard(
        &self,
        request: &Request,
        watch: &Watch,
        token: &Token,
    ) -> Result<(Response, AnswerHead), Fault> {
        let url = request.url().clone();
        if url.origin().ascii_serialization() != self.origin {
            return Err(Fault::Final(Unusable::NoRequest));
        }
        let mut to_send = if request.method() == Method::Head {
            self.client.head(url)
        } else {
            self.client.get(url)
        };
        for (name, value) in request.headers().iter() {
            to_send = to_send.header(name.as_str(), value.as_str());
        }
        let to_send = to_send.header(AUTHORIZATION, token.header().clone());
        let answer = to_send.send().await.map_err(|error| why(&error))?;
        // Before anything else is looked at, the status too. The question about an entry is about its kind alone, whatever the length is.
        if request.method() != Method::Head && !has_possible_length(answer.headers()) {
            return Err(broken_off());
        }
        let head = AnswerHead::of(answer.status().as_u16(), answer.headers());
        watch.hearing.begins_anew();
        if !watch.hearing.was_too_long() {
            watch.head.get_or_init(|| head);
            // The try ends with this, whatever ends the request. So the next question needs another token (decision 0124, point 5).
            if head.status == 401 {
                token.was_refused();
            }
        }
        Ok((answer, head))
    }

    async fn body(
        &self,
        request: &Request,
        watch: &Watch,
        token: &Token,
    ) -> Result<Vec<u8>, Fault> {
        let mut answer = self.sent(request, watch, token).await?;
        let mut page = Vec::new();
        while let Some(piece) = answer.chunk().await.map_err(|error| why(&error))? {
            watch.hearing.begins_anew();
            if piece.len() > MOST_BYTES.saturating_sub(page.len()) {
                return Err(Fault::Final(Unusable::TooLarge));
            }
            page.try_reserve(piece.len())
                .map_err(|_| Fault::Final(Unusable::NoMemory))?;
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

/// The most digits that a length can have (ITEM-24).
const MOST_DIGITS: usize = 19;

/// Whether the header `Content-Length` can be right (ITEM-24).
pub(super) fn has_possible_length(headers: &HeaderMap) -> bool {
    // With it, the other header does not count.
    if headers.contains_key(TRANSFER_ENCODING) {
        return true;
    }
    let mut lengths = headers.get_all(CONTENT_LENGTH).iter();
    let (Some(length), None) = (lengths.next(), lengths.next()) else {
        return true;
    };
    length.len() <= MOST_DIGITS
        && length.as_bytes().iter().all(u8::is_ascii_digit)
        && length
            .to_str()
            .is_ok_and(|length| length.parse::<i64>().is_ok())
}

const fn broken_off() -> Fault {
    Fault::Again(TryFailure {
        why: RetryFailure::BrokenOff,
        http_status: None,
        requested_wait: None,
    })
}

/// Only the kind of the error counts. Its text can hold an address.
pub(super) fn why(error: &reqwest::Error) -> Fault {
    let why = if error.is_builder() {
        return Fault::Final(Unusable::NoRequest);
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
