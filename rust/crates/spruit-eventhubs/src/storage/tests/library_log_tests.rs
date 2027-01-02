//! What the storage library writes to the program's log (decision 0099, point 6). `just rust-storage-log` runs this with that library's Cargo
//! feature `debug`, which takes away what hides a token there.
//!
//! Nothing of the log is kept: only whether three made-up words of this test stood in it, and whether the library wrote of a failure.

use std::error::Error;
use std::fmt::Debug;
use std::net::Ipv4Addr;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};

use azure_core::http::Url;
use tracing::field::{self, Field, Visit};
use tracing::span::{Attributes, Id, Record};
use tracing::{Event, Metadata, Subscriber, subscriber};

use super::asking::{Tries, last_failure, question, started};
use super::entry_tests::properties;
use super::file_part_tests::{answer_with, listed};
use super::server::{Server, Step, answer, one_file, page};
use super::token_keeper_tests::{Scripted, Way, keeper};
use crate::date_clock::since_1970;
use crate::http_client::tests::{keeps_the_log, the_log};
use crate::retry::run::Sender;
use crate::retry::{RequestKind, RetryFailure};
use crate::storage::Unusable;
use crate::storage::answer_error::AnswerError;
use crate::storage::container::{Container, KindSender, PageSender, PartSender};
use crate::storage::entry_address::EntryAddress;
use crate::storage::file_part::FilePart;
use crate::storage::list_page::{ListPage, WhichPage};
use crate::storage::lookup::Lookup;
use crate::storage::marker::Marker;
use crate::storage::progress::Progress;

/// In no answer of the server, so that it can only come from the request.
const TOKEN: &str = "made-up-token-4712";
/// The library writes the address of a request. So this shows that its entries were caught.
const HOST: &str = "made-up-account.invalid";
/// Letters and digits alone, so that it looks the same in an address.
const MARKER: &str = "madeupmarker4713";
/// How the library begins its entry about a request that has failed.
const FAILURE: &str = "Failed response";
/// Where the library's entries come from, as decision 0099 names them.
const LIBRARY: [&str; 2] = ["azure_core", "typespec_client_core"];

/// Looks through each field of each entry and span, whoever wrote it.
#[derive(Clone, Default)]
struct Collector(Arc<Found>);

#[derive(Default)]
struct Found {
    token: AtomicBool,
    marker: AtomicBool,
    /// In an entry or a span of the library's own.
    host: AtomicBool,
    /// The same.
    failure: AtomicBool,
}

impl Collector {
    fn has_token(&self) -> bool {
        self.0.token.load(Ordering::SeqCst)
    }

    fn has_marker(&self) -> bool {
        self.0.marker.load(Ordering::SeqCst)
    }

    fn has_host(&self) -> bool {
        self.0.host.load(Ordering::SeqCst)
    }

    fn has_failure(&self) -> bool {
        self.0.failure.load(Ordering::SeqCst)
    }

    fn fields_of(&self, writer: &Metadata<'_>) -> Fields<'_> {
        let is_from = |library: &&str| {
            let rest = writer.target().strip_prefix(*library);
            rest.is_some_and(|rest| rest.is_empty() || rest.starts_with("::"))
        };
        Fields {
            found: &self.0,
            is_its_own: LIBRARY.iter().any(is_from),
        }
    }
}

struct Fields<'found> {
    found: &'found Found,
    is_its_own: bool,
}

impl Fields<'_> {
    fn looks_at(&self, text: &str) {
        if text.contains(TOKEN) {
            self.found.token.store(true, Ordering::SeqCst);
        }
        if text.contains(MARKER) {
            self.found.marker.store(true, Ordering::SeqCst);
        }
        if self.is_its_own && text.contains(HOST) {
            self.found.host.store(true, Ordering::SeqCst);
        }
        if self.is_its_own && text.contains(FAILURE) {
            self.found.failure.store(true, Ordering::SeqCst);
        }
    }
}

impl Visit for Fields<'_> {
    fn record_debug(&mut self, _: &Field, value: &dyn Debug) {
        self.looks_at(&format!("{value:?}"));
    }

    /// With all that lies below the error.
    fn record_error(&mut self, _: &Field, error: &(dyn Error + 'static)) {
        let mut next = Some(error);
        while let Some(error) = next {
            self.looks_at(&format!("{error} {error:?}"));
            next = error.source();
        }
    }
}

impl Subscriber for Collector {
    fn enabled(&self, _: &Metadata<'_>) -> bool {
        true
    }

    fn new_span(&self, span: &Attributes<'_>) -> Id {
        span.record(&mut self.fields_of(span.metadata()));
        Id::from_u64(1)
    }

    /// It doesn't say whose span this is.
    fn record(&self, _: &Id, values: &Record<'_>) {
        values.record(&mut Fields {
            found: &self.0,
            is_its_own: false,
        });
    }

    fn record_follows_from(&self, _: &Id, _: &Id) {}

    fn event(&self, event: &Event<'_>) {
        event.record(&mut self.fields_of(event.metadata()));
    }

    fn enter(&self, _: &Id) {}

    fn exit(&self, _: &Id) {}
}

/// A container under the made-up name, which leads to the server of the test.
fn container_at(server: &Server) -> Container {
    let address: Url = format!("http://{HOST}:{}/files", server.port())
        .parse()
        .unwrap();
    let lookup = Lookup::asking(Arc::default(), |_| {
        Ok(vec![(Ipv4Addr::LOCALHOST, 0).into()])
    });
    let (keeper, _) = keeper(&Scripted::doing(&[Way::Gives(TOKEN, 3_600)]));
    Container::with(address, keeper, lookup, since_1970).unwrap()
}

/// What a round asks for.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Asks {
    Page,
    PageByMarker,
    /// Its answer names the marker of a next one.
    PageBeforeAnother,
    Question,
    Part,
}

const ALL: [Asks; 5] = [
    Asks::Page,
    Asks::PageByMarker,
    Asks::PageBeforeAnother,
    Asks::Question,
    Asks::Part,
];

/// Lets the caller look at what a request has brought, or says why it has brought nothing.
async fn end_of<T>(
    sender: impl Sender<Answer = Result<T, AnswerError>>,
    kind: RequestKind,
    looks: impl FnOnce(T),
) -> Result<(), (Unusable, Option<u16>)> {
    let strategy = Tries::at_most(1);
    let mut request = started(kind, None, &Arc::default(), sender, &strategy);
    let answer = request.outcome().await.unwrap();
    answer
        .map(looks)
        .map_err(|error| (error.why, error.head.map(|head| head.status)))
}

fn marker() -> Option<Marker> {
    Marker::of(MARKER.to_owned())
}

/// Sends one request, which storage answers or refuses, and gives what was caught of the log and the request as it came.
async fn round(asks: Asks, is_refused: bool) -> (Collector, String) {
    let said = match (asks, is_refused) {
        (_, true) => answer("403 Forbidden", b""),
        (Asks::Question, false) => properties("200 OK", ""),
        (Asks::PageBeforeAnother, false) => answer("200 OK", &page("", MARKER)),
        (Asks::Part, false) => answer_with(b"file", "0x8D"),
        (Asks::Page | Asks::PageByMarker, false) => answer("200 OK", &one_file()),
    };
    let server = Server::always(said).await;
    let container = container_at(&server);
    let caught = Collector::default();
    // The request's own task runs in this thread too.
    let catching = subscriber::set_default(caught.clone());
    let outcome = match asks {
        Asks::Page | Asks::PageByMarker | Asks::PageBeforeAnother => {
            let which = WhichPage {
                marker: if asks == Asks::PageByMarker {
                    marker()
                } else {
                    None
                },
                ..WhichPage::default()
            };
            let sender = PageSender::asking(container, which);
            let next = if asks == Asks::PageBeforeAnother {
                marker()
            } else {
                None
            };
            let looks = |page: ListPage| assert!(page.next == next, "{asks:?}");
            end_of(sender, RequestKind::ListFiles, looks).await
        }
        Asks::Question => {
            let entry = EntryAddress::of("a/0.avro").unwrap();
            end_of(
                KindSender::asking(container, entry),
                RequestKind::ReadFile,
                drop,
            )
            .await
        }
        Asks::Part => {
            let part = FilePart::whole(&listed(Some(4))).unwrap();
            end_of(
                PartSender::asking(container, part, Progress::default()),
                RequestKind::ReadFile,
                drop,
            )
            .await
        }
    };
    drop(catching);

    let expected = if is_refused {
        Err((Unusable::Refused, Some(403)))
    } else {
        Ok(())
    };
    assert_eq!(outcome, expected, "{asks:?}");
    let mut requests = server.requests();
    assert_eq!(requests.len(), 1, "{asks:?}");
    assert!(caught.has_host(), "{asks:?}: no entry was caught");
    (caught, requests.pop().unwrap())
}

/// Each kind of request, with an answer and with a refusal.
#[tokio::test]
async fn what_the_library_logs_never_has_the_token() {
    keeps_the_log();
    for asks in ALL {
        for is_refused in [false, true] {
            let (caught, request) = round(asks, is_refused).await;
            let about = format!("{asks:?}, refused: {is_refused}");
            assert!(request.contains(TOKEN), "{about}: it had no token");
            assert!(!caught.has_token(), "{about}: the token is in the log");
        }
    }
    // The HTTP client below the library writes to another one. The host shows that its entries were caught.
    let clients_own = the_log();
    assert!(clients_own.contains(HOST) && !clients_own.contains(TOKEN));
}

/// Nobody's entries have it, those of the HTTP client below the library included (decision 0135, point 3).
#[tokio::test]
async fn the_marker_of_a_page_is_in_no_log() {
    for is_refused in [false, true] {
        let (caught, request) = round(Asks::PageByMarker, is_refused).await;
        let (line, _) = request.split_once("\r\n").unwrap();
        assert!(line.contains(MARKER), "it was not asked for");
        assert!(!caught.has_marker(), "refused: {is_refused}");
    }
    let (caught, _) = round(Asks::PageBeforeAnother, false).await;
    assert!(!caught.has_marker(), "it came in the answer");
}

#[tokio::test]
async fn the_library_logs_no_failure_for_a_good_answer_and_one_for_a_refusal() {
    for asks in ALL {
        for is_refused in [false, true] {
            let (caught, _) = round(asks, is_refused).await;
            assert_eq!(caught.has_failure(), is_refused, "{asks:?}");
        }
    }
}

/// Its status and its headers are right, and two of its four bytes are missing.
#[tokio::test]
async fn a_part_that_has_not_come_whole_is_a_failure_in_the_library_too() {
    let whole = answer_with(b"file", "0x8D");
    let cut = whole[..whole.len() - 2].to_vec();
    let server = Server::with(move |_| vec![Step::Send(cut.clone()), Step::Close]).await;
    let part = FilePart::whole(&listed(Some(4))).unwrap();
    let sender = PartSender::asking(container_at(&server), part, Progress::default());
    let arrived = sender.arrived();
    let caught = Collector::default();
    let catching = subscriber::set_default(caught.clone());
    let outcome = question(sender, &Tries::at_most(1)).outcome().await;
    drop(catching);
    assert_eq!(last_failure(&outcome), Some(RetryFailure::BrokenOff));
    // The answer was taken, up to the place where it broke off.
    assert_eq!(arrived.takes_what_counts(), b"fi");
    assert!(caught.has_failure());
}

#[test]
fn nothing_that_holds_a_marker_shows_it() {
    let which = WhichPage {
        marker: marker(),
        ..WhichPage::default()
    };
    let page = ListPage {
        entries: Vec::new(),
        next: marker(),
    };
    let shown = format!("{which:?}{which:#?}{page:?}{page:#?}");
    // It does say that there is one.
    assert_eq!(shown.matches("Marker").count(), 4, "{shown}");
    assert!(!shown.contains(MARKER), "{shown}");
}

fn caught_from(writes: impl FnOnce()) -> Collector {
    let caught = Collector::default();
    subscriber::with_default(caught.clone(), writes);
    caught
}

/// In an entry, in a span, in what a span gets later, and below an error.
#[test]
fn a_token_in_the_log_is_found() {
    #[derive(Debug, thiserror::Error)]
    #[error("a failure")]
    struct Outer(#[source] Inner);

    #[derive(Debug, thiserror::Error)]
    #[error("{}", TOKEN)]
    struct Inner;

    assert!(caught_from(|| tracing::debug!("Bearer {TOKEN}")).has_token());
    assert!(caught_from(|| drop(tracing::info_span!("it", with = TOKEN))).has_token());
    let later = caught_from(|| {
        let span = tracing::info_span!("it", with = field::Empty);
        span.record("with", TOKEN);
    });
    assert!(later.has_token());
    let below = caught_from(|| {
        let error = Outer(Inner);
        tracing::debug!(error = &error as &(dyn Error + 'static));
    });
    assert!(below.has_token());
    assert!(!caught_from(|| tracing::debug!("nothing")).has_token());
}

/// Whoever wrote it.
#[test]
fn a_marker_in_the_log_is_found() {
    assert!(caught_from(|| tracing::trace!(target: "hyper", "?marker={MARKER}")).has_marker());
    assert!(!caught_from(|| tracing::debug!("nothing")).has_marker());
}

/// The HTTP client below the library writes to the log too, and it can name the host.
#[test]
fn only_entries_of_the_library_count_as_caught() {
    let of_the_library = caught_from(|| tracing::debug!(target: "azure_core::http", "{HOST}"));
    assert!(of_the_library.has_host());
    for other in [
        caught_from(|| tracing::debug!(target: "hyper_util::client", "{HOST}")),
        caught_from(|| tracing::debug!(target: "azure_core_of_others", "{HOST}")),
    ] {
        assert!(!other.has_host());
    }
}
