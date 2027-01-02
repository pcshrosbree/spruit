//! A read whose hub brings nothing (decision 0166): when it asks, what the answers mean, and what a new receiver shows.

use std::fmt::Write as _;
use std::pin::pin;
use std::sync::Arc;
use std::task::{Context, Waker};
use std::time::Duration;

use tokio::task::{consume_budget, yield_now};
use tokio::time::{self, Instant, timeout_at};

use super::hub_question_tests::a_panic;
use super::live_read_tests::{call, gets};
use super::messages::{message, message_with, time_of, unreadable, without_an_offset};
use super::stand_in::questions::range_at;
use super::stand_in::{HandsOver, StandIn};
use super::strategies::{Call, Noting, asking, silence};
use crate::Timestamp;
use crate::event::position::EventPosition;
use crate::live::hub::{EndingKind, Step};
use crate::live::hub_question::NoRange;
use crate::live::hub_tries::HubAccess;
use crate::live::live_read::{LiveRead, LiveReadError};
use crate::live::reader::event_of;
use crate::live::silence::{EmptyLook, Newest, Silence, SilenceTime};
use crate::live::steps::LiveStart;
use crate::partition::resume::Side;
use crate::partition::{GapReason, Item};
use crate::question::PartitionRange;

const ANSWER_TIME: Duration = Duration::from_secs(10);
const SILENCE: Duration = Duration::from_secs(60);
const SECOND: Duration = Duration::from_secs(1);
const BEHIND: Side = Side::After { merge_time: None };

/// A read, its hub, and what its strategy hears.
struct Stage {
    hub: StandIn,
    read: LiveRead<StandIn>,
    strategy: Arc<Noting>,
}

impl Stage {
    fn new(start: LiveStart, limit: Option<Duration>) -> Self {
        let hub = StandIn::new(HandsOver::All, 10);
        let strategy = Noting::waiting([]);
        let access = HubAccess {
            silence: silence(SILENCE),
            ..asking(Arc::clone(&strategy), limit)
        };
        let read = LiveRead::new(hub.clone(), start, 10, ANSWER_TIME, access);
        Self {
            hub,
            read,
            strategy,
        }
    }

    /// The program has had the event 0, and the hub still holds it.
    async fn behind_the_first(limit: Option<Duration>) -> Self {
        let mut stage = Self::new(LiveStart::Earliest, limit);
        gets(&stage.hub, [0]);
        assert_eq!(stage.waits(Duration::ZERO).await, "0 ");
        stage.strategy.heard();
        stage
    }

    /// It goes on at or behind the event 3, and the hub has had that one.
    fn resumes(side: Side, limit: Option<Duration>) -> Self {
        let event = event_of(&message(3)).unwrap();
        let stage = Self::new(LiveStart::Event { event, side }, limit);
        gets(&stage.hub, [3]);
        stage
    }

    /// What comes while the program waits for so long: the number of each event, each gap item with its two events, and the error.
    async fn waits(&mut self, time: Duration) -> String {
        let end = Instant::now() + time;
        let mut words = String::new();
        loop {
            let next = match timeout_at(end, self.read.next()).await {
                Ok(next) => Some(next),
                Err(_) => call(&mut self.read),
            };
            let Some(next) = next else {
                return words;
            };
            match next {
                None => return words,
                Some(next) => written(&next, &mut words),
            }
        }
    }

    /// The hub has events up to this number, and removes them all before a receiver gives them.
    fn all_go_up_to(&self, number: i64) {
        self.hub.falls_silent();
        gets(&self.hub, [number]);
        self.hub.removes_up_to(number);
        self.hub.goes_on();
    }

    /// The hub gets events up to this number, and removes all but the last before a receiver gives them.
    fn jumps_to(&self, number: i64) {
        self.hub.falls_silent();
        gets(&self.hub, [number]);
        self.hub.removes_up_to(number - 1);
        self.hub.goes_on();
    }

    fn breaks(&self) {
        self.hub.ends(EndingKind::ConnectionFailed, None);
    }

    /// The openings and the questions so far.
    fn calls(&self) -> (u64, usize) {
        (self.hub.openings(), self.hub.questions())
    }

    /// The program has had 0, all up to 5 has gone, and the item for that has come.
    async fn with_an_open_item() -> Self {
        let mut stage = Self::behind_the_first(None).await;
        stage.all_go_up_to(5);
        assert_eq!(stage.waits(SILENCE + ANSWER_TIME).await, GONE);
        assert_eq!(stage.calls(), (2, 1));
        stage
    }
}

/// The item behind the event 0.
const GONE: &str = "live-position-missing[0..-] ";

pub(super) fn written(next: &Result<Item, LiveReadError>, words: &mut String) {
    let number = |event: Option<EventPosition>| {
        event.map_or_else(|| "-".to_owned(), |event| event.sequence_number.to_string())
    };
    match next {
        Ok(Item::Events(events)) => {
            for event in events.events() {
                write!(words, "{} ", event.sequence_number()).unwrap();
            }
        }
        Ok(Item::Gap(gap)) => {
            let (last, next) = (number(gap.last_known), number(gap.next_found));
            write!(words, "{}[{last}..{next}] ", gap.reason.word()).unwrap();
        }
        Err(error) => {
            let debug = format!("{error:?}");
            write!(words, "{} ", debug.split([' ', '(']).next().unwrap()).unwrap();
        }
    }
}

/// tokio lets a task go on only for so many steps before others have their turn. This uses up so many of them, or all that there are, and says how many.
fn uses_up_the_turn(most: usize) -> usize {
    let mut context = Context::from_waker(Waker::noop());
    let mut steps = 0;
    while steps < most && pin!(consume_budget()).poll(&mut context).is_ready() {
        steps += 1;
    }
    steps
}

/// The hub's newest event is this one of the tests' own.
pub(super) fn names(newest: i64) -> Result<PartitionRange, NoRange> {
    range_at(0, newest, time_of(newest))
}

#[tokio::test(start_paused = true)]
async fn a_quiet_partition_is_asked_about_after_each_silence() {
    let mut stage = Stage::behind_the_first(None).await;
    assert_eq!(stage.waits(SILENCE - SECOND).await, "");
    assert_eq!(stage.calls(), (1, 0));
    for questions in 1..4 {
        assert_eq!(stage.waits(SECOND).await, "");
        assert_eq!(stage.calls(), (1, questions));
        assert_eq!(stage.waits(SILENCE - SECOND).await, "");
        assert_eq!(stage.calls(), (1, questions));
    }
}

/// Only the time counts in which the program waits.
#[tokio::test(start_paused = true)]
async fn a_silence_is_a_sum_of_waits() {
    let mut stage = Stage::behind_the_first(None).await;
    for _ in 0..59 {
        assert_eq!(stage.waits(SECOND).await, "");
        time::advance(10 * SECOND).await;
    }
    assert_eq!(stage.calls(), (1, 0));
    assert_eq!(stage.waits(SECOND).await, "");
    assert_eq!(stage.calls(), (1, 1));
}

#[tokio::test(start_paused = true)]
async fn an_event_begins_the_silence_anew() {
    let mut stage = Stage::behind_the_first(None).await;
    assert_eq!(stage.waits(SILENCE - SECOND).await, "");
    gets(&stage.hub, [1]);
    assert_eq!(stage.waits(SILENCE - SECOND).await, "1 ");
    assert_eq!(stage.calls(), (1, 0));
    assert_eq!(stage.waits(SECOND).await, "");
    assert_eq!(stage.calls(), (1, 1));
}

/// A program that gives up each wait early gets the whole way done: the silence, the question, the look, and the item.
#[tokio::test(start_paused = true)]
async fn short_waits_lead_to_the_item_too() {
    let mut stage = Stage::behind_the_first(None).await;
    stage.all_go_up_to(5);
    stage.hub.answers_no_question();
    for _ in 0..60 {
        assert_eq!(stage.waits(SECOND).await, "");
    }
    assert_eq!(stage.calls(), (1, 1));
    assert_eq!(stage.waits(SECOND).await, "");
    stage.hub.answers_questions();
    let mut words = String::new();
    for _ in 0..=10 {
        words += &stage.waits(SECOND).await;
    }
    assert_eq!((&*words, stage.calls()), (GONE, (2, 1)));
}

#[tokio::test(start_paused = true)]
async fn a_message_goes_before_the_question() {
    let mut stage = Stage::behind_the_first(None).await;
    stage.hub.answers_no_question();
    assert_eq!(stage.waits(SILENCE + SECOND).await, "");
    assert_eq!(stage.hub.questions_under_way(), 1);
    gets(&stage.hub, [1]);
    assert_eq!(stage.waits(Duration::ZERO).await, "1 ");
    assert_eq!(
        (stage.hub.questions_under_way(), stage.calls()),
        (0, (1, 1))
    );
}

/// Its answer named 5, which never came. So there is a loss, although the hub still holds the event before the jump.
#[tokio::test(start_paused = true)]
async fn an_answer_beside_a_message_counts_at_the_next_jump() {
    let mut stage = Stage::behind_the_first(None).await;
    stage.hub.answers_no_question();
    assert_eq!(stage.waits(SILENCE + SECOND).await, "");
    stage.hub.is_told_to_say([names(5)]);
    stage.hub.answers_questions();
    gets(&stage.hub, [8]);
    assert_eq!(
        stage.waits(Duration::ZERO).await,
        "live-position-missing[0..8] 8 "
    );
}

/// The same after a break. Only then do the last event and a later one come, and the hub says that it still holds both.
#[tokio::test(start_paused = true)]
async fn an_answer_after_a_break_counts_at_the_next_jump() {
    let mut stage = Stage::behind_the_first(None).await;
    stage.hub.removes_up_to(0);
    stage.hub.answers_no_question();
    stage.breaks();
    assert_eq!(stage.waits(ANSWER_TIME + SECOND).await, "");
    assert_eq!(stage.calls(), (2, 1));
    stage.hub.is_told_to_say([names(5)]);
    stage.hub.answers_questions();
    stage.hub.falls_silent();
    gets(&stage.hub, [8]);
    stage.hub.finds_again(0, message(0));
    stage.hub.goes_on();
    assert_eq!(
        stage.waits(Duration::ZERO).await,
        "live-position-missing[0..8] 8 "
    );
    assert_eq!(stage.calls(), (2, 2));
}

#[tokio::test(start_paused = true)]
async fn a_stalled_link_mends_without_a_sign() {
    let mut stage = Stage::behind_the_first(None).await;
    stage.hub.falls_silent();
    gets(&stage.hub, [1]);
    assert_eq!(stage.waits(SILENCE).await, "1 ");
    assert_eq!((stage.calls(), stage.hub.still_open()), ((2, 1), 1));
}

/// If the last event has gone and a later one is there, that is a lost place.
#[tokio::test(start_paused = true)]
async fn a_look_can_find_a_lost_place() {
    let mut stage = Stage::behind_the_first(None).await;
    stage.hub.falls_silent();
    gets(&stage.hub, [1, 2]);
    stage.hub.removes_up_to(1);
    assert_eq!(stage.waits(SILENCE).await, "live-position-missing[0..2] 2 ");
}

/// Of all that a hub can answer, only its last event says that the partition is quiet.
#[tokio::test(start_paused = true)]
async fn an_unclear_answer_is_followed_by_a_failed_try() {
    let answers = [
        Ok(PartitionRange::NeverHadAnEvent),
        range_at(0, 0, time_of(0) + 1),
        range_at(0, 0, time_of(0) - 1),
    ];
    for answer in answers {
        let mut stage = Stage::behind_the_first(None).await;
        stage.hub.removes_up_to(0);
        stage.hub.is_told_to_say([answer.clone()]);
        assert_eq!(stage.waits(SILENCE).await, "", "{answer:?}");
        assert_eq!((stage.calls(), &*stage.strategy.heard()), ((2, 1), "?0"));
        assert_eq!(stage.waits(ANSWER_TIME).await, "", "{answer:?}");
        assert_eq!(stage.calls(), (3, 1), "{answer:?}");
        assert_eq!(stage.strategy.heard(), "Failed ?1NoAnswer", "{answer:?}");
    }
}

/// An answer that names less than the read has had doesn't pass for a quiet partition when it comes again.
#[tokio::test(start_paused = true)]
async fn a_lower_answer_never_becomes_a_quiet_partition() {
    let mut stage = Stage::behind_the_first(Some(100 * SECOND)).await;
    gets(&stage.hub, [1]);
    assert_eq!(stage.waits(Duration::ZERO).await, "1 ");
    stage.hub.removes_up_to(1);
    stage.hub.is_told_to_say((0..20).map(|_| names(0)));
    assert_eq!(stage.waits(SILENCE + 99 * SECOND).await, "");
    assert_eq!(stage.waits(20 * SECOND).await, "GaveUp ");
}

/// The hub's answer is no use, so nothing follows but another question after the next silence.
#[tokio::test(start_paused = true)]
async fn without_an_answer_the_silence_begins_anew() {
    let mut stage = Stage::behind_the_first(None).await;
    stage.hub.is_told_to_say([Err(NoRange::NotFound)]);
    assert_eq!(stage.waits(2 * SILENCE - SECOND).await, "");
    assert_eq!(stage.calls(), (1, 1));
    assert_eq!(stage.waits(SECOND).await, "");
    assert_eq!(stage.calls(), (1, 2));
}

/// The failures of a question that are no matter of the hub's, and how the read ends with them. The panic goes on to the program.
fn ends_of_a_read() -> [(NoRange, &'static str); 2] {
    [
        (a_panic().0, "StrategyPanicked "),
        (NoRange::OutOfMemory, "NotAsked "),
    ]
}

#[tokio::test(start_paused = true)]
async fn a_failed_strategy_or_a_lack_of_memory_ends_the_read() {
    for (why, end) in ends_of_a_read() {
        let mut stage = Stage::behind_the_first(None).await;
        stage.hub.is_told_to_say([Err(why.clone())]);
        assert_eq!(stage.waits(SILENCE).await, end, "{why}");
        let mut stage = Stage::behind_the_first(None).await;
        stage.hub.removes_up_to(0);
        stage.hub.is_told_to_say([Err(why.clone())]);
        stage.breaks();
        assert_eq!(stage.waits(ANSWER_TIME).await, end, "{why}");
        // Nobody knows what would have come of the try.
        assert_eq!(stage.strategy.heard(), "?0 Abandoned", "{why}");
    }
}

/// Such a failure is no answer of the hub's. If something comes from the receiver at the same moment, that goes first, and then the read ends.
#[tokio::test(start_paused = true)]
async fn a_failed_strategy_is_not_lost_beside_a_message() {
    for (why, end) in ends_of_a_read() {
        for breaks in [true, false] {
            let mut stage = Stage::behind_the_first(None).await;
            stage.hub.answers_no_question();
            assert_eq!(stage.waits(SILENCE + SECOND).await, "");
            stage.hub.is_told_to_say([Err(why.clone())]);
            stage.hub.answers_questions();
            let expected = if breaks {
                stage.breaks();
                end.to_owned()
            } else {
                gets(&stage.hub, [1]);
                format!("1 {end}")
            };
            assert_eq!(stage.waits(SECOND).await, expected, "{why}");
            assert_eq!((stage.calls(), stage.hub.still_open()), ((1, 1), 0));
        }
    }
}

/// Every other failure says nothing about the read. Nobody needs the answer any more, so the read goes on.
#[tokio::test(start_paused = true)]
async fn a_failed_question_beside_a_message_changes_nothing() {
    for why in [NoRange::TooBusy, NoRange::NotFound] {
        let mut stage = Stage::behind_the_first(None).await;
        stage.hub.answers_no_question();
        assert_eq!(stage.waits(SILENCE + SECOND).await, "");
        stage.hub.is_told_to_say([Err(why.clone())]);
        stage.hub.answers_questions();
        gets(&stage.hub, [1]);
        assert_eq!(stage.waits(SECOND).await, "1 ", "{why}");
        gets(&stage.hub, [2]);
        assert_eq!(stage.waits(SECOND).await, "2 ", "{why}");
        assert_eq!((stage.calls(), stage.hub.has_left_to_say()), ((1, 1), 0));
    }
}

/// The message has a jump before it, and the question about that fails too. The panic came first, and it goes on to the program.
#[tokio::test(start_paused = true)]
async fn a_failed_question_at_a_jump_does_not_hide_the_panic_before_it() {
    let mut stage = Stage::behind_the_first(None).await;
    stage.hub.answers_no_question();
    assert_eq!(stage.waits(SILENCE + SECOND).await, "");
    let failures = [a_panic().0, NoRange::OutOfMemory];
    stage.hub.is_told_to_say(failures.map(Err));
    stage.hub.answers_questions();
    gets(&stage.hub, [3]);
    assert_eq!(stage.waits(SECOND).await, "StrategyPanicked ");
    assert_eq!(stage.calls(), (1, 2));
}

/// An event that can't be used gives way to the failure of the question, and a number that doesn't rise goes before it (decisions 0183 and 0200). The good events in front
/// come out.
#[tokio::test(start_paused = true)]
async fn an_event_that_ends_the_read_hides_the_failure_before_it_only_if_its_number_does_not_rise()
{
    for (why, error) in [
        (a_panic().0, "StrategyPanicked "),
        (NoRange::OutOfMemory, "NotAsked "),
    ] {
        for (number, bad, error) in [
            (3, without_an_offset(3), error),
            (0, message(0), "Message "),
        ] {
            for is_behind_a_good_one in [false, true] {
                let mut stage = Stage::behind_the_first(None).await;
                stage.hub.answers_no_question();
                assert_eq!(stage.waits(SILENCE + SECOND).await, "");
                stage.hub.is_told_to_say([Err(why.clone())]);
                stage.hub.answers_questions();
                let mut expected = error.to_owned();
                if is_behind_a_good_one {
                    gets(&stage.hub, [1]);
                    expected.insert_str(0, "1 ");
                }
                stage.hub.finds_again(number, bad.clone());
                assert_eq!(stage.waits(Duration::ZERO).await, expected, "{number}");
                assert_eq!((stage.calls(), stage.hub.still_open()), ((1, 1), 0));
                assert!(stage.read.next().await.is_none());
            }
        }
    }
}

/// The event 3 comes behind an unreadable 5, so its number doesn't rise. The item for 5 comes out, and the lack of memory gives way.
#[tokio::test(start_paused = true)]
async fn a_number_that_does_not_rise_goes_before_a_lack_of_memory_behind_an_item() {
    let mut stage = Stage::behind_the_first(None).await;
    stage.hub.answers_no_question();
    assert_eq!(stage.waits(SILENCE + SECOND).await, "");
    stage.hub.is_told_to_say([Err(NoRange::OutOfMemory)]);
    stage.hub.answers_questions();
    stage.hub.gets(5, unreadable(5));
    stage.hub.finds_again(3, message(3));
    let item = stage.read.next().await;
    assert!(
        matches!(&item, Some(Ok(Item::Gap(gap))) if gap.reason == GapReason::EventUnreadable { event: event_of(&message(5)).unwrap().position }),
        "{item:?}"
    );
    assert_eq!(stage.waits(Duration::ZERO).await, "Message ");
}

/// The link of an open receiver ends while the question is out. If the strategy has panicked over that question, only a refusal of the place goes before it.
#[tokio::test(start_paused = true)]
async fn a_refusal_goes_before_the_failed_question() {
    for (why, other) in ends_of_a_read() {
        for (kind, expected) in [
            (EndingKind::PlaceRefused, "PlaceRefused "),
            (EndingKind::TakenOver, other),
        ] {
            let mut stage = Stage::behind_the_first(None).await;
            stage.hub.answers_no_question();
            assert_eq!(stage.waits(SILENCE + SECOND).await, "");
            stage.hub.is_told_to_say([Err(why.clone())]);
            stage.hub.answers_questions();
            stage.hub.ends(kind, None);
            assert_eq!(stage.waits(Duration::ZERO).await, expected, "{kind:?}");
            assert!(stage.read.next().await.is_none());
        }
    }
}

/// Then nobody knows yet whether the question fails, and the read doesn't wait for that.
#[tokio::test(start_paused = true)]
async fn while_the_question_is_out_the_event_ends_the_read() {
    let mut stage = Stage::behind_the_first(None).await;
    stage.hub.answers_no_question();
    assert_eq!(stage.waits(SILENCE + SECOND).await, "");
    assert_eq!(stage.hub.questions_under_way(), 1);
    stage.hub.finds_again(1, without_an_offset(1));
    assert_eq!(stage.waits(Duration::ZERO).await, "Message ");
    assert_eq!(stage.hub.questions_under_way(), 0);
}

/// Behind a break, the event itself shows that the last one has gone, or that the hub has another history. No question is needed for that, so the item comes
/// before the failure. If the strategy also panics as it hears of the repair, that goes before the lack of memory, and the item comes all the same.
#[tokio::test(start_paused = true)]
async fn an_item_that_needs_no_question_comes_before_the_failure() {
    for (number, bad, expected) in [
        (3, without_an_offset(3), "live-position-missing[0..3] "),
        (0, message_with(0, 77, "secret"), "position-mismatch[0..-] "),
    ] {
        for panics_at_the_repair in [false, true] {
            let mut stage = Stage::behind_the_first(None).await;
            stage.hub.removes_up_to(0);
            stage.hub.answers_no_question();
            stage.breaks();
            assert_eq!(stage.waits(ANSWER_TIME + SECOND).await, "");
            stage.hub.is_told_to_say([Err(NoRange::OutOfMemory)]);
            stage.hub.answers_questions();
            stage.hub.finds_again(number, bad.clone());
            let error = if panics_at_the_repair {
                stage.strategy.panics_in(Call::Ended);
                "StrategyPanicked "
            } else {
                "NotAsked "
            };
            let expected = format!("{expected}{error}");
            assert_eq!(stage.waits(Duration::ZERO).await, expected);
            assert_eq!((stage.calls(), stage.hub.still_open()), ((2, 1), 0));
        }
    }
}

/// The strategy has panicked over the question. Another event under the last one's number shows another history, and the program hears of both.
#[tokio::test(start_paused = true)]
async fn another_event_under_the_last_number_is_told_before_the_panic() {
    for (why, error) in ends_of_a_read() {
        let mut stage = Stage::behind_the_first(None).await;
        stage.hub.removes_up_to(0);
        stage.hub.answers_no_question();
        stage.breaks();
        assert_eq!(stage.waits(ANSWER_TIME + SECOND).await, "");
        stage.hub.is_told_to_say([Err(why)]);
        stage.hub.answers_questions();
        stage.hub.finds_again(0, message_with(0, 77, "secret"));
        let expected = format!("position-mismatch[0..-] {error}");
        assert_eq!(stage.waits(Duration::ZERO).await, expected);
        assert!(stage.read.next().await.is_none());
    }
}

/// The message uses up the rest of the task's turn, and then the program gives up its wait. The failure is there all the same.
#[tokio::test(start_paused = true)]
async fn a_task_at_the_end_of_its_turn_loses_no_failed_question() {
    yield_now().await;
    let whole = uses_up_the_turn(usize::MAX);
    for left in 0..5 {
        let mut stage = Stage::behind_the_first(None).await;
        stage.hub.answers_no_question();
        assert_eq!(stage.waits(SILENCE + SECOND).await, "");
        stage.hub.is_told_to_say([Err(NoRange::OutOfMemory)]);
        stage.hub.answers_questions();
        gets(&stage.hub, [1]);
        yield_now().await;
        uses_up_the_turn(whole - left);
        let mut words = String::new();
        if let Some(Some(next)) = call(&mut stage.read) {
            written(&next, &mut words);
        }
        yield_now().await;
        words += &stage.waits(SECOND).await;
        assert_eq!(words, "1 NotAsked ", "{left}");
    }
}

/// The question has failed, and the next try of it is due. But an event has come, so nobody needs an answer.
#[tokio::test(start_paused = true)]
async fn no_question_goes_out_beside_a_message() {
    let mut stage = Stage::behind_the_first(None).await;
    stage.hub.is_told_to_say([Err(NoRange::TooBusy)]);
    assert_eq!(stage.waits(SILENCE).await, "");
    assert_eq!(stage.calls(), (1, 1));
    time::advance(SECOND).await;
    gets(&stage.hub, [1]);
    assert_eq!(stage.waits(Duration::ZERO).await, "1 ");
    assert_eq!(stage.calls(), (1, 1));
}

/// The silence began before a break, so it is over soon after that. The receiver has fallen silent before the repair, which is a failed try, and the
/// strategy is asked about the next one.
#[tokio::test(start_paused = true)]
async fn a_look_before_the_repair_is_another_try() {
    let mut stage = Stage::new(LiveStart::Earliest, None);
    assert_eq!(stage.waits(SILENCE - SECOND).await, "");
    assert_eq!(stage.strategy.heard(), "?0 Answered");
    stage.breaks();
    assert_eq!(stage.waits(Duration::ZERO).await, "");
    stage.hub.has_had(3, &message(3));
    assert_eq!(stage.waits(SECOND).await, "");
    assert_eq!(stage.calls(), (3, 1));
    assert_eq!(stage.strategy.heard(), "?0 Failed ?1NoAnswer");
    // The look brings nothing, and that is no failed try.
    assert_eq!(stage.waits(30 * SECOND).await, "");
    assert_eq!(
        (stage.calls(), &*stage.strategy.heard()),
        ((3, 1), "Answered")
    );
}

/// While an item is open, a receiver that is only silent is no failed try, also if the repair is still owed (ITEM-25). One that breaks or doesn't open is.
#[tokio::test(start_paused = true)]
async fn a_silent_receiver_under_an_open_item_fails_no_try_before_the_repair() {
    let busy = (EndingKind::TooBusy, Step::OpeningTheReceiver, None);
    for fails in [None, Some("breaks"), Some("does not open")] {
        let mut stage = Stage::with_an_open_item().await;
        assert_eq!(stage.waits(SILENCE - SECOND).await, "");
        stage.breaks();
        assert_eq!(stage.waits(Duration::ZERO).await, "");
        stage.strategy.heard();
        stage.strategy.gives_up_next();
        // The silence is over a second after the break, and the hub names an event that is new.
        stage.all_go_up_to(7);
        match fails {
            Some("breaks") => stage.breaks(),
            Some(_) => stage.hub.fails_openings([busy]),
            None => {}
        }
        let words = stage.waits(SECOND).await;
        if fails.is_some() {
            assert_eq!(words, "GaveUp ", "{fails:?}");
            assert!(stage.strategy.heard().starts_with("Failed ?1"));
            continue;
        }
        assert_eq!((&*words, stage.calls()), ("", (4, 2)));
        assert_eq!(stage.strategy.heard(), "", "the same try goes on");
        assert_eq!(stage.waits(2 * ANSWER_TIME).await, "");
        gets(&stage.hub, [9]);
        assert_eq!(stage.waits(Duration::ZERO).await, "9 ");
        assert_eq!(stage.strategy.heard(), "Answered");
    }
}

/// The same try goes on there, and so does the time for all tries. Otherwise a hub that lets nobody in any more would keep the read trying for ever.
#[tokio::test(start_paused = true)]
async fn the_limit_runs_in_a_look_under_an_open_item() {
    let mut stage = Stage::behind_the_first(Some(15 * SECOND)).await;
    stage.all_go_up_to(5);
    assert_eq!(stage.waits(SILENCE + ANSWER_TIME).await, GONE);
    assert_eq!(stage.waits(SILENCE - SECOND).await, "");
    // The opening after the break takes two seconds of the limit. They stay used.
    stage.hub.answers_no_opening();
    stage.breaks();
    assert_eq!(stage.waits(2 * SECOND).await, "");
    stage.hub.answers_openings();
    assert_eq!(stage.waits(Duration::ZERO).await, "");
    stage.strategy.heard();
    stage.all_go_up_to(7);
    stage.hub.answers_no_opening();
    assert_eq!(stage.waits(SECOND).await, "");
    // It runs on while the program is away, too.
    assert_eq!(stage.waits(10 * SECOND).await, "");
    time::advance(2 * SECOND).await;
    assert_eq!(stage.waits(SECOND - Duration::from_millis(1)).await, "");
    assert_eq!(stage.waits(Duration::from_millis(1)).await, "GaveUp ");
    assert_eq!(stage.strategy.heard(), "Abandoned");
}

/// Nor does it stand still once the receiver of that look is open. The look is a part of the try, and only its end proves the place.
#[tokio::test(start_paused = true)]
async fn the_limit_ends_an_open_look_under_an_open_item() {
    let mut stage = Stage::behind_the_first(Some(15 * SECOND)).await;
    stage.all_go_up_to(5);
    assert_eq!(stage.waits(SILENCE + ANSWER_TIME).await, GONE);
    assert_eq!(stage.waits(SILENCE - SECOND).await, "");
    stage.breaks();
    assert_eq!(stage.waits(Duration::ZERO).await, "");
    stage.strategy.heard();
    stage.all_go_up_to(7);
    stage.hub.answers_no_opening();
    assert_eq!(stage.waits(SECOND).await, "");
    assert_eq!(stage.waits(10 * SECOND).await, "");
    stage.hub.answers_openings();
    assert_eq!(stage.waits(5 * SECOND - Duration::from_millis(1)).await, "");
    assert_eq!((stage.calls(), stage.hub.still_open()), ((4, 2), 1));
    assert_eq!(stage.waits(Duration::from_millis(1)).await, "GaveUp ");
    assert_eq!(stage.strategy.heard(), "Abandoned");
}

/// The receiver has been open for 30 seconds, whether the hub says something or not.
#[tokio::test(start_paused = true)]
async fn the_repair_is_told_while_a_question_is_out() {
    let mut stage = Stage::new(LiveStart::Earliest, None);
    assert_eq!(stage.waits(35 * SECOND).await, "");
    stage.breaks();
    stage.hub.answers_no_question();
    assert_eq!(
        stage.waits(30 * SECOND - Duration::from_millis(1)).await,
        ""
    );
    assert_eq!(stage.calls(), (2, 1));
    assert_eq!(stage.strategy.heard(), "?0 Answered ?0");
    assert_eq!(stage.waits(Duration::from_millis(1)).await, "");
    assert_eq!(stage.strategy.heard(), "Answered");
    assert_eq!(stage.hub.questions_under_way(), 1);
}

/// Nothing has come yet, and the program knows of no event that could be missing. Each event that the hub names brings one look.
#[tokio::test(start_paused = true)]
async fn a_read_from_the_earliest_event_looks_once_for_each_event_named() {
    let mut stage = Stage::new(LiveStart::Earliest, None);
    assert_eq!(stage.waits(SILENCE).await, "");
    assert_eq!(stage.calls(), (1, 1), "the hub never had an event");
    stage.all_go_up_to(3);
    assert_eq!(stage.waits(SILENCE + ANSWER_TIME).await, "");
    assert_eq!(stage.calls(), (2, 2));
    assert_eq!(stage.waits(SILENCE).await, "");
    assert_eq!(stage.calls(), (2, 3), "it is the same event");
    stage.all_go_up_to(4);
    assert_eq!(stage.waits(SILENCE + ANSWER_TIME).await, "");
    assert_eq!(stage.calls(), (3, 4));
    assert_eq!(stage.strategy.heard().matches("Failed").count(), 0);
    gets(&stage.hub, [5]);
    assert_eq!(stage.waits(Duration::ZERO).await, "5 ");
}

/// Then the answer time says nothing.
#[tokio::test(start_paused = true)]
async fn a_break_before_the_first_event_from_the_earliest_waits_for_the_silence() {
    let mut stage = Stage::new(LiveStart::Earliest, None);
    stage.hub.has_had(3, &message(3));
    assert_eq!(stage.waits(SECOND).await, "");
    stage.breaks();
    assert_eq!(stage.waits(SILENCE - 2 * SECOND).await, "");
    assert_eq!(stage.calls(), (2, 0));
    assert_eq!(stage.waits(SECOND).await, "");
    assert_eq!(stage.calls(), (3, 1));
}

/// The new receiver doesn't open at first. What the hub had named is forgotten by then, so it is asked again.
#[tokio::test(start_paused = true)]
async fn a_look_that_does_not_open_is_a_break() {
    let mut stage = Stage::behind_the_first(None).await;
    stage.all_go_up_to(5);
    let busy = (EndingKind::TooBusy, Step::OpeningTheReceiver, None);
    stage.hub.fails_openings([busy]);
    assert_eq!(stage.waits(SILENCE + ANSWER_TIME).await, GONE);
    assert_eq!(stage.calls(), (3, 2));
}

/// The hub names the unreadable event, which was reported. The one before that isn't its newest.
#[tokio::test(start_paused = true)]
async fn an_unreadable_event_confirms_the_place_too() {
    let mut stage = Stage::behind_the_first(None).await;
    stage.hub.gets(1, unreadable(1));
    assert_eq!(stage.waits(Duration::ZERO).await, "event-unreadable[0..-] ");
    stage.hub.removes_up_to(1);
    stage.breaks();
    assert_eq!(stage.waits(ANSWER_TIME + SECOND).await, "");
    assert_eq!(stage.calls(), (2, 1));
    gets(&stage.hub, [2]);
    assert_eq!(stage.waits(Duration::ZERO).await, "2 ");
    assert_eq!(stage.calls(), (2, 1));
}

/// The place is confirmed, and the hub removed what came behind it. The jump shows that.
#[tokio::test(start_paused = true)]
async fn a_jump_behind_a_confirmed_place_is_asked_about() {
    for (is_broken, is_a_hole) in [(true, true), (true, false), (false, true), (false, false)] {
        let mut stage = if is_broken {
            let stage = Stage::behind_the_first(None).await;
            stage.hub.removes_up_to(0);
            stage.breaks();
            stage
        } else {
            let stage = Stage::resumes(BEHIND, None);
            stage.hub.removes_up_to(3);
            stage
        };
        assert_eq!(stage.waits(SILENCE).await, "");
        let last = if is_broken { 0 } else { 3 };
        let questions = stage.hub.questions();
        stage.hub.falls_silent();
        gets(&stage.hub, [6, 7]);
        stage.hub.removes_up_to(6);
        stage.hub.goes_on();
        // By the hub's oldest number, it still has the last event. Then the numbers have a hole, and nothing is missing.
        let item = if is_a_hole {
            (stage.hub).is_told_to_say([range_at(last, 7, time_of(7))]);
            String::new()
        } else {
            format!("live-position-missing[{last}..7] ")
        };
        assert_eq!(stage.waits(Duration::ZERO).await, item + "7 ");
        assert_eq!(stage.hub.questions(), questions + 1, "it is asked");
    }
}

/// The hub names the last event, and that one comes late, on the same receiver.
#[tokio::test(start_paused = true)]
async fn a_last_event_that_comes_late_is_passed_over() {
    let mut late = Stage::resumes(BEHIND, None);
    late.hub.removes_up_to(3);
    assert_eq!(late.waits(SILENCE).await, "");
    assert_eq!(late.calls(), (1, 1));
    // The hub still had it after all.
    late.hub.finds_again(3, message(3));
    gets(&late.hub, [4]);
    assert_eq!(late.waits(Duration::ZERO).await, "4 ");
}

/// The same after the item. That stays open, so the event behind it needs neither a second one nor a question.
#[tokio::test(start_paused = true)]
async fn a_last_event_that_comes_late_leaves_the_item_open() {
    let mut stage = Stage::with_an_open_item().await;
    stage.hub.finds_again(0, message(0));
    assert_eq!(stage.waits(Duration::ZERO).await, "");
    gets(&stage.hub, [9]);
    assert_eq!(stage.waits(Duration::ZERO).await, "9 ");
    assert_eq!(stage.calls(), (2, 1));
}

/// After a confirmed place and after the item, what comes under the last event's number is still compared, and so is a lower number.
#[tokio::test(start_paused = true)]
async fn another_event_in_place_of_the_last_one_is_noticed() {
    for is_gone in [true, false] {
        for (number, expected) in [
            (3, "position-mismatch[3..-] PositionMismatch "),
            (2, "Message "),
        ] {
            let mut stage = Stage::resumes(BEHIND, None);
            stage.hub.removes_up_to(3);
            let before = if is_gone {
                stage.all_go_up_to(5);
                "live-position-missing[3..-] "
            } else {
                ""
            };
            assert_eq!(stage.waits(SILENCE + ANSWER_TIME).await, before);
            let other = message_with(number, time_of(number) + 1, "another");
            stage.hub.finds_again(number, other);
            assert_eq!(stage.waits(Duration::ZERO).await, expected, "{is_gone}");
        }
    }
}

/// The hub has confirmed the checkpoint's event, and the link breaks before anything has come. The next receiver gives that event, and the program has had it.
#[tokio::test(start_paused = true)]
async fn a_confirmed_place_is_compared_anew_after_a_break() {
    let mut stage = Stage::resumes(BEHIND, None);
    stage.hub.removes_up_to(3);
    assert_eq!(stage.waits(SILENCE).await, "");
    stage.hub.finds_again(3, message(3));
    stage.hub.falls_silent();
    stage.breaks();
    gets(&stage.hub, [4]);
    assert_eq!(stage.waits(Duration::ZERO).await, "4 ");
    // And if it has gone, that is a lost place.
    let mut stage = Stage::resumes(BEHIND, None);
    stage.hub.removes_up_to(3);
    assert_eq!(stage.waits(SILENCE).await, "");
    stage.breaks();
    gets(&stage.hub, [4]);
    assert_eq!(
        stage.waits(Duration::ZERO).await,
        "live-position-missing[3..4] 4 "
    );
}

/// The event at which the read goes on comes out, if the link had stalled.
#[tokio::test(start_paused = true)]
async fn an_event_that_is_due_comes_out_after_a_stall() {
    let mut stage = Stage::resumes(Side::At, None);
    stage.hub.removes_up_to(3);
    assert_eq!(stage.waits(SILENCE - SECOND).await, "");
    stage.hub.falls_silent();
    stage.hub.finds_again(3, message(3));
    assert_eq!(stage.waits(SECOND).await, "3 ");
    assert_eq!(stage.calls(), (2, 1));
}

/// A resume whose link breaks before anything has come. The new receiver has the answer time, and then the hub is asked.
#[tokio::test(start_paused = true)]
async fn a_break_before_the_first_event_of_a_resume_is_asked_about() {
    let cases = [
        (BEHIND, names(3), "", 2),
        (BEHIND, names(5), "live-position-missing[3..-] ", 2),
        (Side::At, names(3), "live-position-missing[-..-] ", 2),
        (BEHIND, names(2), "", 3),
        (BEHIND, Err(NoRange::NotFound), "", 3),
    ];
    for (side, answer, expected, openings) in cases {
        let mut stage = Stage::resumes(side, None);
        stage.hub.removes_up_to(3);
        stage.hub.is_told_to_say([answer.clone()]);
        assert_eq!(stage.waits(SECOND).await, "");
        stage.breaks();
        assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, "", "{answer:?}");
        assert_eq!(stage.calls(), (2, 0), "{answer:?}");
        assert_eq!(stage.waits(SECOND).await, expected, "{answer:?}");
        assert_eq!(stage.calls(), (openings, 1), "{answer:?}");
    }
}

/// The first receiver has no such time: a start on a quiet partition is no break.
#[tokio::test(start_paused = true)]
async fn the_first_receiver_of_a_resume_waits_for_the_silence() {
    let mut stage = Stage::resumes(BEHIND, Some(5 * SECOND));
    stage.hub.removes_up_to(3);
    assert_eq!(stage.waits(SILENCE - SECOND).await, "");
    assert_eq!(stage.calls(), (1, 0));
}

#[tokio::test(start_paused = true)]
async fn the_item_covers_the_next_event_and_nothing_behind_it() {
    let mut stage = Stage::with_an_open_item().await;
    gets(&stage.hub, [9]);
    assert_eq!(stage.waits(Duration::ZERO).await, "9 ");
    assert_eq!(stage.calls(), (2, 1));
    stage.jumps_to(12);
    assert_eq!(
        stage.waits(Duration::ZERO).await,
        "live-position-missing[9..12] 12 "
    );
}

/// The next event has closed the first item. What goes behind that is another loss.
#[tokio::test(start_paused = true)]
async fn a_second_loss_has_an_item_of_its_own() {
    for next in [message(9), unreadable(9)] {
        let mut stage = Stage::with_an_open_item().await;
        stage.hub.gets(9, next);
        stage.waits(Duration::ZERO).await;
        stage.all_go_up_to(12);
        let words = stage.waits(SILENCE + ANSWER_TIME).await;
        assert!(words.starts_with("live-position-missing["), "{words}");
        assert!(words.ends_with("..-] "), "{words}");
    }
}

/// It has an item of its own, and closes the open one.
#[tokio::test(start_paused = true)]
async fn an_unreadable_event_closes_the_item() {
    let mut stage = Stage::with_an_open_item().await;
    stage.hub.gets(9, unreadable(9));
    assert_eq!(stage.waits(Duration::ZERO).await, "event-unreadable[0..-] ");
    stage.jumps_to(12);
    assert_eq!(
        stage.waits(Duration::ZERO).await,
        "live-position-missing[0..12] 12 "
    );
}

/// The last event need not come back while the item is open. If it does, it is passed over, and the item stays open.
#[tokio::test(start_paused = true)]
async fn the_item_stays_open_over_a_break() {
    for comes_back in [true, false] {
        let mut stage = Stage::with_an_open_item().await;
        if comes_back {
            stage.hub.finds_again(0, message(0));
        }
        stage.breaks();
        assert_eq!(stage.waits(3 * ANSWER_TIME).await, "", "{comes_back}");
        assert_eq!(stage.calls(), (3, 1), "{comes_back}");
        gets(&stage.hub, [9]);
        assert_eq!(stage.waits(Duration::ZERO).await, "9 ", "{comes_back}");
        assert_eq!(stage.calls(), (3, 1), "{comes_back}");
    }
}

/// While it is open, no answer makes a silent receiver a failed try.
#[tokio::test(start_paused = true)]
async fn no_try_fails_while_the_item_is_open() {
    let answers = [
        names(5),
        names(7),
        range_at(0, 0, time_of(0) + 1),
        Ok(PartitionRange::NeverHadAnEvent),
        Err(NoRange::NotFound),
    ];
    for answer in answers {
        let mut stage = Stage::with_an_open_item().await;
        stage.strategy.heard();
        stage.hub.is_told_to_say([answer.clone()]);
        assert_eq!(
            stage.waits(SILENCE + 3 * ANSWER_TIME).await,
            "",
            "{answer:?}"
        );
        let heard = stage.strategy.heard();
        assert!(!heard.contains("Failed"), "{answer:?}: {heard}");
        assert!(stage.hub.openings() <= 3, "{answer:?}");
    }
}

/// Its place can't be known, so the read ends. The item stands for what is missing already.
#[tokio::test(start_paused = true)]
async fn an_event_without_a_place_brings_no_second_item() {
    for breaks in [true, false] {
        let mut stage = Stage::with_an_open_item().await;
        if breaks {
            stage.breaks();
        }
        stage.hub.gets(9, without_an_offset(9));
        assert_eq!(stage.waits(Duration::ZERO).await, "Message ", "{breaks}");
    }
}

/// The time for all tries stands still as soon as the receiver stays. If it didn't, a sound read of a quiet partition would end.
#[tokio::test(start_paused = true)]
async fn a_quiet_read_outlasts_the_limit() {
    let limit = Some(20 * SECOND);
    // A break, and the hub confirms the place.
    let mut confirmed = Stage::behind_the_first(limit).await;
    confirmed.hub.removes_up_to(0);
    confirmed.breaks();
    assert_eq!(confirmed.waits(ANSWER_TIME * 5 - SECOND).await, "");
    // A look, and all has gone.
    let mut gone = Stage::behind_the_first(limit).await;
    gone.all_go_up_to(5);
    assert_eq!(gone.waits(SILENCE + 5 * ANSWER_TIME - SECOND).await, GONE);
    // A look in a read that has had nothing.
    let mut empty = Stage::new(LiveStart::Earliest, limit);
    empty.hub.has_had(3, &message(3));
    assert_eq!(empty.waits(SILENCE + 5 * ANSWER_TIME - SECOND).await, "");
    // A look, and the last event comes back.
    let mut back = Stage::behind_the_first(limit).await;
    back.hub.is_told_to_say([names(5)]);
    assert_eq!(back.waits(SILENCE + 5 * ANSWER_TIME - SECOND).await, "");
    for (stage, openings) in [(&confirmed, 2), (&gone, 2), (&empty, 2), (&back, 2)] {
        assert_eq!(stage.hub.openings(), openings);
        assert_eq!(stage.hub.still_open(), 1);
    }
}

/// The hub has just confirmed the place, so the next question is due a whole silence later.
#[tokio::test(start_paused = true)]
async fn the_question_behind_a_break_begins_the_silence_anew() {
    let mut stage = Stage::behind_the_first(None).await;
    stage.hub.removes_up_to(0);
    assert_eq!(stage.waits(SILENCE - SECOND).await, "");
    stage.breaks();
    assert_eq!(stage.waits(ANSWER_TIME).await, "");
    assert_eq!(stage.calls(), (2, 1));
    assert_eq!(stage.waits(SILENCE - SECOND).await, "");
    assert_eq!(stage.calls(), (2, 1));
    assert_eq!(stage.waits(SECOND).await, "");
    assert_eq!(stage.calls(), (2, 2));
}

/// The first look took half of the time. The wait behind it takes none, so the next break finds the other half.
#[tokio::test(start_paused = true)]
async fn the_time_for_all_tries_stands_still_behind_a_confirmed_place() {
    let mut stage = Stage::behind_the_first(Some(2 * ANSWER_TIME)).await;
    stage.hub.removes_up_to(0);
    stage.breaks();
    assert_eq!(stage.waits(ANSWER_TIME + 15 * SECOND).await, "");
    assert_eq!(stage.calls(), (2, 1));
    stage.hub.answers_no_opening();
    stage.breaks();
    assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, "");
    assert_eq!(stage.waits(SECOND).await, "GaveUp ");
}

/// Once the question is out, the hub has the answer time, also if the time for all tries is over meanwhile.
#[tokio::test(start_paused = true)]
async fn the_limit_does_not_cut_off_a_question() {
    let mut stage = Stage::behind_the_first(Some(15 * SECOND)).await;
    stage.hub.removes_up_to(0);
    stage.hub.answers_no_question();
    stage.breaks();
    assert_eq!(stage.waits(18 * SECOND).await, "");
    assert_eq!(stage.calls(), (2, 1));
    assert_eq!(stage.strategy.heard(), "?0", "nothing is settled yet");
    stage.hub.answers_questions();
    assert_eq!(stage.waits(11 * SECOND).await, "");
    assert_eq!(stage.strategy.heard(), "");
    assert_eq!(stage.waits(9 * SECOND).await, "");
    assert_eq!(stage.strategy.heard(), "Answered", "it is repaired");
    assert_eq!(stage.calls(), (2, 1));
    // If no answer helps, there is no time for another try, and nobody knows what would have come of this one.
    let mut stage = Stage::behind_the_first(Some(15 * SECOND)).await;
    stage.hub.removes_up_to(0);
    stage.hub.answers_no_question();
    stage.breaks();
    assert_eq!(
        stage.waits(20 * SECOND - Duration::from_millis(1)).await,
        ""
    );
    assert_eq!(stage.strategy.heard(), "?0");
    assert_eq!(stage.waits(SECOND).await, "GaveUp ");
    assert_eq!(stage.strategy.heard(), "Abandoned");
    assert_eq!(stage.calls(), (2, 1));
}

/// If the time for all tries is over before the answer time, the hub isn't asked any more, also if the program looks only after both.
#[tokio::test(start_paused = true)]
async fn a_limit_before_the_answer_time_ends_the_read() {
    for away in [Duration::ZERO, 20 * SECOND] {
        let mut stage = Stage::behind_the_first(Some(5 * SECOND)).await;
        stage.hub.removes_up_to(0);
        stage.breaks();
        assert_eq!(stage.waits(Duration::ZERO).await, "");
        time::advance(away).await;
        assert_eq!(stage.waits(5 * SECOND).await, "GaveUp ");
        assert_eq!(stage.calls(), (2, 0));
    }
    // The other way round, it is asked.
    let mut stage = Stage::behind_the_first(Some(15 * SECOND)).await;
    stage.hub.removes_up_to(0);
    stage.breaks();
    assert_eq!(stage.waits(Duration::ZERO).await, "");
    time::advance(20 * SECOND).await;
    assert_eq!(stage.waits(Duration::ZERO).await, "");
    assert_eq!(stage.calls(), (2, 1));
}

/// The task has used up its turn as the program asks for the first time. The limit counts from then, and not from the task's next turn.
#[tokio::test(start_paused = true)]
async fn the_limit_begins_with_the_first_call() {
    let mut stage = Stage::new(LiveStart::Earliest, Some(5 * SECOND));
    uses_up_the_turn(usize::MAX);
    assert!(call(&mut stage.read).is_none());
    assert_eq!(stage.hub.openings(), 0);
    time::advance(5 * SECOND).await;
    assert_eq!(stage.waits(Duration::ZERO).await, "GaveUp ");
}

/// While an item is open, a silent receiver is no failed try, whatever the hub says, or if it says nothing (decision 0166, point 5).
#[test]
fn an_open_item_rules_out_a_failed_try() {
    let later = event_of(&message(5)).unwrap().position;
    let mut rules = Silence::new(silence(SILENCE));
    assert_eq!(rules.looked_in_vain(true, None), EmptyLook::Failed);
    let unclear = Some((Newest::Unclear, None));
    assert_eq!(rules.looked_in_vain(true, unclear), EmptyLook::Failed);
    let gone = rules.looked_in_vain(true, Some((Newest::Later, Some(later))));
    assert_eq!(gone, EmptyLook::Gone);
    assert_eq!(rules.looked_in_vain(true, None), EmptyLook::Waits);
    assert_eq!(rules.looked_in_vain(true, unclear), EmptyLook::Waits);
    rules.an_event_came();
    assert_eq!(rules.looked_in_vain(true, None), EmptyLook::Failed);
}

/// The share is drawn anew, so that partitions that fall silent together don't ask together.
#[test]
fn a_silence_lasts_a_minute_and_a_share_of_half_a_minute() {
    let usual = SilenceTime::default();
    let lengths: Vec<_> = (0..100).map(|_| usual.drawn()).collect();
    let (least, most) = (SILENCE, SILENCE * 3 / 2);
    assert!(lengths.iter().all(|length| (least..=most).contains(length)));
    let spread = *lengths.iter().max().unwrap() - *lengths.iter().min().unwrap();
    assert!(spread > 10 * SECOND, "{spread:?}");
    let greatest = SilenceTime {
        time: SILENCE,
        share: || u32::MAX,
    };
    assert!(greatest.drawn() > most - SECOND);
    assert_eq!(silence(SILENCE).drawn(), SILENCE);
}

/// The hub's time counts, and not only its number.
#[test]
fn the_tests_name_an_event_as_the_hub_does() {
    let Ok(PartitionRange::HadEvents { enqueued_time, .. }) = names(5) else {
        panic!("it names one");
    };
    let event = event_of(&message(5)).unwrap();
    assert_eq!(event.position.enqueued_time, enqueued_time);
    assert_ne!(enqueued_time, Timestamp::new(0));
}
