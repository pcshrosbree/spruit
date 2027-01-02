//! A read of the files and the hub that starts at a sequence number, up to its first event (decision 0164): what the hub is asked, what an answer
//! means for the files, and which source has the first event. The shared cases show the rest.
//!
//! In most of these tests the read starts at 3, and the files hold 5 and 6 behind that.

use std::fmt::Write as _;
use std::pin::pin;
use std::sync::Arc;
use std::task::{Context, Poll, Waker};
use std::time::Duration;

use serde_json::{Value, json};
use tokio::time::{Instant, timeout_at};

use super::Files;
use super::made_files::FileMaker;
use super::shelf::Shelf;
use crate::event::position::EventPosition;
use crate::live::hub::{EndingKind, Place, Step};
use crate::live::hub_question::NoRange;
use crate::live::hub_tries::HubAccess;
use crate::live::live_read::LiveReadError;
use crate::live::number_start::SoughtStart;
use crate::live::tests::hub_question_tests::a_panic;
use crate::live::tests::messages::{message, message_with, time_of, unreadable, without_an_offset};
use crate::live::tests::stand_in::questions::{Answer, range, range_at};
use crate::live::tests::stand_in::{HandsOver, StandIn};
use crate::live::tests::strategies::{Call, Noting, asking, silence};
use crate::partition::behind_the_files::WaitTimes;
use crate::partition::join::{Look, look};
use crate::partition::joined_read::at_the_end::LaterFiles;
use crate::partition::joined_read::{
    JoinedItem, JoinedRead, JoinedReadError, JoinedTimes, Origin, WhyElsewhere,
};
use crate::question::PartitionRange;

pub(super) const ANSWER_TIME: Duration = Duration::from_secs(10);
/// How long the read waits in these tests.
pub(super) const TIMES: JoinedTimes = JoinedTimes {
    answer: ANSWER_TIME,
    waits: WaitTimes {
        listing_interval: Duration::from_secs(1),
        check_interval: Duration::from_secs(12),
        silence: Duration::from_secs(30),
    },
};
/// So many bytes of a file come with one request.
const PART: usize = 150;
pub(super) const SECOND: Duration = Duration::from_secs(1);
const SILENCE: Duration = Duration::from_secs(60);
const NEVER: Answer = Ok(PartitionRange::NeverHadAnEvent);
/// No other try can help.
const REFUSED: Answer = Err(NoRange::RightRefused);
/// Another one can.
const BUSY: Answer = Err(NoRange::TooBusy);

pub(super) struct Stage {
    pub(super) hub: StandIn,
    pub(super) shelf: Shelf,
    pub(super) read: JoinedRead<StandIn>,
    pub(super) strategy: Arc<Noting>,
    /// The last error.
    pub(super) error: Option<JoinedReadError>,
}

impl Stage {
    /// A read at this number, of files with one block each. The hub has had the events up to `newest`, and still holds those from `oldest` on.
    fn new(number: i64, files: &[&[i64]], [oldest, newest]: [i64; 2]) -> Self {
        let files = files.iter().map(|numbers| {
            let events = numbers.iter();
            json!([events
                .map(|number| event(*number, Some(time_of(*number))))
                .collect::<Vec<_>>()])
        });
        Self::with(number, files, [oldest, newest])
    }

    /// The same with the blocks of each file.
    fn with(
        number: i64,
        blocks: impl IntoIterator<Item = Value>,
        [oldest, newest]: [i64; 2],
    ) -> Self {
        let files = blocks
            .into_iter()
            .map(|blocks| json!({ "blocks": blocks, "fault": null }));
        Self::reads(files, [oldest, newest], |later, hub, access| {
            let start = SoughtStart::at(Some(number)).unwrap();
            JoinedRead::at_a_number(later, start, hub, 10, TIMES, access)
        })
    }

    /// Any read of such files, each with its blocks and its fault.
    pub(super) fn reads(
        files: impl IntoIterator<Item = Value>,
        [oldest, newest]: [i64; 2],
        read: impl FnOnce(LaterFiles, StandIn, HubAccess) -> JoinedRead<StandIn>,
    ) -> Self {
        let maker = FileMaker::new();
        let files = files.into_iter().map(|file| maker.make(&file));
        let files = Files::with_states(files);
        let hub = StandIn::new(HandsOver::All, 100);
        for number in 0..=newest {
            hub.gets(number, message(number));
        }
        hub.removes_up_to(oldest - 1);
        let strategy = Noting::waiting([]);
        let access = HubAccess {
            silence: silence(SILENCE),
            ..asking(Arc::clone(&strategy), None)
        };
        let shelf = Shelf::with(&files.listed());
        // No file comes in one piece.
        shelf.gives_parts_of(PART);
        let read = read(shelf.later(), hub.clone(), access);
        Self {
            hub,
            shelf,
            read,
            strategy,
            error: None,
        }
    }

    /// What comes while the program waits for so long: each event with the first letter of its origin, each gap item with its two events, each switch, and
    /// the kind of the error.
    pub(super) async fn waits(&mut self, time: Duration) -> String {
        let end = Instant::now() + time;
        let mut words = String::new();
        loop {
            let next = match timeout_at(end, self.read.next()).await {
                Ok(next) => Some(next),
                Err(_) => {
                    match pin!(self.read.next()).poll(&mut Context::from_waker(Waker::noop())) {
                        Poll::Ready(next) => Some(next),
                        Poll::Pending => None,
                    }
                }
            };
            match next {
                None => return words,
                Some(None) => {
                    assert!(self.error.is_some(), "the read has ended without a word");
                    return words;
                }
                Some(Some(Ok(item))) => written(&item, &mut words),
                Some(Some(Err(error))) => {
                    let debug = format!("{error:?}, {error}");
                    assert!(!debug.contains("secret"), "an offset is the program's data");
                    words += kind_of(&error);
                    self.error = Some(error);
                }
            }
        }
    }

    pub(super) async fn now(&mut self) -> String {
        self.waits(Duration::ZERO).await
    }

    fn says(&self, answers: impl IntoIterator<Item = Answer>) {
        self.hub.is_told_to_say(answers);
    }

    /// The hub was opened, and asked, so often.
    pub(super) fn asked(&self) -> (u64, usize) {
        (self.hub.openings(), self.hub.questions())
    }

    pub(super) fn error(&self) -> String {
        self.error.as_ref().unwrap().to_string()
    }
}

pub(super) fn event(number: i64, time: Option<i64>) -> Value {
    json!([number, time, number.to_string()])
}

pub(super) fn written(item: &JoinedItem, words: &mut String) {
    let number = |event: Option<EventPosition>| {
        event.map_or_else(|| "-".to_owned(), |event| event.sequence_number.to_string())
    };
    match item {
        JoinedItem::Events { origin, events } => {
            let letter = match origin {
                Origin::Files => 'f',
                Origin::Live => 'l',
            };
            for event in events.events() {
                write!(words, "{}{letter} ", event.sequence_number()).unwrap();
            }
        }
        JoinedItem::Gap(gap) => {
            let (last, next) = (number(gap.last_known), number(gap.next_found));
            write!(words, "{}[{last}..{next}] ", gap.reason.word()).unwrap();
        }
        JoinedItem::ModeChange(change) => {
            let word = match change.reason {
                WhyElsewhere::CaughtUp => "live",
                WhyElsewhere::FilesStalled => "stalled",
                WhyElsewhere::LivePositionExpired => "files",
            };
            write!(words, "{word}-at-{} ", change.reference).unwrap();
        }
    }
}

fn kind_of(error: &JoinedReadError) -> &'static str {
    match error {
        JoinedReadError::Files(_) => "files",
        JoinedReadError::Storage(_) => "storage",
        JoinedReadError::Hub(LiveReadError::NotStarted { .. }) => "not-started",
        JoinedReadError::Hub(LiveReadError::Message(_)) => "hubs-event",
        JoinedReadError::Hub(LiveReadError::StrategyPanicked(_)) => "panic",
        JoinedReadError::Hub(_) => "hub",
        JoinedReadError::NoAnswer { .. } => "no-answer",
        JoinedReadError::TwoEvents { .. } => "two-events",
        JoinedReadError::TwoEventsOneWithoutOffset { .. } => "two-events-one-offset",
        JoinedReadError::TwoHistories { .. } => "two-histories",
        JoinedReadError::HubBehindTheFiles { .. } => "hub-behind",
        JoinedReadError::PastUnreadable => "past-unreadable",
        JoinedReadError::OffsetNotFound { .. } => "not-found",
    }
}

/// The hub's newest event is this one of the tests' own.
fn names(oldest: i64, newest: i64) -> Answer {
    range_at(oldest, newest, time_of(newest))
}

/// The hub has named an event 8, and has removed it since. The files can still bring it, but not for ever.
#[tokio::test(start_paused = true)]
async fn a_read_that_has_heard_of_a_later_event_does_not_stay_behind_the_files_for_ever() {
    for (newest, expected) in [
        (8, "5f 6f stalled-at-6 live-position-missing[6..-] "),
        (6, "5f 6f "),
    ] {
        let mut stage = Stage::new(3, &[&[5, 6]], [newest + 1, newest]);
        let words = stage.waits(ANSWER_TIME * 8).await;
        assert!(words.ends_with(expected), "{words}");
    }
}

/// The hub named event 8 at the start, and its later answers are older than that one.
#[tokio::test(start_paused = true)]
async fn what_the_hub_said_at_the_start_counts_behind_the_files_too() {
    let mut stage = Stage::new(3, &[&[5, 6]], [9, 8]);
    let words = stage.waits(ANSWER_TIME - SECOND).await;
    assert!(words.ends_with("5f 6f "), "{words}");
    stage.says((0..100).map(|_| names(6, 6)));
    // Each check asks again and again for its whole answer time, since the answers are too old.
    // They show nothing at the switch either, so the read waits in the hub.
    assert_eq!(stage.waits(ANSWER_TIME * 12).await, "");
    stage.hub.gets(9, message(9));
    let words = stage.waits(SECOND).await;
    assert_eq!(words, "stalled-at-6 live-position-missing[6..9] 9l ");
}

/// The start is at 5. The hub names 8, then with an older answer 7, and then 10. The read begins with the files' 7, so the 7 takes no place of the 8.
#[tokio::test(start_paused = true)]
async fn a_name_up_to_the_first_event_of_the_files_hides_no_later_one() {
    let mut stage = Stage::new(5, &[&[3, 7, 9, 10]], [9, 10]);
    stage.says([names(4, 8), names(4, 7), names(9, 10)]);
    let words = stage.waits(ANSWER_TIME - SECOND).await;
    assert_eq!(words, "7f known-event-missing[7..9] 9f 10f live-at-10 ");
}

/// The read begins with the files' 9. Until that comes out, 6 to 8 keep their places, also while the hub is asked again. So of nineteen names, 7, 8 and 12 go, and nothing tells
/// of 12.
#[tokio::test(start_paused = true)]
async fn the_names_go_down_to_two_only_as_the_files_first_event_comes_out() {
    let mut stage = Stage::new(5, &[&[3, 9, 11, 13, 40]], [60, 60]);
    stage.says([names(6, 12), names(7, 13), names(8, 14)]);
    stage.says((15..=19).chain([40]).map(|newest| names(8, newest)));
    stage.says((41..=46).chain([60]).map(|newest| names(8, newest)));
    let words = stage.waits(ANSWER_TIME * 2).await;
    assert!(
        words.starts_with("start-unavailable[-..9] 9f 11f 13f 40f "),
        "{words}"
    );
}

/// The files begin with 7, and the hub gives a 6 before that. So the 7 that it has named is still to come, and the hub has lost it. It hides the loss: its oldest number lags.
#[tokio::test(start_paused = true)]
async fn a_name_up_to_the_first_event_of_the_files_counts_if_the_hub_begins_before_it() {
    let mut stage = Stage::new(5, &[&[3, 20]], [6, 20]);
    for number in (7..20).filter(|number| *number != 9) {
        stage.hub.loses(number);
    }
    stage.says([names(4, 8), names(4, 6)]);
    stage.says((0..10).map(|_| names(4, 20)));
    let words = stage.waits(ANSWER_TIME - SECOND).await;
    assert!(
        words.ends_with("6l live-position-missing[6..9] 9l 20l "),
        "{words}"
    );
}

/// The reader can't use the time of this message.
pub(super) fn without_a_time(number: i64) -> Vec<u8> {
    let mut message = message(number);
    let mut names = message.array_windows::<19>();
    let at = names.position(|name| name == b"x-opt-enqueued-time");
    message[at.unwrap()] = b'y';
    message
}

/// Nor the offset of this one, which has another time than the tests' own.
pub(super) fn another_without_an_offset(number: i64) -> Vec<u8> {
    without_its_offset(message_with(number, 77, "secret"))
}

fn without_its_offset(mut message: Vec<u8>) -> Vec<u8> {
    let mut names = message.array_windows::<12>();
    let at = names.position(|name| name == b"x-opt-offset");
    message[at.unwrap()] = b'y';
    message
}

#[test]
fn the_hubs_oldest_number_says_whether_the_hub_is_opened() {
    for (oldest, expected) in [
        (Some(6), Look::No),
        (Some(5), Look::ToCompare),
        (Some(4), Look::ForEarlierOnes),
        (None, Look::ForEarlierOnes),
    ] {
        assert_eq!(look(5, oldest), expected, "{oldest:?}");
    }
}

// What the files say.

#[tokio::test(start_paused = true)]
async fn a_number_that_the_files_hold_needs_nothing_from_the_hub() {
    let mut stage = Stage::new(5, &[&[1, 2], &[5, 6]], [0, 6]);
    stage.hub.answers_no_question();
    let item = stage.read.next().await.unwrap().unwrap();
    let mut words = String::new();
    written(&item, &mut words);
    assert_eq!((&*words, stage.asked()), ("5f 6f ", (0, 0)));
    assert_eq!(stage.now().await, "live-at-6 ");
}

/// The files hold nothing below 3, but the hub does.
#[tokio::test(start_paused = true)]
async fn the_files_own_gap_item_waits_for_the_hub_and_goes_if_that_has_the_number() {
    let mut stage = Stage::new(3, &[&[5, 6]], [0, 6]);
    stage.hub.answers_no_question();
    assert_eq!(stage.waits(SECOND).await, "");
    stage.hub.answers_questions();
    assert_eq!(stage.now().await, "3l 4l 5l 6l ");
    assert_eq!(stage.asked(), (1, 1));
    assert_eq!(stage.hub.places(), [Place::AtNumber(3)]);
}

/// Neither its time nor a later event of the hub's helps. The hub could still hold 3, so no gap item says that it has gone.
#[tokio::test(start_paused = true)]
async fn a_first_event_of_the_files_that_cannot_be_used_ends_the_read_and_asks_nothing() {
    for blocks in [
        json!([[event(5, None)]]),
        json!([[json!([5, time_of(5), null])]]),
    ] {
        let mut stage = Stage::with(3, [blocks], [0, 6]);
        assert_eq!(stage.now().await, "files");
        assert_eq!(stage.asked(), (0, 0));
    }
}

#[tokio::test(start_paused = true)]
async fn files_without_an_event_leave_the_start_to_the_hub() {
    for files in [&[][..], &[&[][..]]] {
        let mut stage = Stage::new(3, files, [4, 6]);
        assert_eq!(stage.now().await, "start-unavailable[-..4] 4l 5l 6l ");
        assert_eq!(stage.asked(), (1, 2));
    }
}

/// Every set of the numbers 1 to 5 in the files, with every start, beside every hub that has come as far as they have. What comes first is worked out here
/// from what the two hold, by the sentences of the specification alone.
#[tokio::test(start_paused = true)]
async fn the_first_event_is_the_least_that_either_source_holds() {
    let mut count = 0;
    for set in 0_u8..32 {
        let files: Vec<i64> = (1..=5)
            .filter(|number| set & (1 << (number - 1)) != 0)
            .collect();
        let last = files.last().copied().unwrap_or(0);
        for (newest, number) in (last..=6).flat_map(|newest| (0..=7).map(move |it| (newest, it))) {
            for oldest in 0..=newest + 1 {
                let mut stage = Stage::new(number, &[&files], [oldest, newest]);
                // Each read has a turn of the runtime to itself.
                tokio::task::yield_now().await;
                let words = stage.now().await;
                let in_files = files.iter().copied().find(|it| *it >= number);
                let in_hub = Some(number.max(oldest)).filter(|it| *it <= newest);
                // A hub that holds nothing names its last event as the oldest one.
                let named = oldest.min(newest);
                let (first, origin) = match (in_files, in_hub) {
                    (Some(file), Some(hub)) if hub < file => (hub, 'l'),
                    (Some(file), _) => (file, 'f'),
                    (None, Some(hub)) => (hub, 'l'),
                    (None, None) => {
                        assert_eq!(words, "", "{files:?}, {oldest} to {newest}, at {number}");
                        continue;
                    }
                };
                if in_hub.is_none() && in_files.is_some_and(|file| file != number && named <= file)
                {
                    // The hub was opened, and gives nothing. That has a test of its own.
                    assert_eq!(words, "");
                    continue;
                }
                let has_earlier = files.iter().any(|file| *file < number);
                let has_gone = first > number && (origin == 'l' || !has_earlier);
                let item = if has_gone {
                    format!("start-unavailable[-..{first}] ")
                } else {
                    String::new()
                };
                let expected = format!("{item}{first}{origin} ");
                assert!(
                    words.starts_with(&expected),
                    "{files:?}, {oldest} to {newest}, at {number}: {words}, and not {expected}"
                );
                count += 1;
            }
        }
    }
    // So that they cannot get lost.
    assert!(count > 3_000, "{count}");
}

// How far the hub has come.

#[tokio::test(start_paused = true)]
async fn an_answer_that_does_not_reach_the_files_is_none_and_the_next_one_decides() {
    // The last event in hand is 6. Without one from 7 on, it is the last one of the files.
    for (number, too_old, expected) in [
        (3, names(0, 5), "3l 4l 5l 6l "),
        (3, NEVER, "3l 4l 5l 6l "),
        (7, names(0, 5), ""),
        (7, NEVER, ""),
    ] {
        let mut stage = Stage::new(number, &[&[5, 6]], [0, 6]);
        stage.says([too_old]);
        assert_eq!(stage.waits(SECOND - Duration::from_millis(1)).await, "");
        assert_eq!(stage.asked(), (0, 1));
        assert_eq!(stage.waits(Duration::from_millis(1)).await, expected);
        assert_eq!(stage.asked(), (1, 2));
    }
}

/// The last event of the files is looked for in the last file that has any, and there in the last block with any.
#[tokio::test(start_paused = true)]
async fn the_last_event_of_the_files_is_the_one_to_reach() {
    let first = event(1, Some(time_of(1)));
    let last = event(6, Some(time_of(6)));
    for files in [
        vec![json!([[first, last]])],
        vec![json!([[first], [last]])],
        vec![json!([[first], [last], []])],
        vec![json!([[first]]), json!([[last]]), json!([[]])],
    ] {
        let mut stage = Stage::with(7, files.clone(), [0, 6]);
        stage.says([names(0, 5)]);
        assert_eq!(stage.waits(ANSWER_TIME).await, "");
        assert_eq!(stage.asked(), (1, 2), "{files:?}");
        stage.hub.gets(7, message(7));
        assert_eq!(stage.now().await, "7l ");
    }
}

#[tokio::test(start_paused = true)]
async fn a_hub_that_stays_behind_the_files_has_another_history() {
    let old = "the files and the hub do not fit together: the files hold an event with the sequence number 6, enqueued at ";
    for number in [3, 7] {
        for (answers, hub) in [
            // Also if the very last try has failed.
            (vec![names(0, 4), names(0, 5), BUSY], Some(5)),
            (vec![names(0, 5), names(0, 4)], Some(4)),
            (vec![names(0, 5), NEVER], None),
        ] {
            let mut stage = Stage::new(number, &[&[1], &[5, 6]], [0, 6]);
            let failures = std::iter::repeat_n(answers.last().unwrap().clone(), 20);
            stage.says(answers.iter().cloned().chain(failures));
            assert_eq!(stage.waits(ANSWER_TIME - SECOND / 2).await, "");
            assert_eq!(
                stage.waits(SECOND).await,
                "position-mismatch[-..-] hub-behind"
            );
            assert_eq!(stage.hub.openings(), 0);
            let Some(JoinedReadError::HubBehindTheFiles { files, hub: found }) = &stage.error
            else {
                panic!("it is that error");
            };
            assert_eq!((files.sequence_number, &*files.offset), (6, "6"));
            let found = (found.as_ref()).map(|event| event.position.sequence_number);
            assert_eq!(found, hub);
            assert!(stage.error().starts_with(old), "{}", stage.error());
            assert_eq!(
                stage
                    .error()
                    .ends_with("the hub says that the partition never had one"),
                hub.is_none()
            );
        }
    }
}

/// The hub has said too little so far, but it wasn't asked for as long as it should be.
#[tokio::test(start_paused = true)]
async fn a_failure_that_no_other_try_can_help_proves_no_other_history() {
    for number in [3, 7] {
        let mut stage = Stage::new(number, &[&[5, 6]], [0, 6]);
        stage.says([names(0, 5), REFUSED]);
        assert_eq!(stage.waits(SECOND).await, "not-started");
        assert_eq!(stage.asked(), (0, 2));
        let begin = format!(
            "the read could not start at the sequence number {number}, since the hub did not say how far the partition goes: "
        );
        assert!(stage.error().starts_with(&begin), "{}", stage.error());
    }
}

#[tokio::test(start_paused = true)]
async fn a_hub_that_says_nothing_gives_no_gap_item() {
    let mut stage = Stage::new(3, &[&[5, 6]], [0, 6]);
    stage.hub.answers_no_question();
    assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, "");
    assert_eq!(stage.waits(SECOND).await, "not-started");

    let mut stage = Stage::new(3, &[&[5, 6]], [0, 6]);
    stage.says(std::iter::repeat_n(BUSY, 20));
    assert_eq!(stage.waits(ANSWER_TIME).await, "not-started");
}

#[tokio::test(start_paused = true)]
async fn another_newest_event_under_the_number_to_reach_ends_the_read_at_once() {
    for number in [3, 7] {
        let mut stage = Stage::new(number, &[&[5, 6]], [0, 6]);
        stage.says([range_at(0, 6, 77)]);
        assert_eq!(stage.now().await, "position-mismatch[-..-] two-events");
        assert_eq!(stage.asked(), (0, 1));
        let Some(JoinedReadError::TwoEvents { files, hub }) = &stage.error else {
            panic!("it is that error");
        };
        let times = [files, hub].map(|event| event.position.enqueued_time.unix_milliseconds());
        assert_eq!(times, [time_of(6), 77]);
    }
}

#[tokio::test(start_paused = true)]
async fn an_answer_beyond_the_files_ends_the_question() {
    let mut stage = Stage::new(3, &[&[5, 6]], [0, 6]);
    stage.says([names(0, 7), range_at(0, 6, 77)]);
    assert_eq!(stage.waits(SECOND * 2).await, "3l 4l 5l 6l ");
    assert_eq!(stage.asked(), (1, 1));
}

/// Its number counts all the same, and its time is compared with nothing.
#[tokio::test(start_paused = true)]
async fn a_last_event_of_the_files_without_a_usable_time_has_to_be_reached_too() {
    let blocks = json!([[event(1, Some(time_of(1))), event(2, None)]]);
    let mut stage = Stage::with(4, [blocks.clone()], [0, 1]);
    assert_eq!(
        stage.waits(ANSWER_TIME).await,
        "position-mismatch[-..-] hub-behind"
    );
    assert!(
        stage
            .error()
            .contains("the sequence number 2, but the newest one of the hub has the number 1,")
    );

    let mut stage = Stage::with(4, [blocks], [0, 2]);
    assert_eq!(stage.waits(ANSWER_TIME).await, "");
    stage.hub.gets(4, message(4));
    assert_eq!(stage.now().await, "4l ");
}

/// The answer that reached the files is the first one of the start in the hub too, so that isn't asked again. Its newest event is not reported.
#[tokio::test(start_paused = true)]
async fn a_start_behind_the_files_goes_on_from_the_same_answer() {
    // An answer before it that was too old has another newest event.
    for (old, questions) in [(vec![], 1), (vec![names(0, 5)], 2)] {
        let mut stage = Stage::new(9, &[&[5, 6]], [0, 7]);
        stage.says(old);
        assert_eq!(stage.waits(SECOND).await, "");
        assert_eq!(stage.asked(), (1, questions));
        assert_eq!(stage.hub.places(), [Place::AtNumber(7)]);
        stage.hub.gets(9, message(9));
        assert_eq!(stage.now().await, "9l ");
        assert_eq!(stage.asked(), (1, questions));
    }
}

/// The second one reaches the files. Whether it names an event from 8 on decides, since the hub gives none before 10.
#[tokio::test(start_paused = true)]
async fn what_the_first_answers_have_named_counts_at_a_start_behind_the_files() {
    for (answers, expected) in [
        ([names(0, 1), names(0, 8)], "start-unavailable[-..10] 10l "),
        ([names(0, 1), names(0, 7)], "10l "),
    ] {
        let mut stage = Stage::new(8, &[&[1, 2]], [0, 7]);
        stage.hub.gets(10, message(10));
        stage.says(answers.into_iter().chain([names(0, 10)]));
        assert_eq!(stage.waits(SECOND).await, expected);
        assert_eq!(stage.asked(), (1, 3));
    }
}

// The files' first event, if the hub holds nothing in front of it.

#[tokio::test(start_paused = true)]
async fn the_files_alone_decide_if_the_hub_holds_nothing_before_their_event() {
    for (files, expected) in [
        (&[&[5, 6][..]][..], "start-unavailable[-..5] 5f 6f "),
        (&[&[1, 2], &[5, 6]], "5f 6f "),
    ] {
        // 6 is the hub's first one. The switch opens the hub.
        let mut stage = Stage::new(3, files, [6, 6]);
        assert_eq!(stage.now().await, format!("{expected}live-at-6 "));
        assert_eq!(stage.hub.places(), [Place::AtNumber(6)]);

        let mut stage = Stage::new(3, files, [5, 6]);
        assert_eq!(stage.now().await, format!("{expected}live-at-6 "));
        assert_eq!(stage.hub.places(), [3, 6].map(Place::AtNumber));
        assert_eq!(stage.hub.questions(), 1);
    }
}

/// The files hold events below 3. But an answer that was too old has named an event from 3 on, as its oldest one or as its newest.
#[tokio::test(start_paused = true)]
async fn an_old_answer_can_show_that_the_hub_had_an_event_before_that_of_the_files() {
    for (old, is_due) in [
        (names(0, 2), false),
        (names(0, 3), true),
        (names(0, 4), true),
        (names(0, 5), false),
        (names(4, 5), true),
        (names(5, 5), false),
    ] {
        for oldest in [5, 6] {
            let mut stage = Stage::new(3, &[&[1, 2], &[5, 6]], [oldest, 6]);
            stage.says([old.clone()]);
            let item = if is_due {
                "start-unavailable[-..5] "
            } else {
                ""
            };
            let words = stage.waits(SECOND).await;
            assert_eq!(words, format!("{item}5f 6f live-at-6 "));
        }
    }
}

/// The hub names 8 at one of the two questions of such a start, and nothing any more after that. The read begins in the files, and they lack 8. Events in front of the
/// start are not part of the read, so the 2 of the third row means nothing.
#[tokio::test(start_paused = true)]
async fn an_event_that_the_hub_has_named_at_the_start_is_remembered_in_the_files() {
    const NINE: &str = "7f known-event-missing[7..9] 9f ";
    for (answers, holds, rest, expected) in [
        (vec![names(5, 8)], [9, 6], &[7, 9][..], NINE),
        (vec![names(4, 6), names(6, 8)], [6, 6], &[7, 9], NINE),
        (
            vec![names(0, 2), names(5, 8)],
            [9, 6],
            &[7, 8, 9],
            "7f 8f 9f ",
        ),
        (vec![names(5, 8)], [9, 6], &[7, 8, 9], "7f 8f 9f "),
        // The files hold events in front of the start, so no item covers the 2.
        (
            vec![names(0, 2), names(5, 5), names(5, 8)],
            [9, 6],
            &[7, 8, 9],
            "7f 8f 9f ",
        ),
    ] {
        let has_an_item = answers.len() < 3;
        let files: &[&[i64]] = if has_an_item {
            &[&[5, 6]]
        } else {
            &[&[1, 2], &[5, 6]]
        };
        let mut stage = Stage::new(3, files, holds);
        stage.says(answers.into_iter().chain((0..100).map(|_| REFUSED)));
        stage.shelf.gets(super::at_the_end_tests::with(rest));
        stage.hub.has_given(9);
        let words = stage.waits(ANSWER_TIME * 2).await;
        let item = if has_an_item {
            "start-unavailable[-..5] "
        } else {
            ""
        };
        assert_eq!(words, format!("{item}5f 6f {expected}"));
    }
}

/// The hub had named 3 and 6, and has lost both as it is asked again. The read begins with 5, so 3 isn't to come any more, and 9 doesn't push out 6.
#[tokio::test(start_paused = true)]
async fn an_event_in_front_of_the_files_first_one_takes_no_place() {
    let mut stage = Stage::new(3, &[&[2, 5], &[7, 9]], [5, 9]);
    stage.says([names(3, 6), names(5, 9)]);
    let words = stage.now().await;
    let expected = "start-unavailable[-..5] 5f known-event-missing[5..7] 7f 9f live-at-9 ";
    assert_eq!(words, expected);
}

/// The first answer doesn't reach the last event of the files. It names 0, which is before the start, and 8. The next one names 25. If 0 had a place, 25 would push out 8.
#[tokio::test(start_paused = true)]
async fn an_event_from_before_the_number_takes_no_place() {
    let mut stage = Stage::new(5, &[&[6, 7, 10, 20]], [6, 20]);
    stage.says([names(0, 8), names(0, 25), names(0, 25)]);
    let words = stage.waits(ANSWER_TIME).await;
    let expected = "6f 7f known-event-missing[7..10] 10f 20f ";
    assert!(words.starts_with(expected), "{words}");
}

/// An old answer names another 5 than the one with which the files begin. Nothing is missing behind a start for that. Nor in front of 5: the files go from 2 to 5.
#[tokio::test(start_paused = true)]
async fn another_event_under_the_files_first_number_is_not_missing() {
    let mut stage = Stage::new(3, &[&[2, 5, 6]], [6, 6]);
    stage.says([range_at(0, 5, time_of(5) + 1), names(6, 6)]);
    assert_eq!(stage.now().await, "");
    let words = stage.waits(SECOND).await;
    assert_eq!(words, "5f 6f live-at-6 ");
}

/// The hub says that it begins with 5, and gives nothing.
#[tokio::test(start_paused = true)]
async fn the_files_begin_if_the_hub_does_not_give_the_same_event_in_time() {
    let mut stage = Stage::new(3, &[&[5, 6]], [7, 6]);
    stage.says([names(5, 6)]);
    assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, "");
    let words = stage.waits(SECOND).await;
    assert_eq!(words, "start-unavailable[-..5] 5f 6f ");
    assert_eq!(stage.hub.questions(), 1);
}

/// The hub said that it begins with 5, and gives 6. No question follows, but the stream may not go past 6 without it.
#[tokio::test(start_paused = true)]
async fn a_later_event_of_the_hub_is_remembered() {
    for (files, expected) in [
        (&[&[5, 6][..], &[7]][..], "start-unavailable[-..5] 5f 6f "),
        (
            &[&[5], &[7]],
            "start-unavailable[-..5] 5f known-event-missing[5..7] 7f ",
        ),
    ] {
        let mut stage = Stage::new(3, files, [6, 7]);
        stage.says([names(5, 7)]);
        let words = stage.now().await;
        assert!(words.starts_with(expected), "{words}");
        assert_eq!(stage.hub.questions(), 1);
    }
}

/// Its oldest number had lagged. So this is a start in the hub, with its question.
#[tokio::test(start_paused = true)]
async fn an_earlier_event_than_the_hub_had_named_comes_first() {
    let mut stage = Stage::new(3, &[&[5, 6]], [4, 6]);
    stage.says([names(5, 6)]);
    assert_eq!(stage.now().await, "start-unavailable[-..4] 4l 5l 6l ");
    assert_eq!(stage.asked(), (1, 2));
}

#[tokio::test(start_paused = true)]
async fn two_events_under_the_number_of_the_files_first_one_end_the_read() {
    for (files, says, expected) in [
        // The hub had named 5 as its oldest event, so the files say whether the item is due.
        (
            &[&[5, 6][..]][..],
            5,
            "start-unavailable[-..-] position-mismatch[-..-] two-events",
        ),
        (&[&[1, 2], &[5, 6]], 5, "position-mismatch[-..-] two-events"),
        // It had named an earlier one, and has removed it since.
        (
            &[&[1, 2], &[5, 6]],
            0,
            "start-unavailable[-..-] position-mismatch[-..-] two-events",
        ),
    ] {
        let mut stage = Stage::new(3, files, [5, 6]);
        stage.hub.holds_another(5, message_with(5, 77, "secret"));
        stage.says([names(says, 6)]);
        assert_eq!(stage.now().await, expected);
        assert_eq!(stage.hub.questions(), if says == 5 { 1 } else { 2 });
    }
}

// The hub can hold events in front of the files' first one.

/// It begins with 4, or gives 4 and can't say what it is. The files' event is remembered.
#[tokio::test(start_paused = true)]
async fn an_earlier_event_of_the_hub_is_the_first_one() {
    for (four, expected) in [
        (message(4), "4l 5l 6l "),
        (unreadable(4), "event-unreadable[-..-] 5l 6l "),
        (without_an_offset(4), "hubs-event"),
        (without_a_time(4), "hubs-event"),
    ] {
        for (second, item) in [(4, "start-unavailable[-..4] "), (2, "")] {
            let mut stage = Stage::new(3, &[&[5, 6]], [4, 6]);
            stage.hub.holds_another(4, four.clone());
            stage.says([names(2, 6), names(second, 6)]);
            let item = if four == without_a_time(4) {
                item.replace("..4", "..-")
            } else {
                item.to_owned()
            };
            assert_eq!(stage.now().await, format!("{item}{expected}"));
            assert_eq!(stage.asked(), (1, 2));
        }
    }

    let mut stage = Stage::new(3, &[&[5, 6]], [3, 3]);
    stage.says([names(0, 6)]);
    assert_eq!(stage.now().await, "3l ");
    stage.hub.gets(6, message(6));
    assert_eq!(stage.now().await, "known-event-missing[3..6] 6l ");
    // The item covers the jump, so the hub isn't asked about it.
    assert_eq!(stage.hub.questions(), 1);
}

/// Its time is later than that of the files' event by more than ten seconds, or by just so much.
#[tokio::test(start_paused = true)]
async fn an_earlier_number_that_is_clearly_later_shows_another_history() {
    for (number, all) in [(3, "3l 4l 5l 6l "), (4, "4l 5l 6l ")] {
        for (later, expected, still_open) in [
            (10_001, "position-mismatch[-..-] two-histories", 0),
            (10_000, all, 1),
        ] {
            let mut stage = Stage::new(3, &[&[5, 6]], [number, 6]);
            let other = message_with(number, time_of(5) + later, "secret");
            stage.hub.holds_another(number, other);
            stage.says([names(0, 6), names(0, 6)]);
            assert_eq!(stage.now().await, expected);
            assert_eq!(stage.hub.still_open(), still_open);
            // Nobody asks what has gone before an event of another history.
            let is_asked_again = still_open == 1 && number == 4;
            assert_eq!(stage.hub.questions(), 1 + usize::from(is_asked_again));
        }
    }
}

/// The strategy panics as it hears of the hub's first event. Both first events are known by then, so they are compared all the same. What only another answer of the hub's
/// could tell doesn't come.
#[tokio::test(start_paused = true)]
async fn a_panic_at_the_hubs_first_event_does_not_hide_another_history() {
    let another = |number, time| message_with(number, time, "secret");
    let mismatch = "position-mismatch[-..-] panic";
    for (oldest, number, event, expected) in [
        // The hub's event is the lower one.
        (0, 4, message(4), "panic"),
        (0, 4, another(4, time_of(5) + 10_001), mismatch),
        (0, 4, another(4, time_of(5) + 10_000), "panic"),
        (
            0,
            4,
            without_its_offset(another(4, time_of(5) + 10_001)),
            "panic",
        ),
        // It has the number of the files' first one, and the hub held something before that as it was asked.
        (0, 5, message(5), "panic"),
        (0, 5, another(5, time_of(5) + 1), mismatch),
        (
            0,
            5,
            without_its_offset(another(5, time_of(5) + 1)),
            mismatch,
        ),
        (0, 5, without_a_time(5), "panic"),
        // It had named 4, which has gone by then.
        (4, 5, message(5), "start-unavailable[-..5] panic"),
        // It held nothing before that, so what is missing is known too.
        (5, 5, message(5), "start-unavailable[-..5] panic"),
        (
            5,
            5,
            without_its_offset(message(5)),
            "start-unavailable[-..5] panic",
        ),
        (5, 5, without_a_time(5), "start-unavailable[-..5] panic"),
        (
            5,
            5,
            another(5, time_of(5) + 1),
            "start-unavailable[-..-] position-mismatch[-..-] panic",
        ),
    ] {
        let mut stage = Stage::new(3, &[&[5, 6]], [number, 6]);
        stage.hub.holds_another(number, event);
        stage.says([names(oldest, 6)]);
        stage.strategy.panics_in(Call::Ended);
        assert_eq!(stage.now().await, expected, "{oldest}, {number}");
        assert_eq!((stage.hub.questions(), stage.hub.still_open()), (1, 0));
    }
}

/// The hub's event has the very number of the start.
#[tokio::test(start_paused = true)]
async fn a_panic_at_the_number_of_the_start_does_not_hide_another_history() {
    for (time, expected) in [
        (time_of(5) + 10_000, "panic"),
        (time_of(5) + 10_001, "position-mismatch[-..-] panic"),
    ] {
        let mut stage = Stage::new(4, &[&[5, 6]], [4, 6]);
        stage.hub.holds_another(4, message_with(4, time, "secret"));
        stage.says([names(0, 6)]);
        stage.strategy.panics_in(Call::Ended);
        assert_eq!(stage.now().await, expected);
    }
}

/// The files begin with 7, and an earlier answer of the hub had named 6. The hub's first event is 8, so 6 has gone, and no other question is needed for that (decision 0200, point 5).
/// A new read may not learn of it. Without that answer, the hub would have to be asked once more, so the panic comes alone.
#[tokio::test(start_paused = true)]
async fn a_loss_that_an_earlier_answer_shows_comes_before_a_panic() {
    let begins = |first, event, answers: Vec<Answer>| {
        let stage = Stage::new(5, &[&[7, 8, 9]], [first, 9]);
        stage.hub.holds_another(first, event);
        stage.hub.is_told_to_say(answers);
        stage
    };
    let lost = "start-unavailable[-..7] panic";
    for (event, expected) in [
        (message(8), lost),
        (without_its_offset(message(8)), lost),
        (without_a_time(8), lost),
    ] {
        for (is_shown, expected) in [(true, expected), (false, "panic")] {
            let answers = is_shown.then(|| names(4, 6)).into_iter();
            let answers = answers.chain([names(4, 9)]).collect();
            let mut stage = begins(8, event.clone(), answers);
            stage.strategy.panics_in(Call::Ended);
            assert_eq!(stage.waits(SECOND * 9).await, expected, "{is_shown}");
        }
    }

    // The last question fails. The hub's first event can be another 7 than that of the files. Behind the item for that comes the error of that name, but for a panic.
    let another = || message_with(7, time_of(7) + 1, "secret");
    for (first, event, is_shown, expected) in [
        (8, message(8), true, lost),
        (8, message(8), false, "panic"),
        (7, another(), false, "position-mismatch[-..-] panic"),
        (
            7,
            another(),
            true,
            "start-unavailable[-..-] position-mismatch[-..-] panic",
        ),
    ] {
        let refused = expected.replace(
            "panic",
            if first == 7 {
                "two-events"
            } else {
                "not-started"
            },
        );
        for (failure, expected) in [
            (Err(a_panic().0), expected),
            (Err(NoRange::RightRefused), &*refused),
            // It is too old, each time.
            (names(4, 6), &refused),
        ] {
            let is_too_old = failure.is_ok();
            if is_too_old && !is_shown {
                continue;
            }
            let answers = is_shown.then(|| names(4, 6)).into_iter();
            let answers = answers.chain([names(4, 9)]);
            let answers = answers.chain(std::iter::repeat_n(failure, 30)).collect();
            let mut stage = begins(first, event.clone(), answers);
            assert_eq!(
                stage.waits(ANSWER_TIME * 2).await,
                expected,
                "{first}, {is_shown}, {is_too_old}"
            );
        }
    }
}

/// The same at a start at the earliest event.
#[tokio::test(start_paused = true)]
async fn a_panic_at_the_hubs_first_event_of_all_does_not_hide_another_history() {
    let mismatch = "position-mismatch[-..-] panic";
    for (number, time, expected) in [
        (4, time_of(4), "panic"),
        (4, time_of(5) + 10_001, mismatch),
        (5, time_of(5), "panic"),
        (5, time_of(5) + 1, mismatch),
        (6, time_of(6), "panic"),
    ] {
        let files = [json!({ "blocks": [[event(5, Some(time_of(5)))]], "fault": null })];
        let mut stage = Stage::reads(files, [number, 6], |later, hub, access| {
            JoinedRead::new(later, hub, 10, TIMES, access)
        });
        stage
            .hub
            .holds_another(number, message_with(number, time, "secret"));
        stage.strategy.panics_in(Call::Ended);
        assert_eq!(stage.now().await, expected, "{number}");
    }
}

/// The error would have to name its offset. So nothing is compared, and the event's own fault ends the read.
#[tokio::test(start_paused = true)]
async fn an_earlier_number_without_a_usable_offset_shows_no_other_history() {
    let mut stage = Stage::new(3, &[&[5, 6]], [4, 6]);
    let other = message_with(4, time_of(5) + 10_001, "secret");
    stage.hub.holds_another(4, without_its_offset(other));
    stage.says([names(0, 6), names(0, 6)]);
    assert_eq!(stage.now().await, "hubs-event");
    // The usual question for a first event behind the number.
    assert_eq!(stage.hub.questions(), 2);
}

/// The hub can still hold something before the files' event.
#[tokio::test(start_paused = true)]
async fn a_hub_that_gives_nothing_in_time_ends_the_read() {
    let mut stage = Stage::new(3, &[&[5, 6]], [7, 6]);
    stage.says([names(0, 6)]);
    assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, "");
    assert_eq!(stage.waits(SECOND).await, "no-answer");
    assert_eq!(stage.asked(), (1, 1));
}

/// It repairs nothing, and the hub has no more time because of it. That holds also if it can't be used.
#[tokio::test(start_paused = true)]
async fn an_event_from_before_the_number_is_passed_over() {
    for two in [
        message(2),
        unreadable(2),
        without_an_offset(2),
        without_a_time(2),
    ] {
        let mut stage = Stage::new(3, &[&[5, 6]], [7, 6]);
        stage.says([names(0, 6)]);
        assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, "");
        stage.hub.finds_again(2, two.clone());
        assert_eq!(stage.waits(SECOND / 2).await, "");
        stage.hub.finds_again(3, message(3));
        assert_eq!(stage.now().await, "3l ");

        let mut stage = Stage::new(3, &[&[5, 6]], [7, 6]);
        stage.says([names(0, 6)]);
        assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, "");
        stage.hub.finds_again(2, two);
        assert_eq!(stage.waits(SECOND).await, "no-answer");
    }
}

/// The hub held 0 to 4 when it was asked, and its first event is 5 or 6. So the files' event is the first one, and the hub says what has gone.
#[tokio::test(start_paused = true)]
async fn the_hub_is_asked_again_if_it_gives_nothing_before_the_files_event() {
    for files in [&[&[5, 6][..]][..], &[&[1, 2], &[5, 6]]] {
        for (first, second, item) in [
            (5, names(3, 6), "start-unavailable[-..5] "),
            (6, names(3, 6), "start-unavailable[-..5] "),
            (5, names(2, 6), ""),
            (6, names(2, 6), ""),
        ] {
            let mut stage = Stage::new(3, files, [first, 6]);
            stage.says([names(0, 6), second]);
            assert_eq!(stage.now().await, format!("{item}5f 6f live-at-6 "));
            assert_eq!(stage.asked(), (2, 2));
        }
    }
}

/// Its first event, 7, is much later than the files' one. That shows no other history, so the loss is still said.
#[tokio::test(start_paused = true)]
async fn the_hub_is_asked_again_also_if_its_first_event_is_much_later() {
    for (oldest, item) in [(3, "start-unavailable[-..5] "), (2, "")] {
        let mut stage = Stage::new(3, &[&[5, 6]], [7, 8]);
        let much_later = message_with(7, time_of(5) + 10_001, "7");
        stage.hub.holds_another(7, much_later);
        stage.says([names(0, 8), names(oldest, 8)]);
        let words = stage.now().await;
        assert!(words.starts_with(&format!("{item}5f 6f ")), "{words}");
        assert_eq!(stage.hub.questions(), 2);
    }
}

/// The receiver closes before that. The answer has to reach the hub's event, and what the first answer had named.
#[tokio::test(start_paused = true)]
async fn an_answer_that_is_too_old_does_not_say_what_has_gone() {
    // The hub gives 7 first, so 6 doesn't reach that. Or it had named 8 before, so 7 doesn't.
    for (first, named, old) in [(7, 6, 6), (5, 8, 7)] {
        let mut stage = Stage::new(3, &[&[1, 2], &[5, 6]], [first, 8]);
        stage.says([names(0, named), names(2, old), names(2, 8)]);
        assert_eq!(stage.waits(SECOND / 2).await, "");
        assert_eq!((stage.asked(), stage.hub.still_open()), ((1, 2), 0));
        let words = stage.waits(SECOND / 2).await;
        assert!(words.starts_with("5f 6f "), "{words}");
        // The first two answers and the next.
        assert_eq!(stage.hub.has_left_to_say(), 0);
    }
}

/// The time for it runs anew. The answers that come too late for the first question have no say in it.
#[tokio::test(start_paused = true)]
async fn the_second_question_has_a_time_of_its_own() {
    for (answers, lost, why) in [
        (vec![], "", "no answer came in time"),
        // That one shows that the hub had 4, which has gone.
        (
            vec![names(0, 4)],
            "start-unavailable[-..5] ",
            "its last answer was too old",
        ),
    ] {
        let mut stage = Stage::new(3, &[&[5, 6]], [7, 6]);
        stage.says([names(0, 6)]);
        assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, "");
        let is_silent = answers.is_empty();
        stage.says(std::iter::repeat_n(answers, 20).flatten());
        if is_silent {
            stage.hub.answers_no_question();
        }
        stage.hub.finds_again(5, message(5));
        assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, "");
        assert_eq!(stage.waits(SECOND).await, format!("{lost}not-started"));
        let expected = format!(
            "the read could not start at the sequence number 3, since the hub did not say whether events are missing before the first one, which has \
             the number 5: {why}"
        );
        assert_eq!(stage.error(), expected);
    }

    let mut stage = Stage::new(3, &[&[5, 6]], [5, 6]);
    stage.says([names(0, 6), REFUSED]);
    assert_eq!(stage.now().await, "not-started");
}

/// The files' event is the first one, by its number. That of the hub is remembered, if it is a later one and its time can be used.
#[tokio::test(start_paused = true)]
async fn an_event_of_the_hub_that_cannot_be_used_does_not_hold_up_that_of_the_files() {
    for (second, item) in [(3, "start-unavailable[-..5] "), (2, "")] {
        for (five, end) in [
            (without_an_offset(5), "5f 6f live-at-6 "),
            (without_a_time(5), "5f 6f live-at-6 "),
        ] {
            let mut stage = Stage::new(3, &[&[5, 6]], [5, 6]);
            stage.hub.holds_another(5, five);
            stage.says([names(0, 6), names(second, 6)]);
            assert_eq!(stage.now().await, format!("{item}{end}"));
        }
        for (six, next) in [(without_an_offset(6), "6"), (without_a_time(6), "-")] {
            let missed = "5f known-event-missing[5..7] 7f live-at-7 ";
            for (files, end) in [
                // The files hold it whole. Or they go past it, in a block or from file to file.
                (&[&[5, 6, 7][..]][..], "5f 6f 7f live-at-7 ".to_owned()),
                (&[&[5, 7]], missed.to_owned()),
                (&[&[5], &[7]], missed.to_owned()),
                // The hub no longer holds the files' last event, and says so in any case.
                (
                    &[&[5]],
                    format!("5f stalled-at-5 live-position-missing[5..{next}] hubs-event"),
                ),
            ] {
                let mut stage = Stage::new(3, files, [6, 7]);
                stage.hub.holds_another(6, six.clone());
                stage.says([names(0, 7), names(second, 7)]);
                let words = stage.waits(TIMES.waits.silence).await;
                assert_eq!(words, format!("{item}{end}"), "{files:?}");
            }
        }
    }
}

/// The files end before the hub's event without a usable time, and the hub, which holds their last one again, goes past it.
#[tokio::test(start_paused = true)]
async fn the_hub_does_not_go_past_its_event_without_a_usable_time_either() {
    for (six, end) in [
        (Some(message(6)), "6l 7l "),
        (None, "known-event-missing[5..7] 7l "),
    ] {
        let mut stage = Stage::new(3, &[&[5]], [6, 7]);
        stage.hub.holds_another(6, without_a_time(6));
        stage.says([names(0, 7), BUSY]);
        assert_eq!(stage.now().await, "");
        // The hub has given 6, and is to be asked again. The next receiver finds this.
        stage.hub.removes_up_to(6);
        stage.hub.finds_again(5, message(5));
        if let Some(six) = six {
            stage.hub.finds_again(6, six);
        }
        stage.says([names(2, 7), names(5, 7)]);
        assert_eq!(stage.waits(SECOND).await, format!("5f live-at-5 {end}"));
    }
}

/// It has another time than that of the files under the same number. The error can't name its offset.
#[tokio::test(start_paused = true)]
async fn another_event_without_a_usable_offset_ends_the_read() {
    for (second, expected) in [
        (
            3,
            "start-unavailable[-..-] position-mismatch[-..-] two-events-one-offset",
        ),
        (2, "position-mismatch[-..-] two-events-one-offset"),
    ] {
        let mut stage = Stage::new(3, &[&[5, 6]], [5, 6]);
        stage.hub.holds_another(5, another_without_an_offset(5));
        stage.says([names(0, 6), names(second, 6)]);
        assert_eq!(stage.now().await, expected);
    }
}

// Calls that are given up, breaks and failures.

/// The program gives up each call after a tenth of a second. The question, its time and the event in hand stay with the read.
#[tokio::test(start_paused = true)]
async fn a_dropped_call_loses_neither_the_question_nor_the_event() {
    let mut stage = Stage::new(3, &[&[5, 6]], [5, 6]);
    stage.says([names(0, 6)]);
    let step = Duration::from_millis(100);
    stage.hub.answers_no_question();
    for _ in 0..20 {
        assert_eq!(stage.waits(step).await, "");
    }
    assert_eq!(stage.asked(), (0, 1));
    stage.hub.answers_questions();
    stage.hub.answers_no_question();
    for _ in 0..90 {
        assert_eq!(stage.waits(step).await, "");
    }
    assert_eq!(stage.asked(), (1, 2));
    stage.hub.answers_questions();
    let words = stage.now().await;
    assert_eq!(words, "start-unavailable[-..5] 5f 6f live-at-6 ");
}

/// The hub has given an event from the files' first one on, whole or not. Until it has said what has gone, nothing of the files comes out, whatever fails.
#[tokio::test(start_paused = true)]
async fn the_files_do_not_begin_without_the_second_answer() {
    for number in [5, 6] {
        for event in [message, without_an_offset, without_a_time] {
            let stage = || {
                let stage = Stage::new(3, &[&[1, 2], &[5, 6]], [number, 6]);
                stage.hub.holds_another(number, event(number));
                stage.says([names(0, 6)]);
                stage
            };
            let mut refused = stage();
            refused.says([REFUSED]);
            assert_eq!(refused.now().await, "not-started");

            let mut too_old = stage();
            too_old.says(std::iter::repeat_n(names(0, 4), 20));
            // That answer shows that the hub had 4, which has gone.
            let words = too_old.waits(ANSWER_TIME).await;
            assert_eq!(words, "start-unavailable[-..5] not-started");

            let mut panics = stage();
            panics.says([Err(a_panic().0)]);
            assert_eq!(panics.now().await, "panic");

            // The strategy hears that the connection works before the question goes out.
            let mut hears = stage();
            hears.strategy.panics_in(Call::Ended);
            assert_eq!(hears.now().await, "panic");
            assert_eq!(hears.asked(), (1, 1));
        }
    }
}

#[tokio::test(start_paused = true)]
async fn the_hub_is_opened_at_the_same_number_after_a_break() {
    let mut stage = Stage::new(3, &[&[5, 6]], [7, 6]);
    stage.says([names(0, 6)]);
    assert_eq!(stage.now().await, "");
    stage.hub.ends(EndingKind::ConnectionFailed, None);
    assert_eq!(stage.now().await, "");
    stage.hub.finds_again(3, message(3));
    assert_eq!(stage.now().await, "3l ");
    assert_eq!(stage.hub.places(), [3, 3].map(Place::AtNumber));
}

/// The files' event isn't given in its place, also if the hub was to be compared with it alone.
#[tokio::test(start_paused = true)]
async fn a_hub_that_refuses_the_opening_ends_the_read() {
    for oldest in [0, 5] {
        let mut stage = Stage::new(3, &[&[5, 6]], [oldest, 6]);
        let refusal = (EndingKind::RightRefused, Step::OpeningTheReceiver, None);
        stage.hub.fails_openings([refusal]);
        assert_eq!(stage.now().await, "hub");
        // A refused place goes before a panic of the strategy too.
        let mut stage = Stage::new(3, &[&[5, 6]], [oldest, 6]);
        let refusal = (EndingKind::PlaceRefused, Step::OpeningTheReceiver, None);
        stage.hub.fails_openings([refusal]);
        stage.strategy.panics_in(Call::Ended);
        assert_eq!(stage.now().await, "hub");
    }
}

#[tokio::test(start_paused = true)]
async fn a_panic_of_the_strategy_at_either_question_ends_the_read() {
    for is_second in [false, true] {
        let mut stage = Stage::new(3, &[&[5, 6]], [5, 6]);
        let (panicked, panic) = a_panic();
        stage.says(is_second.then(|| names(0, 6)));
        stage.says([Err(panicked)]);
        assert_eq!(stage.now().await, "panic");
        let Some(JoinedReadError::Hub(LiveReadError::StrategyPanicked(found))) = &stage.error
        else {
            panic!("it is that error");
        };
        assert!(*found == panic);
    }

    let mut stage = Stage::new(3, &[&[5, 6]], [0, 6]);
    stage.says([Err(NoRange::OutOfMemory)]);
    assert_eq!(stage.now().await, "not-started");
}

/// The hub had named 8 at the start, and then goes from 6 to 9. Its oldest event is 6 by then, so only the old answer shows that 8 has gone.
#[tokio::test(start_paused = true)]
async fn what_the_hub_has_said_at_the_start_still_counts_behind_the_switch() {
    // The read has been in the files since the hub named 8.
    for (named, item) in [(8, "known-event-missing[6..9] "), (6, "")] {
        for oldest in [0, 5, 6] {
            let mut stage = Stage::new(3, &[&[1, 2], &[5, 6]], [5, 6]);
            if oldest == 0 {
                // Only the second answer names it.
                stage.says([names(0, 6)]);
            }
            stage.says([names(oldest, named)]);
            assert_eq!(stage.now().await, "5f 6f live-at-6 ");
            stage.says([range(6, 9)]);
            stage.hub.gets(9, message(9));
            assert_eq!(stage.now().await, format!("{item}9l "), "{oldest}");
        }
    }
}

/// The same without an event of the files from 3 on.
#[tokio::test(start_paused = true)]
async fn what_the_hub_has_said_of_a_start_behind_the_files_still_counts_in_the_hub() {
    for (named, item) in [(9, "live-position-missing[3..10] "), (3, "")] {
        let mut stage = Stage::new(3, &[&[1, 2]], [0, 3]);
        stage.says([names(0, named)]);
        assert_eq!(stage.now().await, "3l ");
        stage.says([range(3, 10)]);
        stage.hub.gets(10, message(10));
        assert_eq!(stage.now().await, format!("{item}10l "));
    }
}

#[test]
fn the_count_of_the_files_is_that_of_the_list() {
    let stage = Stage::new(3, &[&[1, 2], &[5, 6]], [0, 6]);
    assert_eq!(stage.read.file_count(), Some(2));
}

// A question after a silence that fails beside an event with which the stream would go past a known one.

/// The hub has given 3, and the read knows of the files' event 5. The question of a silence is out.
async fn before_the_files_event_with_a_question_out() -> Stage {
    let mut stage = Stage::new(3, &[&[5, 6]], [3, 3]);
    stage.says([names(0, 6)]);
    assert_eq!(stage.now().await, "3l ");
    stage.hub.answers_no_question();
    assert_eq!(stage.waits(SILENCE + SECOND).await, "");
    assert_eq!(stage.hub.questions_under_way(), 1);
    stage
}

/// The files hold 5. The read knows of an event of the hub that has no usable time and has gone since. The hub names `newest` as its newest one, and the next
/// receiver finds 5 there.
async fn knows_an_event_without_a_time(number: i64, newest: i64) -> Stage {
    let mut stage = Stage::new(3, &[&[5]], [number, number]);
    stage.hub.holds_another(number, without_a_time(number));
    stage.says([names(0, newest), BUSY]);
    assert_eq!(stage.now().await, "");
    stage.hub.removes_up_to(number);
    stage.hub.finds_again(5, message(5));
    stage.says([names(2, newest)]);
    stage
}

/// It knows of event 6, and has given 5. The question of a silence is out.
async fn before_an_event_without_a_time_with_a_question_out(newest: i64) -> Stage {
    let mut stage = knows_an_event_without_a_time(6, newest).await;
    assert_eq!(stage.waits(SECOND).await, "5f live-at-5 ");
    stage.hub.answers_no_question();
    assert_eq!(stage.waits(SILENCE + SECOND).await, "");
    assert_eq!(stage.hub.questions_under_way(), 1);
    stage
}

/// Of the last event that came out, by the error of a question without an answer.
fn last_named(error: Option<&JoinedReadError>) -> Option<i64> {
    match error {
        Some(JoinedReadError::Hub(LiveReadError::NotAsked {
            last_sequence_number,
            ..
        })) => *last_sequence_number,
        other => panic!("{other:?}"),
    }
}

/// The item for the known event needs nothing of the question, and neither does the event behind it. So both come out before the failure (decision 0183).
#[tokio::test(start_paused = true)]
async fn an_item_for_a_known_event_comes_before_the_failure_of_a_question() {
    for (why, kind) in [(a_panic().0, "panic"), (NoRange::OutOfMemory, "hub")] {
        for (good, before) in [("", 3), ("4l ", 4)] {
            for (six, is_readable) in [(message(6), true), (unreadable(6), false)] {
                let mut stage = before_the_files_event_with_a_question_out().await;
                stage.says([Err(why.clone())]);
                stage.hub.answers_questions();
                if before == 4 {
                    stage.hub.gets(4, message(4));
                }
                stage.hub.gets(6, six);
                let (word, last) = if is_readable {
                    ("6l".to_owned(), 6)
                } else {
                    (format!("event-unreadable[{before}..-]"), before)
                };
                let words = format!("{good}known-event-missing[{before}..6] {word} {kind}");
                assert_eq!(stage.now().await, words);
                if kind == "hub" {
                    assert_eq!(last_named(stage.error.as_ref()), Some(last));
                }
                assert_eq!(stage.hub.still_open(), 0);
            }
        }
    }
}

/// The same for an event of the hub without a usable time. The hub had named it as its newest one, or a later one.
#[tokio::test(start_paused = true)]
async fn an_item_for_the_hubs_event_comes_before_the_failure_of_a_question() {
    for (why, kind) in [(a_panic().0, "panic"), (NoRange::OutOfMemory, "hub")] {
        for newest in [6, 8] {
            for (seven, word, last) in [
                (message(7), "7l", 7),
                (unreadable(7), "event-unreadable[5..-]", 5),
            ] {
                let mut stage = before_an_event_without_a_time_with_a_question_out(newest).await;
                stage.says([Err(why.clone()), names(5, 8)]);
                stage.hub.answers_questions();
                stage.hub.gets(7, seven);
                let words = format!("known-event-missing[5..7] {word} {kind}");
                assert_eq!(stage.now().await, words);
                if kind == "hub" {
                    assert_eq!(last_named(stage.error.as_ref()), Some(last));
                }
                assert_eq!(stage.hub.still_open(), 0);
            }
        }
    }
}

/// ITEM-18, "What a gap item covers": the events between its bounds. The one that the read knows of can lie there or further on.
#[tokio::test(start_paused = true)]
async fn an_item_up_to_the_next_event_covers_the_hubs_event_only_if_it_spans_it() {
    for (known, reason, expected) in [
        (6, "known-event-missing", "8l 9l "),
        (8, "live-position-missing", "known-event-missing[7..9] 9l "),
    ] {
        let mut stage = knows_an_event_without_a_time(known, 10).await;
        stage.hub.finds_again(7, message(7));
        stage.says([names(7, 10)]);
        let words = format!("5f live-at-5 {reason}[5..7] 7l ");
        assert_eq!(stage.waits(SECOND).await, words);
        stage.says([names(7, 10)]);
        if known == 6 {
            stage.hub.gets(8, message(8));
        }
        stage.hub.gets(9, message(9));
        assert_eq!(stage.now().await, expected);
    }
}

/// Then nobody knows whether it fails, and the item doesn't wait for that. A failure that another try can help is none here.
#[tokio::test(start_paused = true)]
async fn an_item_for_a_known_event_waits_for_no_question() {
    for has_failed_for_now in [false, true] {
        let mut of_the_files = before_the_files_event_with_a_question_out().await;
        let mut of_the_hub = before_an_event_without_a_time_with_a_question_out(8).await;
        for (stage, number, expected) in [
            (&mut of_the_files, 6, "known-event-missing[3..6] 6l "),
            (&mut of_the_hub, 7, "known-event-missing[5..7] 7l "),
        ] {
            if has_failed_for_now {
                stage.says([BUSY]);
                stage.hub.answers_questions();
            }
            stage.hub.gets(number, message(number));
            assert_eq!(stage.now().await, expected);
            assert!(stage.error.is_none());
        }
    }
}
