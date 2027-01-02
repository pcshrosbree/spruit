//! Which bytes of a part count if a try fails, and what the next try asks for (decision 0127, points 5 to 8).

use std::sync::Arc;
use std::time::Duration;

use azure_core::credentials::AccessToken;
use azure_core::http::policies::Policy;
use azure_core::http::{Context, Method, Request};
use azure_core::time::OffsetDateTime;
use proptest::collection::vec;
use proptest::prelude::{Strategy, any, proptest};
use tokio::task::{self, JoinHandle};
use tokio::time::{self, Instant};

use super::asking::{StillClock, Tries, container_of, last_failure, question, started};
use super::file_part_tests::listed;
use super::server::{Gate, SECRET, Server, Step};
use super::shown::{Shown, hears_now, shown_question};
use crate::date_clock::since_1970;
use crate::retry::RequestKind::ReadFile;
use crate::retry::run::RequestError;
use crate::retry::silence::{Hearing, Silence};
use crate::retry::steps::EndReason;
use crate::retry::{RetryFailure, TryResult};
use crate::storage::Unusable;
use crate::storage::arrived::Arrived;
use crate::storage::container::PartSender;
use crate::storage::file_part::FilePart;
use crate::storage::lookup::Lookup;
use crate::storage::progress::Progress;
use crate::storage::token::Token;
use crate::storage::wire::{Watch, Wire};

const FILE: &[u8] = b"0123456789";

const SECOND: Duration = Duration::from_secs(1);

fn whole_file() -> FilePart {
    FilePart::whole(&listed(Some(10))).unwrap()
}

fn asking(server: &Server) -> (PartSender, Arrived) {
    let container = container_of(server.container(), Arc::default());
    let sender = PartSender::asking(container, whole_file(), Progress::default());
    let arrived = sender.arrived();
    (sender, arrived)
}

/// The head of a right answer from the byte `first` to the end of the file. It names so many bytes as the length of its body.
fn head(first: usize, length: usize) -> String {
    format!(
        "HTTP/1.1 206 {SECRET}\r\nContent-Length: {length}\r\nContent-Range: bytes {first}-9/10\r\nETag: \"0x8D\"\r\n\r\n"
    )
}

/// Brings the bytes from `first` up to `end` of the file, and breaks off.
fn breaks_off(first: usize, end: usize) -> Vec<Step> {
    // One byte more than the range has: so the end is still to come, also behind its last byte.
    let mut answer = head(first, 11 - first).into_bytes();
    answer.extend_from_slice(&FILE[first..end]);
    vec![Step::Send(answer), Step::Close]
}

/// Brings the rest of the file and ends.
fn ends(first: usize) -> Vec<Step> {
    let mut answer = head(first, 10 - first).into_bytes();
    answer.extend_from_slice(&FILE[first..]);
    vec![Step::Send(answer), Step::Close]
}

fn says(answer: &str) -> Vec<Step> {
    vec![Step::Send(answer.as_bytes().to_vec()), Step::Close]
}

/// One script for each request. A request more than that gets no answer.
async fn server_with(scripts: Vec<Vec<Step>>) -> Server {
    Server::with(move |number| scripts.get(number).cloned().unwrap_or(vec![Step::Close])).await
}

/// What each request has asked for.
fn ranges(server: &Server) -> Vec<String> {
    let requests = server.requests();
    let lines = requests.iter().flat_map(|head| head.lines());
    lines
        .filter(|line| line.to_lowercase().contains("range:"))
        .map(|line| line.split_once(": ").unwrap().1.to_owned())
        .collect()
}

#[tokio::test]
async fn a_further_try_asks_only_for_what_is_missing() {
    let server = server_with(vec![breaks_off(0, 4), breaks_off(4, 7), ends(7)]).await;
    let strategy = Tries::at_most(3);
    let outcome = question(asking(&server).0, &strategy).outcome().await;
    assert_eq!(outcome.unwrap(), Ok(FILE.to_vec()));
    assert_eq!(ranges(&server), ["bytes=0-9", "bytes=4-9", "bytes=7-9"]);
    let heard = [TryResult::Failed, TryResult::Failed, TryResult::Answered];
    assert_eq!(strategy.heard(), heard);
    // Each of them, once and letter for letter.
    let condition = |head: &String| {
        let lines = head.lines().filter_map(|line| line.split_once(": "));
        let values = lines.filter(|(name, _)| name.eq_ignore_ascii_case("if-match"));
        values.map(|(_, value)| value.to_owned()).collect()
    };
    let conditions: Vec<Vec<_>> = server.requests().iter().map(condition).collect();
    assert_eq!(conditions, vec![vec!["\"0x8D\"".to_owned()]; 3]);
}

#[tokio::test]
async fn the_last_byte_counts_only_once_the_answer_is_over() {
    let server = server_with(vec![breaks_off(0, 10), breaks_off(9, 10), ends(9)]).await;
    let (sender, _) = asking(&server);
    let outcome = question(sender, &Tries::at_most(3)).outcome().await;
    assert_eq!(outcome.unwrap(), Ok(FILE.to_vec()));
    assert_eq!(ranges(&server), ["bytes=0-9", "bytes=9-9", "bytes=9-9"]);
}

/// Neither brings a byte, and neither takes one away.
#[tokio::test]
async fn a_refusal_in_between_costs_no_bytes() {
    // It is whole, so the client may keep the connection unless the answer says that it closes. A try on it would be lost, and no script used.
    let busy = "HTTP/1.1 503 Busy\r\nContent-Length: 4\r\nConnection: close\r\n\r\nxxxx";
    let without_a_length = "HTTP/1.1 206 Part\r\nContent-Length: x\r\nContent-Range: bytes 4-9/10\r\nETag: \"0x8D\"\r\n\r\nxxxxxx";
    let scripts = vec![
        breaks_off(0, 4),
        says(busy),
        says(without_a_length),
        ends(4),
    ];
    let server = server_with(scripts).await;
    let (sender, _) = asking(&server);
    let outcome = question(sender, &Tries::at_most(4)).outcome().await;
    assert_eq!(outcome.unwrap(), Ok(FILE.to_vec()));
    let rest = "bytes=4-9";
    assert_eq!(ranges(&server), ["bytes=0-9", rest, rest, rest]);
}

#[tokio::test]
async fn a_request_that_fails_for_good_leaves_the_bytes_that_count() {
    for (end, counts) in [(7, 7), (10, 9)] {
        let server = server_with(vec![breaks_off(0, 4), breaks_off(4, end)]).await;
        let (sender, arrived) = asking(&server);
        let outcome = question(sender, &Tries::at_most(2)).outcome().await;
        assert_eq!(last_failure(&outcome), Some(RetryFailure::BrokenOff));
        assert_eq!(arrived.takes_what_counts(), FILE[..counts]);
    }
}

/// Of the answer that ends the request, no byte counts, whatever it brings. Those of the first try stay.
#[tokio::test]
async fn an_answer_that_ends_the_request_leaves_the_bytes_of_earlier_tries() {
    let right = head(4, 6);
    let of_another_version = right.replace("0x8D", "0x8E") + "xxxxxx";
    let in_a_frame = right.replace("ETag", "x-ms-structured-body: x\r\nETag") + "xxxxxx";
    // As many bytes as are missing, so that only their range is wrong.
    let from_the_beginning = head(0, 6) + "xxxxxx";
    let with_a_byte_too_many = head(4, 7) + "xxxxxxx";
    let refused = |status: &str, code: &str| {
        format!("HTTP/1.1 {status} No\r\nContent-Length: 0\r\nx-ms-error-code: {code}\r\n\r\n")
    };
    for (answer, why) in [
        (of_another_version, Unusable::Changed),
        (in_a_frame, Unusable::Unexpected),
        (from_the_beginning, Unusable::Unexpected),
        (with_a_byte_too_many, Unusable::Unexpected),
        (refused("412", "ConditionNotMet"), Unusable::Changed),
        (refused("404", "BlobNotFound"), Unusable::Gone),
        (refused("409", "BlobArchived"), Unusable::Archived),
        (refused("403", "x"), Unusable::Refused),
    ] {
        let server = server_with(vec![breaks_off(0, 4), says(&answer)]).await;
        let (sender, arrived) = asking(&server);
        let outcome = question(sender, &Tries::at_most(5)).outcome().await;
        assert_eq!(outcome.unwrap().unwrap_err().why, why, "{answer}");
        assert_eq!(arrived.takes_what_counts(), FILE[..4], "{answer}");
        assert_eq!(server.requests().len(), 2, "{answer}");
    }
}

/// The try is dropped where it waits for the next piece. The first byte alone comes in one piece, so the test knows when it is there.
#[tokio::test(start_paused = true)]
async fn the_bytes_of_an_answer_that_falls_silent_stay() {
    let still = StillClock::new();
    let gates: [Arc<Gate>; 2] = Default::default();
    let closed = Arc::new(Gate::default());
    let silent = vec![
        Step::StopAt(Arc::clone(&gates[0])),
        Step::Send(head(0, 10).into_bytes()),
        Step::StopAt(Arc::clone(&gates[1])),
        Step::Send(FILE[..1].to_vec()),
        Step::UntilClosed(Arc::clone(&closed)),
    ];
    let server = server_with(vec![silent, ends(1)]).await;
    let strategy = Tries::at_most(2);
    let (mut asked, hearing) = shown_question(asking(&server).0, &strategy);
    for gate in &gates {
        gate.is_reached().await;
        time::advance(Duration::from_secs(1)).await;
        gate.opens();
        hears_now(&hearing, &still).await;
    }
    time::advance(Duration::from_secs(30)).await;
    assert_eq!(asked.outcome().await.unwrap(), Ok(FILE.to_vec()));
    assert_eq!(ranges(&server), ["bytes=0-9", "bytes=1-9"]);
    let before = [None, Some(RetryFailure::NoAnswer)];
    assert_eq!(strategy.failures_before(), before);
    // Nothing more can come from the first try.
    closed.is_open().await;
    assert!(still.is_still());
}

/// All ten bytes come, one at a time so that the test knows when each is there, and the end of the answer doesn't.
#[tokio::test(start_paused = true)]
async fn if_the_limit_ends_before_the_answer_does_all_bytes_but_the_last_count() {
    let still = StillClock::new();
    let gates: [Arc<Gate>; 11] = Default::default();
    let mut steps = vec![
        Step::StopAt(Arc::clone(&gates[0])),
        Step::Send(head(0, 11).into_bytes()),
    ];
    for (byte, gate) in FILE.iter().zip(&gates[1..]) {
        steps.push(Step::StopAt(Arc::clone(gate)));
        steps.push(Step::Send(vec![*byte]));
    }
    steps.push(Step::UntilClosed(Arc::default()));
    let server = server_with(vec![steps]).await;
    let (sender, arrived) = asking(&server);
    let first = Arc::default();
    let shown = Shown {
        sender,
        first: Arc::clone(&first),
    };
    let limit = Some(Duration::from_secs(20));
    let strategy = Tries::at_most(5);
    let mut asked = started(ReadFile, limit, &Arc::default(), shown, &strategy);
    for gate in &gates {
        gate.is_reached().await;
        time::advance(Duration::from_secs(1)).await;
        gate.opens();
        hears_now(&first, &still).await;
    }
    time::advance(Duration::from_secs(9)).await;
    let outcome = asked.outcome().await;
    let Err(RequestError::Ended { end, .. }) = &outcome else {
        panic!("{outcome:?}");
    };
    assert_eq!(end.reason, EndReason::TimeIsUp);
    assert_eq!(arrived.takes_what_counts(), FILE[..9]);
    assert!(still.is_still());
}

/// Here nobody ends the try after 30 silent seconds, as its task does. So the late bytes do come, as they can if the task gets to look at both only then.
#[tokio::test(start_paused = true)]
async fn bytes_that_come_after_thirty_silent_seconds_change_nothing() {
    // Without a length, the answer ends as the connection does.
    let head = head(0, 10).replace("Content-Length: 10\r\n", "");
    for (early, late, counts) in [
        (&FILE[..1], &FILE[1..5], 1),
        // The part would be whole.
        (&FILE[..1], &FILE[1..], 1),
        // Only the end is late.
        (FILE, &[], 9),
    ] {
        let still = StillClock::new();
        let gates: [Arc<Gate>; 3] = Default::default();
        let mut steps = Vec::new();
        for (bytes, gate) in [head.as_bytes(), early, late].into_iter().zip(&gates) {
            steps.push(Step::StopAt(Arc::clone(gate)));
            steps.push(Step::Send(bytes.to_vec()));
        }
        steps.push(Step::Close);
        let server = server_with(vec![steps]).await;
        let arrived = Arrived::none_of(10, Progress::default());
        let hearing = Silence::of(ReadFile).hearing();
        let (watch, asked) = one_try(&server, &arrived, &hearing);
        for gate in &gates[..2] {
            gate.is_reached().await;
            time::advance(Duration::from_secs(1)).await;
            gate.opens();
            while hearing.heard_at() != Some(Instant::now()) {
                assert!(still.is_still());
                task::yield_now().await;
            }
        }
        gates[2].is_reached().await;
        time::advance(Duration::from_secs(30)).await;
        gates[2].opens();
        asked.await.unwrap();
        assert!(watch.fault().is_some());
        assert_eq!(arrived.takes_whole(), None);
        assert_eq!(arrived.takes_what_counts(), FILE[..counts]);
    }
}

/// Sends one request for the file through our own HTTP client alone.
fn one_try(server: &Server, arrived: &Arrived, hearing: &Hearing) -> (Watch, JoinHandle<()>) {
    let lookup = Lookup::of_the_system(Arc::default());
    let wire = Wire::new(&server.container(), lookup, since_1970).unwrap();
    let watch = Watch::telling(hearing.clone());
    let until = OffsetDateTime::UNIX_EPOCH + Duration::from_secs(1);
    let context = Context::new()
        .with_value(watch.clone())
        .with_value(Token::of(&AccessToken::new("text", until)).unwrap())
        .with_value(arrived.missing_of(&whole_file()));
    let mut request = Request::new(server.container(), Method::Get);
    let asked = task::spawn(async move {
        wire.send(&context, &mut request, &[]).await.unwrap_err();
    });
    (watch, asked)
}

#[test]
fn a_try_adds_nothing_once_the_next_one_has_begun() {
    let (part, arrived) = (whole_file(), Arrived::none_of(10, Progress::default()));
    let earlier = arrived.missing_of(&part);
    earlier.add(b"0123").unwrap();
    let present = arrived.missing_of(&part);
    assert_eq!(earlier.add(b"xx"), Err(Unusable::Unexpected));
    present.add(b"456789").unwrap();
    assert!(!earlier.answer_is_over());
    assert_eq!(arrived.takes_whole(), None);
    assert!(present.answer_is_over());
    assert_eq!(arrived.takes_whole(), Some(FILE.to_vec()));
}

/// The first pieces of an answer look right. Once it is wrong, they go too.
#[test]
fn a_byte_too_many_takes_all_bytes_of_its_own_answer_with_it() {
    let (part, arrived) = (whole_file(), Arrived::none_of(10, Progress::default()));
    arrived.missing_of(&part).add(b"0123").unwrap();
    let wrong = arrived.missing_of(&part);
    wrong.add(b"xx").unwrap();
    assert_eq!(wrong.add(b"xxxxx"), Err(Unusable::Unexpected));
    assert_eq!(arrived.takes_what_counts(), b"0123");
}

/// A list can name a great length for a file that has few bytes.
#[test]
fn the_length_of_a_part_takes_no_room_before_its_bytes_come() {
    let length = 10 * 1024 * 1024;
    let part = FilePart::whole(&listed(Some(length))).unwrap();
    for (bytes, most) in [(&b""[..], 0), (b"0", 64 * 1024)] {
        let arrived = Arrived::none_of(length, Progress::default());
        let missing = arrived.missing_of(&part);
        assert_eq!(missing.part.length, length);
        missing.add(bytes).unwrap();
        assert!(arrived.takes_what_counts().capacity() <= most);
    }
}

#[test]
fn nothing_shows_the_bytes_that_have_come() {
    let arrived = Arrived::none_of(10, Progress::default());
    arrived.missing_of(&whole_file()).add(b"01").unwrap();
    assert_eq!(
        format!("{arrived:?}{arrived:#?}"),
        "Arrived { .. }Arrived { .. }"
    );
}

/// How a try goes: the pieces that it brings, and whether its answer ends then.
fn tries() -> impl Strategy<Value = Vec<(Vec<usize>, bool)>> {
    vec((vec(0_usize..12, 0..5), any::<bool>()), 1..8)
}

proptest! {
    /// The expected bytes come from the file, and from nothing that the code has counted.
    #[test]
    fn whatever_the_tries_bring_the_bytes_that_count_are_the_beginning_of_the_part(
        length in 1_usize..40,
        first in 0_u64..1_000_000_000_000,
        tries in tries(),
    ) {
        let file: Vec<u8> = (1_u8..=255).take(length).collect();
        let most = u64::try_from(length).unwrap();
        let part = FilePart { first, length: most, file_length: first + most, ..whole_file() };
        let arrived = Arrived::none_of(most, Progress::default());
        let mut counts = 0;
        for (pieces, is_over) in tries {
            let missing = arrived.missing_of(&part);
            let there = u64::try_from(counts).unwrap();
            assert_eq!((missing.part.first, missing.part.length), (first + there, most - there));
            let mut end = counts;
            let mut is_wrong = false;
            for piece in pieces {
                is_wrong = end + piece > length;
                let bytes = if is_wrong { vec![0; piece] } else { file[end..end + piece].to_vec() };
                assert_eq!(missing.add(&bytes).is_err(), is_wrong);
                if is_wrong {
                    break;
                }
                end += piece;
            }
            if is_wrong {
                // The request is over.
                assert_eq!(arrived.takes_what_counts(), file[..counts]);
                return Ok(());
            }
            if is_over {
                assert_eq!(missing.answer_is_over(), end == length);
                if end == length {
                    assert_eq!(arrived.takes_whole(), Some(file));
                    return Ok(());
                }
            }
            assert_eq!(arrived.takes_whole(), None);
            counts = end.min(length - 1);
        }
        assert_eq!(arrived.takes_what_counts(), file[..counts]);
    }
}

/// One request, whose tries bring the same last byte again and again, as its answer never ends. Only bytes that come for the first time are progress.
#[tokio::test(start_paused = true)]
async fn bytes_that_a_later_try_brings_again_are_no_progress() {
    let progress = Progress::default();
    let arrived = Arrived::none_of(4, progress.clone());
    let part = FilePart {
        length: 4,
        ..whole_file()
    };
    assert_eq!(progress.last(), None);
    let first = arrived.missing_of(&part);
    first.add(b"01").unwrap();
    let begun = Instant::now();
    assert_eq!(progress.last(), Some(begun));

    time::advance(SECOND).await;
    first.add(b"").unwrap();
    assert_eq!(progress.last(), Some(begun), "nothing has come");
    let second = arrived.missing_of(&part);
    assert!(first.add(b"2").is_err());
    assert_eq!(progress.last(), Some(begun), "an older try counts no more");
    second.add(b"23").unwrap();
    let later = begun + SECOND;
    assert_eq!(progress.last(), Some(later));

    for _ in 0..3 {
        time::advance(SECOND).await;
        let again = arrived.missing_of(&part);
        assert_eq!(
            again.part.length, 1,
            "the last byte counts once its answer has ended"
        );
        again.add(b"3").unwrap();
        assert!(again.add(b"4").is_err());
        assert_eq!(progress.last(), Some(later));
    }
}
