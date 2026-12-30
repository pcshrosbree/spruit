//! What Spruit takes from the status and the headers of an answer that brings no page.

use std::sync::{Arc, Mutex};
use std::time::{Duration, SystemTime};

use azure_core::Uuid;
use reqwest::header::{HeaderMap, HeaderName, HeaderValue};
use tokio::time::advance;

use super::asking::{StillClock, Tries, ask, last_failure, page_with_one_file, request, sender};
use super::server::{
    Gate, RefusingPort, SECRET, Server, Step, answer, answer_with, container_at, one_file, page,
};
use super::shown::{hears_now, shown};
use super::token_keeper_tests::keeper_with_the_secret;
use crate::date_clock::since_1970;
use crate::retry::clock::TimeLimit;
use crate::retry::programs_own::Shared;
use crate::retry::run::{RequestError, Sender};
use crate::retry::silence::Silence;
use crate::retry::strategy::RetryStrategy;
use crate::retry::{RequestKind, RetryContext, RetryFailure, TryResult};
use crate::storage::Unusable;
use crate::storage::answer_error::AnswerError;
use crate::storage::answer_head::{AnswerHead, StorageCode};
use crate::storage::container::{Container, PageSender};
use crate::storage::list_page::WhichPage;
use crate::storage::lookup::Lookup;
use crate::storage::marker::Marker;
use crate::storage::wire::has_possible_length;

const ID: &str = "0f8fad5b-d9cb-469f-a165-70867728950e";

/// 6 November 1994, 08:49:37.
const DATE: u64 = 784_111_777;

pub(super) fn headers(of: &[(&str, &str)]) -> HeaderMap {
    of.iter()
        .map(|(name, value)| {
            let name: HeaderName = name.parse().unwrap();
            (name, HeaderValue::from_bytes(value.as_bytes()).unwrap())
        })
        .collect()
}

#[test]
fn a_length_can_be_right_only_as_a_number_that_is_not_too_large() {
    let can_be_right = |of: &[(&str, &str)]| has_possible_length(&headers(of));
    for length in ["0", "0000000000000000007", "9223372036854775807"] {
        assert!(can_be_right(&[("content-length", length)]), "{length}");
    }
    for length in [
        "",
        "ten",
        "+7",
        "-7",
        "7 7",
        "\u{e9}",
        "9223372036854775808",
        "00000000000000000007",
    ] {
        assert!(!can_be_right(&[("content-length", length)]), "{length}");
        // Beside this header, it does not count.
        let chunked = [("content-length", length), ("transfer-encoding", "chunked")];
        assert!(can_be_right(&chunked), "{length}");
    }
    assert!(can_be_right(&[]));
}

/// Such headers are made here by hand alone. No server of a test sends them.
#[test]
fn each_of_several_lengths_has_to_be_a_possible_one() {
    let can_be_right = |of: &[(&str, &str)]| has_possible_length(&headers(of));
    for lengths in [
        &["ten", "x"][..],
        &["7", "ten"],
        &["ten", "7"],
        &["7", "7", "ten"],
    ] {
        let mut several: Vec<_> = lengths
            .iter()
            .map(|length| ("content-length", *length))
            .collect();
        assert!(!can_be_right(&several), "{lengths:?}");
        several.push(("transfer-encoding", "chunked"));
        assert!(can_be_right(&several), "{lengths:?}");
    }
    // The same one again says nothing else.
    assert!(can_be_right(&[("content-length", "7"); 2]));
}

/// Storage was busy, but nobody has seen that. So the strategy does not hear of it, nor of the wait.
#[tokio::test]
async fn a_busy_answer_with_an_invalid_length_tells_of_no_status_and_no_wait() {
    for (length, expected) in [
        (
            "0",
            (RetryFailure::Busy, Some(503), Some(Duration::from_secs(30))),
        ),
        (
            "00000000000000000000",
            (RetryFailure::BrokenOff, None, None),
        ),
    ] {
        let answer =
            format!("HTTP/1.1 503 Said\r\nRetry-After: 30\r\nContent-Length: {length}\r\n\r\n");
        let server = Server::always(answer.into_bytes()).await;
        let mut sender = sender(server.container(), WhichPage::default());
        sender.prepare(TimeLimit::starting_now(None)).await.unwrap();
        let silence = Silence::of(RequestKind::ListFiles);
        let failure = sender.send(silence.hearing()).await.unwrap_err();
        assert_eq!(
            (failure.why, failure.http_status, failure.requested_wait),
            expected
        );
        assert_eq!(sender.head().map(|head| head.status), expected.1);
    }
}

/// The wait that a busy answer with these headers asks for, ten seconds before `DATE`.
fn wait(of: &[(&str, &str)]) -> Option<Duration> {
    let headers = headers(of);
    let now = Duration::from_secs(DATE - 10);
    let failure = AnswerHead::of(503, &headers).failure(&headers, now);
    failure.unwrap().requested_wait
}

const fn millis(number: u64) -> Option<Duration> {
    Some(Duration::from_millis(number))
}

#[test]
fn each_header_for_the_wait_has_its_unit() {
    assert_eq!(wait(&[]), None);
    assert_eq!(wait(&[("retry-after-ms", "1500")]), millis(1500));
    assert_eq!(wait(&[("x-ms-retry-after-ms", "1500")]), millis(1500));
    assert_eq!(wait(&[("retry-after", "2")]), millis(2000));
    assert_eq!(
        wait(&[("retry-after", "Sun, 06 Nov 1994 08:49:37 GMT")]),
        millis(10_000)
    );
}

#[test]
fn the_first_header_that_makes_sense_counts() {
    let last = ("retry-after", "3");
    let second = ("x-ms-retry-after-ms", "2");
    assert_eq!(wait(&[last, second, ("retry-after-ms", "1")]), millis(1));
    assert_eq!(wait(&[last, second]), millis(2));
    assert_eq!(wait(&[last, second, ("retry-after-ms", "x")]), millis(2));
    // Zero makes sense: no wait is asked for, whatever stands behind it.
    assert_eq!(wait(&[last, second, ("retry-after-ms", "0")]), None);
}

#[test]
fn what_makes_no_sense_asks_for_no_wait() {
    for text in [
        "", "-1", "+1", " 1", "1 ", "1.5", "1s", "0x1", "\u{661}", "1,2",
    ] {
        for name in ["retry-after-ms", "x-ms-retry-after-ms", "retry-after"] {
            assert_eq!(wait(&[(name, text)]), None, "{name}: {text:?}");
        }
    }
    for date in [
        "Sun, 06 Nov 1994 08:49:37",
        "1994-11-06T08:49:37Z",
        "Sun, 36 Nov 1994 08:49:37 GMT",
        // It was a Sunday.
        "Mon, 06 Nov 1994 08:49:37 GMT",
        "sun, 06 nov 1994 08:49:37 gmt",
    ] {
        assert_eq!(wait(&[("retry-after", date)]), None, "{date}");
    }
    // Twice, and so nobody can say which.
    assert_eq!(wait(&[("retry-after", "1"), ("retry-after", "2")]), None);
}

#[test]
fn a_date_that_has_passed_asks_for_no_wait() {
    for date in [
        "Sun, 06 Nov 1994 08:49:27 GMT",
        "Sun, 06 Nov 1994 08:49:26 GMT",
        "Mon, 01 Jan 0001 00:00:00 GMT",
    ] {
        assert_eq!(wait(&[("retry-after", date)]), None, "{date}");
    }
}

#[test]
fn a_wait_that_is_too_long_counts_as_the_longest_one() {
    let digits = "9".repeat(40);
    let longest = Some(Duration::from_millis(922_337_203_685_477));
    for name in ["retry-after-ms", "x-ms-retry-after-ms"] {
        for text in [&digits, "922337203685478", "922337203685477"] {
            assert_eq!(wait(&[(name, text)]), longest, "{name}: {text}");
        }
    }
    let longest = Some(Duration::from_secs(922_337_203_685));
    for text in [&digits, "922337203686", "922337203685"] {
        assert_eq!(wait(&[("retry-after", text)]), longest, "{text}");
    }
}

#[test]
fn the_date_comes_from_the_machine() {
    #[expect(
        clippy::disallowed_methods,
        reason = "it is this clock that the test is about"
    )]
    let now = || {
        SystemTime::now()
            .duration_since(SystemTime::UNIX_EPOCH)
            .unwrap()
    };
    // Somebody can set the machine's clock in between, but not by so much.
    let an_hour = Duration::from_secs(3600);
    assert!(since_1970().abs_diff(now()) < an_hour);
}

#[test]
fn a_status_says_whether_another_try_can_help() {
    let none = HeaderMap::new();
    for status in 100..600 {
        let failure = AnswerHead::of(status, &none).failure(&none, Duration::ZERO);
        let expected = match status {
            429 | 503 => Some(RetryFailure::Busy),
            408 | 500 | 502 | 504 => Some(RetryFailure::ServerError),
            _ => None,
        };
        assert_eq!(failure.map(|failure| failure.why), expected, "{status}");
        assert_eq!(
            failure.and_then(|failure| failure.http_status),
            expected.map(|_| status)
        );
    }
}

#[test]
fn a_code_counts_only_if_spruit_knows_it() {
    let code = |of: &[(&str, &str)]| AnswerHead::of(404, &headers(of)).code;
    let name = "x-ms-error-code";
    assert_eq!(StorageCode::ALL.len(), 17);
    for known in StorageCode::ALL {
        assert_eq!(code(&[(name, &format!("{known:?}"))]), Some(*known));
    }
    for other in ["", "blobnotfound", "BlobNotFound ", "BlobNotFoundX", SECRET] {
        assert_eq!(code(&[(name, other)]), None, "{other}");
    }
    let twice = [(name, "BlobNotFound"), (name, "BlobNotFound")];
    assert_eq!(code(&twice), None);
}

#[test]
fn an_id_counts_only_if_it_is_a_guid() {
    let id = |text: &str| AnswerHead::of(404, &headers(&[("x-ms-request-id", text)])).request_id;
    let expected: Uuid = ID.parse().unwrap();
    assert_eq!(id(ID), Some(expected));
    assert_eq!(id(&ID.to_uppercase()), Some(expected));
    for other in [
        "",
        SECRET,
        &ID.replace('-', ""),
        &format!("{{{ID}}}"),
        &format!("urn:uuid:{ID}"),
        &ID.replace('0', "g"),
    ] {
        assert_eq!(id(other), None, "{other}");
    }
}

/// An answer with what storage says of itself, and a secret beside it.
fn answer_that_says(status: &str, wait: &str, body: &[u8]) -> Vec<u8> {
    let mut answer = format!(
        "HTTP/1.1 {status}\r\nContent-Length: {}\r\nx-ms-error-code: ServerBusy\r\nx-ms-request-id: {ID}\r\n\
         {wait}Server: {SECRET}\r\n\r\n",
        body.len()
    )
    .into_bytes();
    answer.extend_from_slice(body);
    answer
}

fn head(status: u16) -> AnswerHead {
    AnswerHead {
        status,
        code: Some(StorageCode::ServerBusy),
        request_id: Some(ID.parse().unwrap()),
    }
}

/// Allows a second try at once, and keeps what it is told before that one.
#[derive(Debug, Default)]
struct Told(Mutex<Vec<RetryContext>>);

impl RetryStrategy for Told {
    fn wait_before(&self, next: &RetryContext) -> Option<Duration> {
        self.0.lock().unwrap().push(*next);
        (next.failed_tries < 2).then_some(Duration::ZERO)
    }
}

#[tokio::test]
async fn a_busy_answer_is_tried_again_and_the_strategy_hears_of_the_wait() {
    use crate::retry::run::{Request, start};

    for (status, why) in [(503, RetryFailure::Busy), (500, RetryFailure::ServerError)] {
        let busy = answer_that_says(
            &format!("{status} {SECRET}"),
            "Retry-After: Sun, 06 Nov 1994 08:49:37 GMT\r\n",
            SECRET.as_bytes(),
        );
        let server = Server::always(busy).await;
        let told = Arc::<Told>::default();
        let request = Request {
            number: 1,
            kind: RequestKind::ListFiles,
            limit: None,
        };
        let lookup = Lookup::of_the_system(Arc::default());
        let container = Container::with(
            server.container(),
            keeper_with_the_secret(Arc::default()),
            lookup,
            || Duration::from_secs(DATE - 3600),
        );
        let sender = PageSender::asking(container.unwrap(), WhichPage::default());
        let strategy: Arc<dyn RetryStrategy> = Arc::<Told>::clone(&told);
        let outcome = start(request, Shared::of(strategy), Arc::default(), sender)
            .unwrap()
            .outcome()
            .await;
        assert_eq!(last_failure(&outcome), Some(why));
        let shown = format!("{outcome:?}");
        assert!(!shown.contains(SECRET), "{shown}");
        let Err(RequestError::Ended { head: seen, .. }) = outcome else {
            panic!("{outcome:?}");
        };
        assert_eq!(seen, Some(head(status)));
        assert_eq!(server.requests().len(), 2);
        let told = told.0.lock().unwrap();
        assert_eq!(told[1].last_failure, Some(why));
        assert_eq!(told[1].http_status, Some(status));
        let wait = told[1].requested_wait.unwrap().as_secs();
        assert!((3500..=3600).contains(&wait), "{wait}");
    }
}

#[tokio::test]
async fn an_answer_that_ends_the_request_says_what_storage_said_of_it() {
    for (status, body, why) in [
        (404, &b""[..], Unusable::Refused),
        (200, &b"<html/>"[..], Unusable::Unexpected),
        (203, &b"<html/>"[..], Unusable::Unexpected),
        (204, &b""[..], Unusable::Unexpected),
    ] {
        let said = answer_that_says(&format!("{status} {SECRET}"), "", body);
        let server = Server::always(said).await;
        let outcome = ask(server.container()).await;
        let head = Some(head(status));
        assert_eq!(outcome.unwrap(), Err(AnswerError { why, head }));
    }
}

#[tokio::test]
async fn an_answer_that_breaks_off_has_its_status() {
    let mut broken = answer_that_says("200 OK", "", &one_file());
    broken.pop();
    let server = Server::with(move |_| vec![Step::Send(broken.clone()), Step::Close]).await;
    let outcome = ask(server.container()).await;
    assert_eq!(last_failure(&outcome), Some(RetryFailure::BrokenOff));
    let Err(RequestError::Ended { head: seen, .. }) = outcome else {
        panic!("{outcome:?}");
    };
    assert_eq!(seen, Some(head(200)));
}

#[tokio::test]
async fn a_failure_has_the_head_of_its_own_try() {
    let second = Step::Send(answer_that_says("500 error", "", b""));
    for (second, why, expected) in [
        (Step::Close, RetryFailure::BrokenOff, None),
        (second, RetryFailure::ServerError, Some(head(500))),
    ] {
        let server = Server::with(move |number| match number {
            0 => vec![Step::Send(answer_that_says("503 busy", "", b""))],
            _ => vec![second.clone()],
        })
        .await;
        let strategy = Tries::at_most(2);
        let sender = sender(server.container(), WhichPage::default());
        let outcome = request(sender, &strategy).outcome().await;
        assert_eq!(last_failure(&outcome), Some(why));
        let Err(RequestError::Ended { head: seen, .. }) = outcome else {
            panic!("{outcome:?}");
        };
        assert_eq!(seen, expected);
    }
}

#[tokio::test(start_paused = true)]
async fn an_answer_that_falls_silent_has_its_status() {
    let still = StillClock::new();
    let (gate, never_open) = (Arc::new(Gate::default()), Arc::new(Gate::default()));
    let whole = answer_that_says("200 OK", "", &one_file());
    let steps = vec![
        Step::StopAt(Arc::clone(&gate)),
        Step::Send(whole[..whole.len() - 9].to_vec()),
        Step::StopAt(never_open),
    ];
    let server = Server::with(move |_| steps.clone()).await;
    let strategy = Tries::at_most(1);
    let asking = sender(server.container(), WhichPage::default());
    let (mut running, hearing) = shown(asking, &strategy);
    gate.is_reached().await;
    advance(Duration::from_secs(1)).await;
    gate.opens();
    hears_now(&hearing, &still).await;
    advance(Duration::from_secs(30)).await;
    let outcome = running.outcome().await;
    assert_eq!(last_failure(&outcome), Some(RetryFailure::NoAnswer));
    // It was the test that moved the clock.
    assert!(still.is_still());
    let Err(RequestError::Ended { head: seen, .. }) = outcome else {
        panic!("{outcome:?}");
    };
    assert_eq!(seen, Some(head(200)));
}

/// However late somebody looks at the failure, it is no silence.
#[tokio::test(start_paused = true)]
async fn a_failure_that_came_in_time_stays_what_it_is() {
    let _still = StillClock::new();
    let refusing = RefusingPort::new().await;
    let busy = Server::always(answer_that_says("503 busy", "", b"")).await;
    let closing = Server::with(|_| vec![Step::Close]).await;
    for (container, why) in [
        (busy.container(), RetryFailure::Busy),
        (closing.container(), RetryFailure::BrokenOff),
        (container_at(refusing.port), RetryFailure::NoConnection),
    ] {
        let mut sender = sender(container, WhichPage::default());
        sender.prepare(TimeLimit::starting_now(None)).await.unwrap();
        let silence = Silence::of(RequestKind::ListFiles);
        let sent = sender.send(silence.hearing()).await;
        assert_eq!(sent.unwrap_err().why, why);
        advance(Duration::from_secs(31)).await;
        assert!(!silence.was_too_long(), "{why:?}");
    }
}

/// Nobody waits for the text of a failure, also if there can be another try.
#[tokio::test]
async fn a_busy_answer_whose_body_never_comes_is_a_failure_at_once() {
    let mut without_its_end = answer_that_says("503 busy", "", b"text");
    without_its_end.pop();
    let gate = Arc::new(Gate::default());
    let server = Server::with(move |_| {
        // Nothing opens the gate.
        vec![
            Step::Send(without_its_end.clone()),
            Step::StopAt(Arc::clone(&gate)),
        ]
    })
    .await;
    let outcome = ask(server.container()).await;
    assert_eq!(last_failure(&outcome), Some(RetryFailure::Busy));
}

/// The try has failed before they came, so they say nothing about it.
#[tokio::test(start_paused = true)]
async fn headers_after_a_silence_that_was_too_long_are_not_kept() {
    let _still = StillClock::new();
    let server = Server::always(answer_that_says("503 busy", "", b"")).await;
    for (silent, expected) in [(29, Some(head(503))), (30, None)] {
        let mut sender = sender(server.container(), WhichPage::default());
        sender.prepare(TimeLimit::starting_now(None)).await.unwrap();
        let silence = Silence::of(RequestKind::ListFiles);
        advance(Duration::from_secs(silent)).await;
        let sent = sender.send(silence.hearing()).await;
        assert_eq!(sent.unwrap_err().why, RetryFailure::Busy);
        assert_eq!(sender.head(), expected);
    }
}

/// The HTTP client stops at bounds of its own: for the bytes of all headers, and for their number.
#[tokio::test]
async fn too_many_headers_break_the_answer_off() {
    let many_bytes = [
        b"HTTP/1.1 200 OK\r\n".to_vec(),
        format!("x: {}\r\n", "b".repeat(9000))
            .repeat(90)
            .into_bytes(),
    ]
    .concat();
    let whole = "x: b\r\n".repeat(1000);
    let many = answer_with(&whole, "200 OK", &one_file());
    for too_many in [many_bytes, many] {
        breaks_off_and_is_tried_again(too_many).await;
    }
}

async fn breaks_off_and_is_tried_again(too_many: Vec<u8>) {
    let gate = Arc::new(Gate::default());
    let server = Server::with(move |number| match number {
        // Nothing opens the gate, so only a bound can end this.
        0 => vec![
            Step::Send(too_many.clone()),
            Step::StopAt(Arc::clone(&gate)),
        ],
        _ => vec![Step::Send(answer("200 OK", &one_file()))],
    })
    .await;
    let strategy = Tries::at_most(2);
    let sender = sender(server.container(), WhichPage::default());
    let outcome = request(sender, &strategy).outcome().await;
    assert_eq!(outcome.unwrap(), Ok(page_with_one_file()));
    assert_eq!(
        strategy.failures_before(),
        [None, Some(RetryFailure::BrokenOff)]
    );
}

#[tokio::test]
async fn a_page_that_names_itself_as_the_next_one_is_none() {
    for (asked, next, is_page) in [
        (Some("same"), "same", false),
        (Some("one"), "other", true),
        (None, "same", true),
        (Some("same"), "", true),
    ] {
        let server = Server::always(answer("200 OK", &page("", next))).await;
        let which = WhichPage {
            marker: asked.and_then(|text| Marker::of(text.to_owned())),
            ..WhichPage::default()
        };
        let strategy = Tries::at_most(5);
        let outcome = request(sender(server.container(), which), &strategy)
            .outcome()
            .await;
        let why = outcome.unwrap().err().map(|error| error.why);
        assert_eq!(why, (!is_page).then_some(Unusable::Unexpected), "{next}");
        assert_eq!(strategy.heard(), [TryResult::Answered]);
    }
}
