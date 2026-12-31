//! The project's own trial run, against a hub in memory that speaks AMQP.

use std::future::pending;
use std::io;
use std::panic;
use std::pin::Pin;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::task::{Context, Poll, Waker};
use std::time::Duration;

use tokio::io::{AsyncRead, AsyncWrite, DuplexStream, ReadBuf, duplex};
use tokio::sync::oneshot;
use tokio::time::Instant;

use super::bytes::NULL;
use super::frames::{SECRET, command};
use super::messages::{message, message_with, time_of};
use super::speaking_hub::{Credential, NAMESPACE, SpeakingHub, Way, date, good_tokens, settles};
use super::stand_in::{HandsOver, StandIn};
use crate::ReadError;
use crate::Timestamp;
use crate::capture::batch::BatchError;
use crate::capture::limits::Limits;
use crate::event::position::EventPosition;
use crate::live::first_hub_read::{
    Copied, FirstHubEnd, FirstHubItem, FirstHubOutcome, FirstHubSource, FirstHubStart,
    TrialPartition, first_hub_read, first_joined_read, reads,
};
use crate::live::hub::{Condition, Ending, EndingKind, Step};
use crate::live::hub_names::HubNames;
use crate::live::hub_question::{HubQuestion, NoRange};
use crate::live::hub_receiver::Dial;
use crate::live::live_read::{HubMismatch, LiveReadError, Trouble};
use crate::live::progress::Progress;
use crate::live::reader::{LiveError, LiveFault};
use crate::live::steps::LiveStart;
use crate::partition::Item;
use crate::partition::files_error::FilesError;
use crate::partition::joined_read::JoinedReadError;
use crate::partition::joined_read::at_the_end::LaterFiles;
use crate::partition::listed_file::{Content, ListedFile};
use crate::partition::memory_read::MemoryRead;
use crate::partition::resume::Reference;
use crate::partition::tests::numbered;
use crate::partition::tests::shelf::Shelf;
use crate::question::PartitionRange;
use crate::retry::run::{SharedPanic, caught};
use crate::retry::steps::{EndReason, RequestEnd};
use crate::storage::first_read::FirstReadSource;

const MINUTE: Duration = Duration::from_secs(60);

/// What came from the hub, with the number of the connection.
type Heard = Arc<Mutex<Vec<(u64, Vec<u8>)>>>;

/// Without a hub that knows the truth, no question gets an answer that helps.
#[derive(Clone)]
struct Answers(Option<StandIn>);

impl HubQuestion for Answers {
    fn asks(&self) -> impl Future<Output = Result<PartitionRange, NoRange>> + Send + 'static {
        let truth = self.0.as_ref().map(HubQuestion::asks);
        async move {
            match truth {
                Some(truth) => truth.await,
                None => Err(NoRange::Other),
            }
        }
    }
}

struct Trial {
    hub: SpeakingHub,
    heard: Heard,
    items: Vec<String>,
    answers: Answers,
}

impl Trial {
    fn with(messages: impl IntoIterator<Item = (i64, Vec<u8>)>) -> Self {
        // The first look at the date sets its clock.
        date();
        let stand_in = StandIn::new(HandsOver::One, 1);
        for (number, message) in messages {
            stand_in.gets(number, message);
        }
        Self {
            hub: SpeakingHub::new(stand_in),
            heard: Heard::default(),
            items: Vec::new(),
            answers: Answers(None),
        }
    }

    fn partition(&self) -> TrialPartition<SpeakingHub, Answers> {
        self.partition_over(self.hub.clone())
    }

    fn partition_over<D: Dial>(&self, dial: D) -> TrialPartition<D, Answers> {
        let names = HubNames::of(NAMESPACE, None, "readings", "$Default", "3").unwrap();
        let heard = Arc::clone(&self.heard);
        let heard = move |connection, bytes: &[u8]| {
            heard.lock().unwrap().push((connection, bytes.to_vec()));
        };
        let answers = self.answers.clone();
        TrialPartition::new(dial, names, good_tokens(), answers, Arc::new(heard))
    }

    /// Reads until so many items have come. Without a number, until the read ends by itself.
    async fn goes(
        &mut self,
        files: Option<(MemoryRead<'_>, LaterFiles)>,
        start: FirstHubStart<'_>,
        most: Option<usize>,
    ) -> FirstHubOutcome {
        let partition = self.partition();
        let (stop, stopped) = oneshot::channel::<()>();
        let mut stop = Some(stop);
        let items = &mut self.items;
        let each = |item: FirstHubItem<'_>| {
            items.push(match item {
                FirstHubItem::Event {
                    event,
                    offset,
                    is_live,
                } => {
                    let source = if is_live { "hub" } else { "files" };
                    format!("{} at {offset}, {source}", event.sequence_number())
                }
                FirstHubItem::Gap {
                    reason,
                    last_known,
                    next_found,
                } => format!("{reason} {last_known:?} {next_found:?}"),
                FirstHubItem::ModeChange { reference } => format!("change at {reference}"),
            });
            if Some(items.len()) == most {
                drop(stop.take());
            }
        };
        let stops = async {
            // Nobody sends. The other side is dropped.
            drop(stopped.await);
        };
        reads(partition, files, start.try_into().unwrap(), each, stops).await
    }
}

fn numbers(numbers: impl IntoIterator<Item = i64>) -> Vec<(i64, Vec<u8>)> {
    let numbers = numbers.into_iter();
    numbers.map(|number| (number, message(number))).collect()
}

#[tokio::test(start_paused = true)]
async fn the_hub_alone_gives_its_events_until_the_program_stops() {
    let mut trial = Trial::with(numbers([1, 2, 4, 5]));
    let outcome = trial.goes(None, FirstHubStart::Earliest, Some(4)).await;
    assert_eq!(
        trial.items,
        [
            "1 at 1, hub",
            "2 at 2, hub",
            // Nobody could say what the jump means.
            "live-continuity-unproven Some(2) Some(4)",
            "4 at 4, hub"
        ]
    );
    let expected = FirstHubOutcome {
        events_of_the_hub: 3,
        gaps: 1,
        connections: 1,
        last_sequence_number: Some(4),
        ..FirstHubOutcome::default()
    };
    assert_eq!(outcome, expected);
    // The stop lets go of the receiver, and the hub hears of it.
    settles().await;
    assert_eq!(trial.hub.stand_in.still_open(), 0);
    assert_eq!(trial.hub.seen().closes, 1);
}

/// The hub still holds the event before the jump. So the number was never there, and nothing is missing.
#[tokio::test(start_paused = true)]
async fn a_jump_that_the_hub_explains_gives_no_item() {
    let mut trial = Trial::with(numbers([1, 2, 4, 5]));
    trial.answers = Answers(Some(trial.hub.stand_in.clone()));
    let outcome = trial.goes(None, FirstHubStart::Earliest, Some(3)).await;
    assert_eq!(trial.items, ["1 at 1, hub", "2 at 2, hub", "4 at 4, hub"]);
    assert_eq!((outcome.gaps, outcome.end), (0, None));
}

#[tokio::test(start_paused = true)]
async fn a_read_behind_an_event_begins_with_the_next_one() {
    let start = |offset| FirstHubStart::Behind {
        sequence_number: 2,
        enqueued_time: time_of(2),
        offset,
    };
    let mut trial = Trial::with(numbers(1..=4));
    let outcome = trial.goes(None, start("2"), Some(2)).await;
    assert_eq!(trial.items, ["3 at 3, hub", "4 at 4, hub"]);
    assert_eq!(outcome.end, None);
    // The event itself is compared.
    let mut trial = Trial::with(numbers(1..=4));
    trial.goes(None, start("x"), Some(1)).await;
    assert_eq!(trial.items, ["position-unproven Some(2) None"]);
}

/// The events of the file as the hub has them, and later ones with these numbers.
fn beside(file: &[u8], later: impl IntoIterator<Item = i64>) -> Vec<(i64, Vec<u8>)> {
    let listed = [ListedFile {
        name: "a",
        content: Content::Bytes(file),
    }];
    let mut read = MemoryRead::from_the_earliest(&listed, Limits::default());
    let Some(Ok(Item::Events(events))) = read.next() else {
        panic!("no events")
    };
    let mut time = 0;
    let mut messages: Vec<_> = events
        .events()
        .map(|event| {
            time = event.enqueued_time().unix_milliseconds();
            let number = event.sequence_number();
            (number, message_with(number, time, event.offset()))
        })
        .collect();
    messages.extend(later.into_iter().map(|number| {
        let offset = format!("{number}00");
        (number, message_with(number, time + number, &offset))
    }));
    messages
}

#[tokio::test(start_paused = true)]
async fn the_files_and_the_hub_give_one_stream() {
    let file = numbered(&[&[1, 2, 3]]);
    let listed = [ListedFile {
        name: "a",
        content: Content::Bytes(&file),
    }];
    let mut trial = Trial::with(beside(&file, [4]));
    let files = MemoryRead::from_the_earliest(&listed, Limits::default());
    let outcome = trial
        .goes(
            Some((files, Shelf::with(&listed).later())),
            FirstHubStart::Earliest,
            Some(5),
        )
        .await;
    assert_eq!(
        trial.items,
        [
            "1 at 100, files",
            "2 at 200, files",
            "3 at 300, files",
            "change at 3",
            "4 at 400, hub"
        ]
    );
    let expected = FirstHubOutcome {
        events_of_files: 3,
        events_of_the_hub: 1,
        files: 1,
        // The first one only asks where the hub begins.
        connections: 2,
        last_sequence_number: Some(4),
        ..FirstHubOutcome::default()
    };
    assert_eq!(outcome, expected);
    let heard = trial.heard.lock().unwrap();
    let mut connections: Vec<_> = heard.iter().map(|(connection, _)| *connection).collect();
    connections.sort_unstable();
    connections.dedup();
    assert_eq!(connections, [1, 2]);
}

#[tokio::test(start_paused = true)]
async fn an_ending_names_its_kind_its_step_and_a_known_condition() {
    let mut trial = Trial::with(numbers([1]));
    let stand_in = trial.hub.stand_in.clone();
    tokio::spawn(async move {
        settles().await;
        stand_in.ends(EndingKind::TakenOver, Some(Condition::LinkStolen));
    });
    let outcome = trial.goes(None, FirstHubStart::Earliest, None).await;
    let end = outcome.end.unwrap();
    assert_eq!(end.kind, "ended: TakenOver");
    assert_eq!(end.step.as_deref(), Some("Receiving"));
    assert_eq!(end.condition.as_deref(), Some("amqp:link:stolen"));
    assert_eq!(outcome.events_of_the_hub, 1);
    // A refused token.
    let mut trial = Trial::with([]);
    trial.hub.manner().statuses = [401].into();
    let outcome = trial.goes(None, FirstHubStart::Earliest, None).await;
    let end = FirstHubEnd {
        kind: "not-opened: TokenRefused".to_owned(),
        step: Some("SigningIn".to_owned()),
        condition: None,
        tries: None,
    };
    let expected = FirstHubOutcome {
        connections: 1,
        end: Some(end),
        ..FirstHubOutcome::default()
    };
    assert_eq!(outcome, expected);
}

/// A hub that keeps each byte that it has sent, for each connection. The first dial can fail.
#[derive(Clone)]
struct Recorded {
    hub: SpeakingHub,
    sent: Arc<Mutex<Vec<Vec<u8>>>>,
    first_fails: Arc<AtomicBool>,
}

struct Sending {
    bytes: DuplexStream,
    connection: usize,
    sent: Arc<Mutex<Vec<Vec<u8>>>>,
}

impl Dial for Recorded {
    type Bytes = DuplexStream;

    async fn dial(&self, progress: &Progress) -> Result<DuplexStream, Ending> {
        if self.first_fails.swap(false, Ordering::Relaxed) {
            return Err(progress.ending(EndingKind::ConnectionFailed, None));
        }
        let (ours, bytes) = duplex(100);
        let connection = {
            let mut sent = self.sent.lock().unwrap();
            sent.push(Vec::new());
            sent.len() - 1
        };
        let sent = Arc::clone(&self.sent);
        tokio::spawn(self.hub.talks_over(Sending {
            bytes,
            connection,
            sent,
        }));
        Ok(ours)
    }
}

impl AsyncRead for Sending {
    fn poll_read(
        mut self: Pin<&mut Self>,
        context: &mut Context<'_>,
        into: &mut ReadBuf<'_>,
    ) -> Poll<io::Result<()>> {
        Pin::new(&mut self.bytes).poll_read(context, into)
    }
}

impl AsyncWrite for Sending {
    fn poll_write(
        mut self: Pin<&mut Self>,
        context: &mut Context<'_>,
        bytes: &[u8],
    ) -> Poll<io::Result<usize>> {
        let polled = Pin::new(&mut self.bytes).poll_write(context, bytes);
        if let Poll::Ready(Ok(count)) = polled {
            self.sent.lock().unwrap()[self.connection].extend(&bytes[..count]);
        }
        polled
    }

    fn poll_flush(mut self: Pin<&mut Self>, context: &mut Context<'_>) -> Poll<io::Result<()>> {
        Pin::new(&mut self.bytes).poll_flush(context)
    }

    fn poll_shutdown(mut self: Pin<&mut Self>, context: &mut Context<'_>) -> Poll<io::Result<()>> {
        Pin::new(&mut self.bytes).poll_shutdown(context)
    }
}

impl Trial {
    fn recorded(&self, first_fails: bool) -> Recorded {
        Recorded {
            hub: self.hub.clone(),
            sent: Arc::default(),
            first_fails: Arc::new(first_fails.into()),
        }
    }

    /// Reads both sources from the earliest event, until the event with this number.
    async fn joined(&self, dial: Recorded, file: &[u8], last: i64) -> FirstHubOutcome {
        let listed = [ListedFile {
            name: "a",
            content: Content::Bytes(file),
        }];
        let files = MemoryRead::from_the_earliest(&listed, Limits::default());
        let (stop, stopped) = oneshot::channel::<()>();
        let mut stop = Some(stop);
        let each = |item: FirstHubItem<'_>| {
            if matches!(item, FirstHubItem::Event { event, .. } if event.sequence_number() == last)
            {
                drop(stop.take());
            }
        };
        let stops = async {
            drop(stopped.await);
        };
        let start = LiveStart::Earliest;
        reads(
            self.partition_over(dial),
            Some((files, Shelf::with(&listed).later())),
            start,
            each,
            stops,
        )
        .await
    }
}

/// Every byte that the hub has sent is there, once and in order, under the number of its connection, up to its last word.
#[tokio::test(start_paused = true)]
async fn the_copy_is_what_the_hub_sent_on_each_connection() {
    let file = numbered(&[&[1, 2, 3]]);
    let trial = Trial::with(beside(&file, [4, 5]));
    let dial = trial.recorded(false);
    let outcome = trial.joined(dial.clone(), &file, 5).await;
    assert_eq!((outcome.end, outcome.connections), (None, 2));
    settles().await;
    let mut copies = vec![Vec::<u8>::new(); 2];
    for (connection, bytes) in &*trial.heard.lock().unwrap() {
        copies[usize::try_from(*connection).unwrap() - 1].extend(bytes);
    }
    let sent = dial.sent.lock().unwrap();
    assert_eq!(sent.len(), 2);
    // Both sides have said their last word on each.
    assert_eq!(trial.hub.seen().closes, 2);
    for (copy, sent) in copies.iter().zip(&*sent) {
        assert!(copy.len() > 500 && copy == sent);
        assert!(copy.ends_with(&command(0, 0x18, &[NULL])), "no last word");
    }
}

/// The next try opens one, and the read goes on.
#[tokio::test(start_paused = true)]
async fn a_connection_that_never_opened_does_not_count() {
    let file = numbered(&[&[1]]);
    let trial = Trial::with(beside(&file, []));
    let dial = trial.recorded(true);
    let outcome = trial.joined(dial.clone(), &file, 1).await;
    // The first one has failed.
    assert!(!dial.first_fails.load(Ordering::Relaxed));
    assert_eq!((outcome.end, outcome.connections), (None, 1));
}

/// The hub is asked again for five minutes, and then the ending says what failed last.
#[tokio::test(start_paused = true)]
async fn a_hub_that_stays_away_ends_the_read_after_the_usual_time() {
    let mut trial = Trial::with([]);
    trial.hub.stand_in.fails_openings(std::iter::repeat_n(
        (
            EndingKind::TooBusy,
            Step::OpeningTheReceiver,
            Some(Condition::ServerBusy),
        ),
        1_000,
    ));
    let began = Instant::now();
    let outcome = trial.goes(None, FirstHubStart::Earliest, None).await;
    let time = began.elapsed();
    assert!(time > 4 * MINUTE && time <= 5 * MINUTE, "{time:?}");
    assert!(outcome.connections > 5);
    let end = FirstHubEnd {
        kind: "gave-up: WaitTooLong: TooBusy".to_owned(),
        step: Some("OpeningTheReceiver".to_owned()),
        condition: Some("com.microsoft:server-busy".to_owned()),
        tries: outcome.end.as_ref().unwrap().tries,
    };
    let (tries, tried_for) = end.tries.unwrap();
    assert_eq!(tries, trial.hub.stand_in.openings());
    assert!(tried_for > 4 * MINUTE && tried_for <= time);
    assert_eq!(outcome.end, Some(end));
}

const BUSY: Ending = Ending {
    kind: EndingKind::TooBusy,
    step: Step::Receiving,
    condition: Some(Condition::ServerBusy),
    connection: None,
};

fn known() -> Reference {
    Reference {
        position: EventPosition {
            sequence_number: 7,
            enqueued_time: Timestamp::new(70),
        },
        offset: SECRET.to_owned(),
    }
}

/// The endings of a read of the hub, each with its word.
fn endings_of_the_hub() -> Vec<(LiveReadError, &'static str)> {
    let last_sequence_number = Some(7);
    let gave_up = |trouble| LiveReadError::GaveUp {
        end: RequestEnd {
            reason: EndReason::TimeIsUp,
            elapsed: MINUTE,
            tries: 3,
            last_failure: None,
        },
        trouble,
        last_sequence_number,
    };
    let refused = NoRange::OutOfMemory;
    let fault = LiveError::Event {
        fault: LiveFault::OffsetUnusable,
        sequence_number: Some(7),
        enqueued_time: None,
    };
    let panic = caught(|| -> () { panic::resume_unwind(Box::new(SECRET)) }).unwrap_err();
    let mismatch = HubMismatch {
        expected: known(),
        found: known(),
    };
    vec![
        (
            LiveReadError::NotOpened {
                ending: BUSY,
                last_sequence_number,
            },
            "not-opened: TooBusy",
        ),
        (
            LiveReadError::Ended {
                ending: BUSY,
                last_sequence_number,
            },
            "ended: TooBusy",
        ),
        (
            gave_up(Some(Trouble::Ended(BUSY))),
            "gave-up: TimeIsUp: TooBusy",
        ),
        (gave_up(Some(Trouble::NothingCame)), "gave-up: TimeIsUp"),
        (
            LiveReadError::StrategyPanicked(SharedPanic::of(panic)),
            "strategy-panicked",
        ),
        (
            LiveReadError::NotAsked {
                why: refused,
                last_sequence_number,
            },
            "not-asked: OutOfMemory",
        ),
        (fault.into(), "message: OffsetUnusable"),
        (
            LiveError::Memory(BatchError::Allocation(1)).into(),
            "out-of-memory",
        ),
        (Box::new(mismatch).into(), "position-mismatch"),
        (
            LiveReadError::PlaceRefused {
                place: known().position,
                ending: BUSY,
            },
            "place-refused: TooBusy",
        ),
        (
            LiveReadError::NotTheSame {
                awaited: known().position,
                found: known().position,
            },
            "not-the-same",
        ),
    ]
}

/// Those of a read of both sources. The hub's own come beside them.
fn endings_of_both() -> Vec<(JoinedReadError, &'static str)> {
    let position = known().position;
    let no_answer = |trouble| JoinedReadError::NoAnswer {
        time: MINUTE,
        trouble,
    };
    vec![
        (
            FilesError::Read(ReadError::OutOfMemory).into(),
            "files: out-of-memory",
        ),
        (no_answer(Some(Trouble::Ended(BUSY))), "no-answer: TooBusy"),
        (no_answer(Some(Trouble::NotOpenYet)), "no-answer"),
        (no_answer(None), "no-answer"),
        (
            JoinedReadError::TwoEvents {
                files: known(),
                hub: known(),
            },
            "two-events",
        ),
        (
            JoinedReadError::TwoHistories {
                files: position,
                hub: position,
            },
            "two-histories",
        ),
        (
            JoinedReadError::HubLacksTheLast {
                last: position,
                next: None,
            },
            "hub-lacks-the-last",
        ),
        (
            JoinedReadError::WouldMiss {
                missing: position,
                last_sequence_number: None,
            },
            "would-miss",
        ),
    ]
}

/// The report of a trial run is read by these words. An ending of a receiver also has its step and its condition, and nothing shows a text of the hub's.
#[test]
fn each_ending_has_its_words() {
    let of_the_hub = endings_of_the_hub().into_iter();
    let all = of_the_hub.map(|(error, word)| (error.into(), word));
    for (error, word) in all.chain(endings_of_both()) {
        let end = FirstHubEnd::from(&error);
        assert_eq!(end.kind, word);
        let of_a_receiver = word.ends_with(": TooBusy");
        let step = of_a_receiver.then_some("Receiving");
        let condition = of_a_receiver.then_some("com.microsoft:server-busy");
        assert_eq!(end.step.as_deref(), step, "{word}");
        assert_eq!(end.condition.as_deref(), condition, "{word}");
        let tries = word.starts_with("gave-up").then_some((3, MINUTE));
        assert_eq!(end.tries, tries, "{word}");
        assert!(!format!("{end:?}").contains(SECRET), "{word}");
    }
}

/// The program stops at the gap item. The error stands right behind it, and nobody looks there.
#[tokio::test(start_paused = true)]
async fn nothing_is_looked_at_behind_a_stop() {
    let start = FirstHubStart::Behind {
        sequence_number: 2,
        enqueued_time: time_of(2) + 1,
        offset: "2",
    };
    let mut trial = Trial::with(numbers(1..=4));
    let outcome = trial.goes(None, start, Some(1)).await;
    assert_eq!(trial.items, ["position-mismatch Some(2) None"]);
    assert_eq!(outcome.end, None);
    // Without a stop, it comes.
    let mut trial = Trial::with(numbers(1..=4));
    let outcome = trial.goes(None, start, None).await;
    assert_eq!(outcome.end.unwrap().kind, "position-mismatch");
}

/// The first connection has only asked where the hub begins.
#[tokio::test(start_paused = true)]
async fn a_stop_at_the_last_event_of_the_files_opens_no_other_connection() {
    let file = numbered(&[&[1, 2, 3]]);
    let trial = Trial::with(beside(&file, [4]));
    let dial = trial.recorded(false);
    let outcome = trial.joined(dial.clone(), &file, 3).await;
    settles().await;
    assert_eq!((outcome.end, outcome.connections), (None, 1));
    assert_eq!((outcome.events_of_files, outcome.events_of_the_hub), (3, 0));
    assert_eq!(dial.sent.lock().unwrap().len(), 1);
}

/// The years 1 to 9999 are times. Nobody is asked for anything else.
#[tokio::test]
async fn a_start_at_no_time_ends_it_at_once() {
    let source = FirstHubSource {
        host: NAMESPACE,
        hub: "readings",
        consumer_group: "$Default",
        partition: "3",
    };
    for enqueued_time in [i64::MIN, -62_135_596_800_001, 253_402_300_800_000, i64::MAX] {
        let credential = Credential::doing(&[Way::GivesFor(3_600)]);
        let start = FirstHubStart::Behind {
            sequence_number: 1,
            enqueued_time,
            offset: "1",
        };
        let outcome = first_hub_read(
            source,
            start,
            Arc::<Credential>::clone(&credential),
            Arc::new(|_, _| {}),
            |_| {},
            pending(),
        );
        assert_eq!(outcome.await.end.unwrap().kind, "start: no time");
        assert!(credential.calls().is_empty());
    }
    for enqueued_time in [-62_135_596_800_000, 253_402_300_799_999] {
        let start = FirstHubStart::Behind {
            sequence_number: 1,
            enqueued_time,
            offset: "1",
        };
        assert!(LiveStart::try_from(start).is_ok());
    }
}

/// The control: the hub has seen the token, and what it sent stands in the copy.
#[tokio::test(start_paused = true)]
async fn the_copy_has_what_the_hub_sent_and_no_token() {
    let has = |bytes: &[u8], part: &[u8]| (0..bytes.len()).any(|at| bytes[at..].starts_with(part));
    for on_the_way in [1 << 16, 7] {
        let mut trial = Trial::with(numbers([1, 2]));
        trial.hub.manner().on_the_way = on_the_way;
        trial.goes(None, FirstHubStart::Earliest, Some(2)).await;
        let token = trial.hub.seen().tokens[0].0.clone();
        assert!(!token.is_empty());
        let heard = trial.heard.lock().unwrap();
        let copy: Vec<u8> = heard.iter().flat_map(|(_, bytes)| bytes.clone()).collect();
        assert!(heard.iter().all(|(_, bytes)| !bytes.is_empty()));
        assert!(copy.starts_with(b"AMQP\x03\x01\x00\x00"));
        assert!(has(&copy, &message(1)) && has(&copy, &message(2)));
        assert!(!has(&copy, token.as_bytes()));
    }
}

/// Whoever reads can have something in the buffer already.
#[test]
fn the_copy_has_only_what_is_new() {
    let heard = Heard::default();
    let copies = Arc::clone(&heard);
    let mut copied = Copied {
        bytes: &b"new"[..],
        connection: 7,
        heard: Arc::new(move |connection, bytes: &[u8]| {
            copies.lock().unwrap().push((connection, bytes.to_vec()));
        }),
    };
    let mut buffer = [0; 8];
    let mut into = ReadBuf::new(&mut buffer);
    into.put_slice(b"old");
    let polled =
        Pin::new(&mut copied).poll_read(&mut Context::from_waker(Waker::noop()), &mut into);
    assert!(matches!(polled, Poll::Ready(Ok(()))));
    assert_eq!(into.filled(), b"oldnew");
    assert_eq!(*heard.lock().unwrap(), [(7, b"new".to_vec())]);
}

/// Nothing goes out, and the error has nothing of the setting.
#[tokio::test]
async fn a_wrong_setting_ends_it_at_once() {
    let right = FirstHubSource {
        host: NAMESPACE,
        hub: "readings",
        consumer_group: "$Default",
        partition: "3",
    };
    let wrong = "Endpoint=sb://x/;SharedAccessKey=x";
    for (source, fault) in [
        (
            FirstHubSource {
                host: wrong,
                ..right
            },
            "Host",
        ),
        (
            FirstHubSource {
                hub: wrong,
                ..right
            },
            "Name",
        ),
        (
            FirstHubSource {
                consumer_group: wrong,
                ..right
            },
            "Name",
        ),
        (
            FirstHubSource {
                partition: wrong,
                ..right
            },
            "Name",
        ),
    ] {
        let credential = Credential::doing(&[Way::GivesFor(3_600)]);
        let files = FirstReadSource {
            container: "https://contoso.example/capture",
            namespace: "contoso",
            hub: "readings",
            partition: "3",
        };
        let alone = first_hub_read(
            source,
            FirstHubStart::Earliest,
            Arc::<Credential>::clone(&credential),
            Arc::new(|_, _| {}),
            |_| {},
            pending(),
        );
        let joined = first_joined_read(
            files,
            source,
            Arc::<Credential>::clone(&credential),
            Arc::new(|_, _| {}),
            |_| {},
            pending(),
        );
        for outcome in [alone.await, joined.await] {
            let end = outcome.end.unwrap();
            assert_eq!(end.kind, format!("setting of the hub: {fault}"));
        }
        assert!(credential.calls().is_empty());
    }
}

#[tokio::test]
async fn a_wrong_setting_of_the_files_ends_the_joined_read() {
    let hub = FirstHubSource {
        host: NAMESPACE,
        hub: "readings",
        consumer_group: "$Default",
        partition: "3",
    };
    let right = FirstReadSource {
        container: "https://contoso.example/capture",
        namespace: "contoso",
        hub: "readings",
        partition: "3",
    };
    for (files, kind) in [
        (
            FirstReadSource {
                container: "http://contoso.example/capture",
                ..right
            },
            "files: address: Scheme",
        ),
        (
            FirstReadSource {
                partition: "4",
                ..right
            },
            "two-partitions",
        ),
        (
            FirstReadSource {
                hub: "others",
                ..right
            },
            "two-partitions",
        ),
        (
            FirstReadSource {
                namespace: "contoso-2",
                ..right
            },
            "two-partitions",
        ),
    ] {
        let credential = Credential::doing(&[Way::GivesFor(3_600)]);
        let outcome = first_joined_read(
            files,
            hub,
            Arc::<Credential>::clone(&credential),
            Arc::new(|_, _| {}),
            |_| {},
            pending(),
        );
        assert_eq!(outcome.await.end.unwrap().kind, kind);
        assert!(credential.calls().is_empty());
    }
}

#[test]
fn what_the_trial_run_takes_and_gives_shows_no_setting_and_no_offset() {
    let source = FirstHubSource {
        host: SECRET,
        hub: SECRET,
        consumer_group: SECRET,
        partition: SECRET,
    };
    let start = FirstHubStart::Behind {
        sequence_number: 1,
        enqueued_time: 1,
        offset: SECRET,
    };
    let shown = format!("{source:?}{source:#?}{start:?}{start:#?}");
    assert!(!shown.contains(SECRET));
    let file = numbered(&[&[1]]);
    let listed = [ListedFile {
        name: "a",
        content: Content::Bytes(&file),
    }];
    let mut read = MemoryRead::from_the_earliest(&listed, Limits::default());
    let Some(Ok(Item::Events(events))) = read.next() else {
        panic!("no event")
    };
    let item = FirstHubItem::Event {
        event: events.events().next().unwrap(),
        offset: SECRET,
        is_live: true,
    };
    assert!(!format!("{item:?}{item:#?}").contains(SECRET));
}
