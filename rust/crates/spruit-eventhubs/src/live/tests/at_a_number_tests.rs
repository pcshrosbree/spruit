//! A read that starts at a sequence number, up to its first event: its two questions, what it passes over, and what a break or a silence does
//! (decisions 0161, 0166 and 0176). The shared cases show the rest.

use std::fmt::Write as _;
use std::sync::Arc;
use std::time::Duration;

use tokio::time::{Instant, timeout_at};

use super::hub_question_tests::a_panic;
use super::live_read_tests::{call, gets};
use super::messages::{message, message_with, time_of, unreadable, without_an_offset};
use super::stand_in::questions::{Answer, range, range_at};
use super::stand_in::{HandsOver, StandIn};
use super::strategies::{Call, Noting, asking, silence};
use crate::Timestamp;
use crate::event::position::EventPosition;
use crate::live::hub::{EndingKind, Place, Step};
use crate::live::hub_question::NoRange;
use crate::live::hub_start::SoughtHubStart;
use crate::live::hub_tries::HubAccess;
use crate::live::live_read::{LiveRead, LiveReadError};
use crate::live::number_start::SoughtStart;
use crate::partition::Item;
use crate::question::PartitionRange;

pub(super) const ANSWER_TIME: Duration = Duration::from_secs(10);
pub(super) const SILENCE: Duration = Duration::from_secs(60);
pub(super) const SECOND: Duration = Duration::from_secs(1);
/// So long a silence lasts, and the look behind it.
pub(super) const LOOK: Duration = Duration::from_secs(70);

/// The hub refuses the right to ask. No other try can help.
pub(super) const REFUSED: Answer = Err(NoRange::RightRefused);

pub(super) struct Stage {
    pub(super) hub: StandIn,
    pub(super) read: LiveRead<StandIn>,
    pub(super) strategy: Arc<Noting>,
}

impl Stage {
    /// A start at this number. The hub has had the events up to `newest`, and still holds those from `oldest` on.
    fn new(number: i64, oldest: i64, newest: i64) -> Self {
        Self::with_limit(number, oldest, newest, None)
    }

    fn with_limit(number: i64, oldest: i64, newest: i64, limit: Option<Duration>) -> Self {
        let start = SoughtStart::at(Some(number)).unwrap();
        Self::from(SoughtHubStart::Number(start), oldest, newest, limit)
    }

    /// A start at the time of the event with this number.
    pub(super) fn at_a_time(number: i64, oldest: i64, newest: i64) -> Self {
        let time = Timestamp::new(time_of(number));
        Self::from(SoughtHubStart::Time(time), oldest, newest, None)
    }

    /// The same with a start at the newest event.
    pub(super) fn newest(oldest: i64, newest: i64) -> Self {
        let start = SoughtHubStart::Number(SoughtStart::newest());
        Self::from(start, oldest, newest, None)
    }

    /// The same, and the hub is asked after such a silence.
    pub(super) fn newest_after(silence: Duration, oldest: i64, newest: i64) -> Self {
        let start = SoughtHubStart::Number(SoughtStart::newest());
        Self::with_silence(start, oldest, newest, None, silence)
    }

    pub(super) fn from(
        start: SoughtHubStart,
        oldest: i64,
        newest: i64,
        limit: Option<Duration>,
    ) -> Self {
        Self::with_silence(start, oldest, newest, limit, SILENCE)
    }

    fn with_silence(
        start: SoughtHubStart,
        oldest: i64,
        newest: i64,
        limit: Option<Duration>,
        its_silence: Duration,
    ) -> Self {
        let hub = StandIn::new(HandsOver::All, 100);
        gets(&hub, 0..=newest);
        hub.removes_up_to(oldest - 1);
        let strategy = Noting::waiting([]);
        let access = HubAccess {
            silence: silence(its_silence),
            ..asking(Arc::clone(&strategy), limit)
        };
        let own = hub.clone();
        let read = match start {
            SoughtHubStart::Number(start) => {
                LiveRead::at_a_number(own, start, 10, ANSWER_TIME, access)
            }
            SoughtHubStart::Time(time) => LiveRead::at_a_time(own, time, 10, ANSWER_TIME, access),
        };
        Self {
            hub,
            read,
            strategy,
        }
    }

    /// What comes while the program waits for so long: the number of each event, each gap item with its two events, and the words of the error.
    pub(super) async fn waits(&mut self, time: Duration) -> String {
        let end = Instant::now() + time;
        let mut words = String::new();
        loop {
            let next = match timeout_at(end, self.read.next()).await {
                Ok(next) => Some(next),
                Err(_) => call(&mut self.read),
            };
            match next {
                None | Some(None) => return words,
                Some(Some(next)) => {
                    written(&next, &mut words);
                    assert!(
                        next.is_ok() || matches!(call(&mut self.read), Some(None)),
                        "the read goes on behind an error"
                    );
                }
            }
        }
    }

    pub(super) async fn now(&mut self) -> String {
        self.waits(Duration::ZERO).await
    }

    pub(super) fn says(&self, answers: impl IntoIterator<Item = Answer>) {
        self.hub.is_told_to_say(answers);
    }

    pub(super) fn breaks(&self) {
        self.hub.ends(EndingKind::ConnectionFailed, None);
    }

    /// The hub gets events up to this number, and removes them all before a receiver gives them.
    pub(super) fn all_go_up_to(&self, number: i64) {
        self.hub.falls_silent();
        gets(&self.hub, [number]);
        self.hub.removes_up_to(number);
        self.hub.goes_on();
    }

    /// The numbers at which the hub was opened, or the time behind which it was.
    pub(super) fn places(&self) -> Vec<i64> {
        let places = self.hub.places().into_iter();
        places
            .map(|place| match place {
                Place::Beginning => -1,
                Place::AtNumber(number) => number,
                Place::AtOffset(_) => panic!("no offset was asked for"),
                Place::BehindTime(time) => time.unix_milliseconds(),
            })
            .collect()
    }
}

fn written(next: &Result<Item, LiveReadError>, words: &mut String) {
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
            let error = error.to_string();
            assert!(
                ![debug, error.clone()]
                    .iter()
                    .any(|it| it.contains("secret"))
            );
            *words += &error;
        }
    }
}

/// The hub's newest event is this one of the tests' own.
pub(super) fn names(oldest: i64, newest: i64) -> Answer {
    range_at(oldest, newest, time_of(newest))
}

pub(super) const NEVER: Answer = Ok(PartitionRange::NeverHadAnEvent);

/// The words for a first question without a useful answer.
fn no_start(number: i64, why: &str) -> String {
    format!(
        "the read could not start at the sequence number {number}, since the hub did not say how far the partition goes: {why}"
    )
}

/// The same for the second question.
fn no_first(number: i64, first: i64, why: &str) -> String {
    format!(
        "the read could not start at the sequence number {number}, since the hub did not say whether events are missing before the first one, which has \
         the number {first}: {why}"
    )
}

// The first question.

#[tokio::test(start_paused = true)]
async fn the_hub_is_opened_once_it_has_said_how_far_it_goes() {
    let mut stage = Stage::new(3, 0, 4);
    stage.hub.answers_no_question();
    assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, "");
    assert_eq!((stage.hub.questions(), stage.hub.openings()), (1, 0));
    stage.hub.answers_questions();
    assert_eq!(stage.now().await, "3 4 ");
    assert_eq!((stage.hub.questions(), stage.places()), (1, vec![3]));
}

#[tokio::test(start_paused = true)]
async fn the_first_question_is_asked_again_after_a_second() {
    let mut stage = Stage::new(3, 0, 4);
    stage.says([Err(NoRange::TooBusy), Err(NoRange::NoConnection)]);
    assert_eq!(stage.waits(2 * SECOND - SECOND / 2).await, "");
    assert_eq!((stage.hub.questions(), stage.hub.openings()), (2, 0));
    assert_eq!(stage.waits(SECOND).await, "3 4 ");
    assert_eq!(stage.hub.questions(), 3);
}

/// The limit for all tries to open the hub begins with the first opening.
#[tokio::test(start_paused = true)]
async fn the_first_question_takes_nothing_from_the_limit() {
    let limit = 5 * SECOND;
    let mut stage = Stage::with_limit(3, 0, 4, Some(limit));
    stage.hub.answers_no_question();
    stage.hub.answers_no_opening();
    assert_eq!(stage.waits(8 * SECOND).await, "");
    stage.hub.answers_questions();
    assert_eq!(stage.waits(limit - SECOND).await, "");
    assert_eq!(stage.hub.openings(), 1);
    let words = stage.waits(SECOND).await;
    assert!(
        words.starts_with("the hub could not be opened: "),
        "{words}"
    );
}

/// The error names what came of the last try that is over. Nothing was opened.
#[tokio::test(start_paused = true)]
async fn without_a_useful_first_answer_the_read_ends() {
    for (answers, silent_from, why) in [
        (
            vec![Err(NoRange::TooBusy); 10],
            false,
            "the hub is too busy",
        ),
        (
            [
                vec![Err(NoRange::TooBusy); 9],
                vec![Err(NoRange::BrokenOff)],
            ]
            .concat(),
            false,
            "the connection broke off before the answer was whole",
        ),
        (vec![], true, "no answer came in time"),
    ] {
        let mut stage = Stage::new(3, 0, 4);
        stage.says(answers);
        if silent_from {
            stage.hub.answers_no_question();
        }
        assert_eq!(stage.waits(ANSWER_TIME - SECOND / 2).await, "");
        assert_eq!(stage.waits(SECOND).await, no_start(3, why));
        assert_eq!(
            (stage.hub.openings(), stage.hub.questions_under_way()),
            (0, 0)
        );
    }
}

#[tokio::test(start_paused = true)]
async fn a_failure_that_no_try_can_help_ends_the_start_at_once() {
    for (answer, why) in [
        (REFUSED, "the hub refused the right to ask, or the token"),
        (Err(NoRange::NoToken), "the credential gave no token"),
        (Err(NoRange::OutOfMemory), "memory ran out"),
    ] {
        let mut stage = Stage::new(3, 0, 4);
        stage.says([answer.clone()]);
        assert_eq!(stage.now().await, no_start(3, why));
        assert_eq!((stage.hub.questions(), stage.hub.openings()), (1, 0));

        let mut stage = Stage::new(5, 0, 4);
        assert_eq!(stage.now().await, "");
        stage.says([answer]);
        gets(&stage.hub, [6]);
        assert_eq!(stage.now().await, no_first(5, 6, why));
        assert_eq!((stage.hub.questions(), stage.hub.still_open()), (2, 0));
    }
}

/// It is the program's own, so it comes as it is.
#[tokio::test(start_paused = true)]
async fn a_panic_of_the_strategy_at_either_question_ends_the_read() {
    for is_first in [true, false] {
        let mut stage = Stage::new(5, 0, 4);
        if !is_first {
            assert_eq!(stage.now().await, "");
        }
        stage.says([Err(a_panic().0)]);
        gets(&stage.hub, [6]);
        assert_eq!(
            stage.now().await,
            "the program's own retry strategy panicked"
        );
        assert!(!stage.read.holds_messages());
    }
}

/// An answer had named 6, and the receiver has gone past it. So that it has gone is settled before the second question, and a new read may not learn of it (decision 0200, point 5).
#[tokio::test(start_paused = true)]
async fn a_loss_that_an_earlier_answer_shows_comes_before_a_panic() {
    const PANIC: &str = "the program's own retry strategy panicked";
    let lost = format!("start-unavailable[-..7] {PANIC}");
    let without_a_place = format!("start-unavailable[-..-] {PANIC}");
    for at_a_number in [true, false] {
        // The hub had events up to this one. It has removed those from 5 on.
        let begins = |newest| {
            let oldest = if newest < 5 { 0 } else { newest + 1 };
            if at_a_number {
                Stage::new(5, oldest, newest)
            } else {
                Stage::at_a_time(5, oldest, newest)
            }
        };
        // The strategy panics as it hears of 7.
        for (named, seven, expected) in [
            (6, message(7), &*lost),
            (6, without_an_offset(7), &lost),
            (4, message(7), PANIC),
            // At a time, nobody can say then that 7 is the first event.
            (
                6,
                without(b"x-opt-enqueued-time", 7),
                if at_a_number { &without_a_place } else { PANIC },
            ),
        ] {
            let mut stage = begins(named);
            stage.says([names(0, named)]);
            assert_eq!(stage.now().await, "");
            stage.strategy.panics_in(Call::Ended);
            stage.hub.gets(7, seven);
            assert_eq!(stage.now().await, expected, "{at_a_number}, {named}");
        }
        // It panics over the question that 7 waits for. The answer before that was too old, and showed 6.
        for (named, expected) in [(6, &*lost), (4, PANIC)] {
            let mut stage = begins(4);
            assert_eq!(stage.now().await, "");
            stage.says([names(0, named), Err(a_panic().0)]);
            gets(&stage.hub, [7]);
            assert_eq!(stage.waits(SECOND * 2).await, expected, "{at_a_number}");
        }
    }
}

/// It comes before every other failure of that question too.
#[tokio::test(start_paused = true)]
async fn a_loss_that_an_earlier_answer_shows_comes_before_each_failure() {
    for (why, words) in [
        (NoRange::OutOfMemory, "memory ran out"),
        (NoRange::RightRefused, "refused"),
    ] {
        for (named, lost) in [(6, "start-unavailable[-..7] "), (4, "")] {
            let mut stage = Stage::new(5, 0, 4);
            assert_eq!(stage.now().await, "");
            stage.says([names(0, named), Err(why.clone())]);
            gets(&stage.hub, [7]);
            let given = stage.waits(SECOND * 2).await;
            let rest = given.strip_prefix(lost);
            let is_expected =
                |rest: &str| rest.starts_with(&no_first(5, 7, "")) && rest.contains(words);
            assert!(rest.is_some_and(is_expected), "{named}: {given}");
        }
    }
}

// The second question.

/// It takes the wait of each call, and asks once.
#[tokio::test(start_paused = true)]
async fn the_first_event_waits_for_the_second_answer_over_several_calls() {
    let mut stage = Stage::new(5, 0, 4);
    assert_eq!(stage.now().await, "");
    stage.hub.answers_no_question();
    gets(&stage.hub, [7, 8]);
    for _ in 0..9 {
        assert_eq!(stage.waits(SECOND).await, "");
    }
    assert_eq!(stage.hub.questions(), 2);
    stage.hub.answers_questions();
    assert_eq!(stage.now().await, "7 8 ");
    assert_eq!(stage.hub.questions(), 2);
}

/// An answer that doesn't reach the event is older than that one. So is one that names less than an earlier answer.
#[tokio::test(start_paused = true)]
async fn an_answer_that_is_too_old_is_none() {
    for (first, too_old) in [
        (names(0, 4), names(0, 4)),
        (names(0, 4), NEVER),
        // The hub had named 9 already.
        (names(0, 9), names(0, 8)),
    ] {
        let mut stage = Stage::new(5, 0, 4);
        gets(&stage.hub, [7]);
        stage.says([first, too_old]);
        assert_eq!(stage.waits(SECOND / 2).await, "");
        stage.says([names(0, 9)]);
        assert_eq!(stage.waits(SECOND).await, "7 ");
        assert_eq!(stage.hub.questions(), 3);
    }
}

#[tokio::test(start_paused = true)]
async fn without_a_useful_second_answer_the_event_does_not_come() {
    for (last, why) in [
        (names(0, 6), "its last answer was too old"),
        (Err(NoRange::TooBusy), "the hub is too busy"),
    ] {
        let mut stage = Stage::new(5, 0, 4);
        assert_eq!(stage.now().await, "");
        let before = [Err(NoRange::BrokenOff), names(0, 6)];
        stage.says(before.into_iter().cycle().take(9).chain([last]));
        gets(&stage.hub, [7]);
        assert_eq!(stage.waits(ANSWER_TIME - SECOND / 2).await, "");
        // The hub had named 6, and that one has gone.
        let expected = format!("start-unavailable[-..7] {}", no_first(5, 7, why));
        assert_eq!(stage.waits(SECOND).await, expected);
        assert!(!stage.read.holds_messages());
    }
}

/// The hub had 6, and that didn't come, although the hub's oldest number is below the start in each answer.
#[tokio::test(start_paused = true)]
async fn an_answer_that_is_too_old_still_shows_a_loss() {
    let mut stage = Stage::new(5, 0, 4);
    assert_eq!(stage.now().await, "");
    stage.says([names(0, 6), names(0, 9)]);
    gets(&stage.hub, [7]);
    assert_eq!(stage.waits(2 * SECOND).await, "start-unavailable[-..7] 7 ");
}

/// The first answer named 5. The event 3 came after it, and 5 didn't.
#[tokio::test(start_paused = true)]
async fn what_the_answers_have_named_counts_at_the_next_jump() {
    let mut stage = Stage::new(3, 0, 3);
    gets(&stage.hub, [8]);
    stage.says([names(0, 5), names(0, 8)]);
    assert_eq!(stage.now().await, "3 live-position-missing[3..8] 8 ");
}

// Before the first event.

/// Also if it can't be read, or has another offset.
#[tokio::test(start_paused = true)]
async fn the_newest_event_from_before_is_passed_over() {
    for own in [
        message(4),
        unreadable(4),
        message_with(4, time_of(4), "other"),
    ] {
        let mut stage = Stage::new(7, 0, 4);
        stage.hub.holds_another(4, own);
        assert_eq!(stage.now().await, "");
        // They are from before the start as well.
        gets(&stage.hub, [5, 6]);
        assert_eq!(stage.now().await, "");
        gets(&stage.hub, [7, 8]);
        assert_eq!(stage.now().await, "7 8 ");
        assert_eq!((stage.places(), stage.hub.questions()), (vec![4], 1));
    }
}

/// Otherwise the first event would have the time of one that the program never sees.
#[tokio::test(start_paused = true)]
async fn an_event_that_is_passed_over_does_not_count_for_the_merge_time() {
    let mut stage = Stage::new(5, 0, 3);
    assert_eq!(stage.now().await, "");
    assert_eq!(stage.places(), [3]);
    let late = time_of(1_000);
    stage.hub.gets(4, message_with(4, late, "4"));
    gets(&stage.hub, [5]);
    let Some(Some(Ok(Item::Events(events)))) = call(&mut stage.read) else {
        panic!("no event has come");
    };
    let times: Vec<_> = events
        .events()
        .map(|event| event.merge_time().unix_milliseconds())
        .collect();
    assert_eq!(times, [time_of(5)]);
}

/// A hub that gives it and breaks each time would be tried for ever, if that counted.
#[tokio::test(start_paused = true)]
async fn an_event_that_is_passed_over_does_not_repair_the_connection() {
    let mut stage = Stage::new(7, 0, 4);
    for _ in 0..3 {
        assert_eq!(stage.now().await, "");
        stage.breaks();
    }
    assert_eq!(stage.now().await, "");
    assert_eq!(stage.places(), [4; 4]);
    let heard = stage.strategy.heard();
    assert!(heard.contains("?3"), "{heard}");
    assert!(!heard.contains("Answered"), "{heard}");
}

#[tokio::test(start_paused = true)]
async fn another_event_under_the_newest_number_ends_the_read() {
    let mut stage = Stage::new(7, 0, 4);
    stage.hub.holds_another(4, message_with(4, 77, "secret"));
    stage.says([names(0, 4)]);
    let words = stage.now().await;
    let expected = "position-mismatch[-..-] the hub holds another event under the sequence number 4 than before: it was enqueued at ";
    assert!(words.starts_with(expected), "{words}");
}

/// Also the newest one, if it has its time. They come in one go with the first event of the read, and that one comes out.
#[tokio::test(start_paused = true)]
async fn events_from_before_the_start_that_cannot_be_used_are_passed_over() {
    let limit = 5 * SECOND;
    let mut stage = Stage::with_limit(7, 0, 4, Some(limit));
    stage.hub.holds_another(4, without_an_offset(4));
    assert_eq!(stage.now().await, "");
    stage.hub.falls_silent();
    stage.breaks();
    for number in [5, 6] {
        stage.hub.gets(number, without_an_offset(number));
    }
    gets(&stage.hub, [7]);
    assert_eq!(stage.now().await, "7 ");
    // They have repaired nothing: up to the event 7, the break counts as a failed try.
    let heard = stage.strategy.heard();
    let before_the_repair = heard.split("Answered").next().unwrap();
    assert!(before_the_repair.contains("?1"), "{heard}");
    assert_eq!((stage.places(), stage.hub.questions()), (vec![4, 4], 1));
}

/// The hub is another one, and the error can't name the offset of its event. If that event's time can't be used, nobody can tell, and its own fault is all that is said.
#[tokio::test(start_paused = true)]
async fn another_newest_event_without_a_usable_offset_ends_the_read() {
    for (event, expected) in [
        (
            without_an_offset(4),
            "position-mismatch[-..-] the hub holds another event under the sequence number 4 than before, and its offset can't be used: it was enqueued at ",
        ),
        (
            without(b"x-opt-enqueued-time", 4),
            "a message has no usable enqueued time",
        ),
    ] {
        let mut stage = Stage::new(7, 0, 4);
        stage.hub.holds_another(4, event);
        // By this answer, that event had another time.
        stage.says([range(0, 4)]);
        let words = stage.now().await;
        assert!(words.starts_with(expected), "{words}");
    }
}

/// The time for all tries stands still behind such an event too.
#[tokio::test(start_paused = true)]
async fn an_unusable_event_that_is_passed_over_ends_a_look() {
    let limit = 5 * SECOND;
    let mut stage = Stage::with_limit(9, 0, 4, Some(limit));
    stage.hub.holds_another(4, without_an_offset(4));
    assert_eq!(stage.now().await, "");
    stage.hub.removes_up_to(3);
    stage.says([names(0, 9)]);
    assert_eq!(stage.waits(SILENCE + 2 * limit).await, "");
    stage.breaks();
    assert_eq!(stage.now().await, "");
    assert_eq!(stage.places(), [4, 4, 4]);
}

#[tokio::test(start_paused = true)]
async fn an_unusable_event_whose_number_does_not_rise_ends_the_read() {
    let mut stage = Stage::new(9, 0, 4);
    assert_eq!(stage.now().await, "");
    gets(&stage.hub, [6]);
    assert_eq!(stage.now().await, "");
    stage.hub.finds_again(5, without_an_offset(5));
    let words = stage.now().await;
    assert_eq!(words, "a message does not come after the one before it");
}

#[tokio::test(start_paused = true)]
async fn an_event_whose_number_does_not_rise_ends_the_read() {
    let mut stage = Stage::new(9, 0, 4);
    assert_eq!(stage.now().await, "");
    gets(&stage.hub, [6]);
    assert_eq!(stage.now().await, "");
    stage.hub.finds_again(5, message(5));
    let words = stage.now().await;
    assert_eq!(words, "a message does not come after the one before it");
    assert_eq!(stage.hub.still_open(), 0);
}

/// After a break it is no fault: the hub gives them again.
#[tokio::test(start_paused = true)]
async fn after_a_break_the_start_is_made_again() {
    for (number, place) in [(9, 4), (3, 3)] {
        let mut stage = Stage::new(number, 5, 4);
        assert_eq!(stage.now().await, "");
        if number == 9 {
            gets(&stage.hub, [5, 6]);
            assert_eq!(stage.now().await, "");
        }
        stage.breaks();
        assert_eq!(stage.now().await, "");
        assert_eq!(stage.places(), [place, place]);
        gets(&stage.hub, [12]);
        assert_eq!(stage.now().await, first_after_the_loss(number));
        assert_eq!(stage.hub.questions(), 2);
    }
}

/// At 3, the hub had named 4, which has gone. At 9, it holds events from before the start, so 9 was in a hole.
fn first_after_the_loss(number: i64) -> &'static str {
    if number == 3 {
        "start-unavailable[-..12] 12 "
    } else {
        "12 "
    }
}

/// The event is there, and the link breaks while the hub is asked. It comes with its item all the same, and once.
#[tokio::test(start_paused = true)]
async fn a_break_behind_the_first_event_does_not_take_it_away() {
    let mut stage = Stage::new(5, 0, 4);
    assert_eq!(stage.now().await, "");
    stage.hub.answers_no_question();
    stage.all_go_up_to(6);
    gets(&stage.hub, [7]);
    assert_eq!(stage.now().await, "");
    stage.breaks();
    assert_eq!(stage.waits(SECOND).await, "");
    stage.hub.answers_questions();
    assert_eq!(stage.now().await, "start-unavailable[-..7] 7 ");
    gets(&stage.hub, [8]);
    assert_eq!(stage.now().await, "8 ");
    assert_eq!(stage.places(), [4, 7]);
}

#[tokio::test(start_paused = true)]
async fn a_refused_place_ends_the_read() {
    for number in [3, 9] {
        let mut stage = Stage::new(number, 0, 4);
        let refused = (EndingKind::PlaceRefused, Step::OpeningTheReceiver, None);
        stage.hub.fails_openings([refused]);
        let words = stage.now().await;
        assert!(words.starts_with("no receiver opened: "), "{words}");
        assert_eq!(stage.hub.openings(), 1);
    }
}

/// The gap item of the start is due before the error of the first event. If that event has the number itself, nothing is asked.
#[tokio::test(start_paused = true)]
async fn an_event_that_cannot_be_used_waits_for_the_answer_too() {
    for (number, item, questions) in [(5, "start-unavailable[-..7] ", 2), (7, "", 1)] {
        let mut stage = Stage::new(number, 0, 4);
        assert_eq!(stage.now().await, "");
        stage.hub.removes_up_to(4);
        stage.hub.gets(7, without_an_offset(7));
        let words = stage.now().await;
        let error = words.strip_prefix(item).unwrap();
        assert!(!error.is_empty() && !error.contains('['), "{words}");
        assert_eq!(stage.hub.questions(), questions);
    }
}

// A silence.

/// A later event is no reason to doubt the hub, so it is opened at the place of the start again.
#[tokio::test(start_paused = true)]
async fn a_stalled_link_mends_at_the_place_of_the_start() {
    for (number, place, questions) in [(5, 4, 2), (3, 3, 3)] {
        let mut stage = Stage::new(number, 5, 4);
        assert_eq!(stage.now().await, "");
        stage.hub.falls_silent();
        gets(&stage.hub, [5]);
        assert_eq!(stage.waits(SILENCE - SECOND).await, "");
        // At 3, the hub had 4, and that has gone.
        let came = if number == 3 {
            "start-unavailable[-..5] 5 "
        } else {
            "5 "
        };
        assert_eq!(stage.waits(SECOND).await, came);
        assert_eq!(
            (stage.places(), stage.hub.questions()),
            (vec![place, place], questions)
        );
    }
}

/// The item stands for all up to the next event, whatever its number, and also behind a break. So the hub is asked nothing more for that one.
#[tokio::test(start_paused = true)]
async fn if_all_has_gone_an_item_says_so_and_covers_the_first_event() {
    for (number, breaks) in [(3, false), (3, true), (6, false), (6, true)] {
        let mut stage = Stage::new(number, 5, 4);
        assert_eq!(stage.now().await, "");
        stage.all_go_up_to(8);
        assert_eq!(stage.waits(LOOK - SECOND).await, "");
        assert_eq!(stage.waits(SECOND).await, "start-unavailable[-..-] ");
        // The hub names the same event as before, so nothing is opened for that.
        let openings = stage.hub.openings();
        assert_eq!(stage.waits(3 * SILENCE).await, "");
        assert_eq!(stage.hub.openings(), openings);
        // It names another one, and that has gone too. The item is out already.
        stage.all_go_up_to(9);
        assert_eq!(stage.waits(2 * LOOK).await, "");
        assert_eq!(stage.hub.openings(), openings + 1);
        if breaks {
            stage.breaks();
        }
        let questions = stage.hub.questions();
        gets(&stage.hub, [12]);
        assert_eq!(stage.now().await, "12 ");
        assert_eq!(stage.hub.questions(), questions);
        // It covers nothing behind that one.
        stage.all_go_up_to(14);
        gets(&stage.hub, [15]);
        assert_eq!(stage.now().await, "live-position-missing[12..15] 15 ");
    }
}

/// The error for it comes alone: the item has said already what is missing.
#[tokio::test(start_paused = true)]
async fn an_item_covers_an_event_that_cannot_be_used() {
    let mut stage = Stage::new(3, 5, 4);
    assert_eq!(stage.waits(LOOK).await, "start-unavailable[-..-] ");
    let questions = stage.hub.questions();
    stage.hub.gets(7, without_an_offset(7));
    let words = stage.now().await;
    assert!(!words.is_empty() && !words.contains('['), "{words}");
    assert_eq!(stage.hub.questions(), questions);
}

/// Nothing from the start on has come, so nothing can be missing.
#[tokio::test(start_paused = true)]
async fn before_the_hub_has_come_to_the_start_a_silence_means_nothing() {
    for (oldest, newest) in [(0, 4), (5, 4), (0, -1)] {
        let mut stage = Stage::new(9, oldest, newest);
        assert_eq!(stage.waits(3 * SILENCE + SECOND).await, "");
        assert_eq!((stage.hub.openings(), stage.hub.questions()), (1, 4));
        // The hub gets events that lie before the start, and they go.
        stage.all_go_up_to(7);
        stage.breaks();
        assert_eq!(stage.waits(3 * SILENCE + SECOND).await, "");
        assert_eq!((stage.hub.openings(), stage.hub.questions()), (2, 7));
    }
}

/// A new receiver brings a later event. An answer of the silence had named 6, so that one was there.
#[tokio::test(start_paused = true)]
async fn what_a_silence_has_named_counts_for_the_first_event() {
    let mut stage = Stage::new(5, 0, 4);
    assert_eq!(stage.now().await, "");
    stage.says([names(0, 6)]);
    assert_eq!(stage.waits(SILENCE).await, "");
    assert_eq!(stage.hub.openings(), 2);
    stage.says([names(0, 9)]);
    gets(&stage.hub, [9]);
    assert_eq!(stage.now().await, "start-unavailable[-..9] 9 ");
}

/// The first answer names 0, which is before the start, and 8. Before an event comes, a silence names 12. If 0 had kept its place, 12 would push out 8.
#[tokio::test(start_paused = true)]
async fn an_event_from_before_the_start_takes_no_place_at_a_silence_either() {
    let mut stage = Stage::new(5, 6, 5);
    stage.says([names(0, 8)]);
    assert_eq!(stage.now().await, "");
    stage.says([names(0, 12)]);
    assert_eq!(stage.waits(SILENCE).await, "");
    stage.says([names(0, 12), names(0, 12)]);
    gets(&stage.hub, [7, 10]);
    // 5 and 6 can be holes, since the hub still has 0.
    let expected = "7 live-position-missing[7..10] 10 ";
    assert_eq!(stage.now().await, expected);
}

/// Something came from the receiver as the hub was asked. The answer still counts.
#[tokio::test(start_paused = true)]
async fn an_answer_beside_the_first_event_counts() {
    let mut stage = Stage::new(5, 0, 4);
    assert_eq!(stage.now().await, "");
    stage.hub.answers_no_question();
    assert_eq!(stage.waits(SILENCE).await, "");
    stage.says([names(0, 6), names(0, 9)]);
    stage.hub.answers_questions();
    gets(&stage.hub, [9]);
    assert_eq!(stage.now().await, "start-unavailable[-..9] 9 ");
}

// The hub names less than when the reader looked, or something else.

#[tokio::test(start_paused = true)]
async fn another_time_under_the_newest_number_ends_the_read() {
    for number in [3, 4, 9] {
        let mut stage = Stage::new(number, 5, 4);
        assert_eq!(stage.now().await, "");
        stage.says([range(0, 4)]);
        let words = stage.waits(SILENCE).await;
        let expected = "position-mismatch[-..-] the hub holds another event under the sequence number 4 than before: it was enqueued at ";
        assert!(words.starts_with(expected), "{words}");
        assert_eq!(stage.hub.openings(), 1);
    }
}

/// The answer was old. At a start before the newest event, the hub is opened there again behind that.
#[tokio::test(start_paused = true)]
async fn if_the_newest_event_is_still_there_the_read_goes_on() {
    for (number, places, came) in [
        (3, vec![3, 4, 3], "3 4 5 "),
        (4, vec![4, 4], "4 5 "),
        (9, vec![4, 4], ""),
    ] {
        for less in [names(0, 2), NEVER] {
            let mut stage = Stage::new(number, 5, 4);
            assert_eq!(stage.now().await, "");
            // The receiver has stalled, so it misses them.
            stage.hub.falls_silent();
            for event in [3, 4] {
                stage.hub.finds_again(event, message(event));
            }
            // It comes in one go with the event 4. At a start at 3, it must not come out before that one.
            gets(&stage.hub, [5]);
            stage.says([less]);
            assert_eq!(stage.waits(SILENCE).await, came);
            assert_eq!(stage.places(), places);
            assert_eq!(stage.waits(LOOK).await, "");
        }
    }
}

/// The hub has begun again, and has an event of its own under that number, or hasn't come to it yet.
#[tokio::test(start_paused = true)]
async fn a_hub_that_has_begun_again_is_noticed() {
    for number in [3, 4, 9] {
        let mut stage = Stage::new(number, 5, 4);
        assert_eq!(stage.now().await, "");
        stage.hub.falls_silent();
        stage.hub.begins_anew();
        gets(&stage.hub, [0, 1]);
        let words = stage.waits(SILENCE).await;
        let expected = format!(
            "position-mismatch[-..-] the hub has another history than before: its newest event was the one with the sequence number 4, enqueued at {}, \
             and now it is the one with the number 1, enqueued at {}",
            position(4).enqueued_time,
            position(1).enqueued_time
        );
        assert_eq!(words, expected);
        assert_eq!(stage.places().last(), Some(&4));

        let mut stage = Stage::new(number, 5, 4);
        assert_eq!(stage.now().await, "");
        stage.hub.falls_silent();
        stage.hub.begins_anew();
        let words = stage.waits(SILENCE).await;
        assert!(words.ends_with(", and now it has never had one"), "{words}");

        // By the time of the look, it has come to that number.
        let mut stage = Stage::new(number, 5, 4);
        assert_eq!(stage.now().await, "");
        stage.hub.falls_silent();
        stage.hub.begins_anew();
        stage.hub.gets(4, message_with(4, 77, "secret"));
        stage.says([names(0, 2)]);
        let words = stage.waits(SILENCE).await;
        let expected = "position-mismatch[-..-] the hub holds another event under the sequence number 4 than before: it was enqueued at ";
        assert!(words.starts_with(expected), "{words}");
    }
}

/// The newest event from before has gone, and nobody can tell whether it is the same hub.
#[tokio::test(start_paused = true)]
async fn if_a_later_event_comes_in_its_place_the_start_is_made_again() {
    let mut stage = Stage::new(3, 5, 4);
    assert_eq!(stage.now().await, "");
    stage.hub.falls_silent();
    gets(&stage.hub, [6]);
    stage.says([names(0, 2)]);
    assert_eq!(stage.waits(SILENCE).await, "start-unavailable[-..6] 6 ");
    assert_eq!(stage.places(), [3, 4, 3]);
}

/// Only a refused place shows that. Another ending is what it is.
#[tokio::test(start_paused = true)]
async fn another_ending_at_the_newest_event_does_not_say_that_the_hub_has_gone_back() {
    let mut stage = Stage::new(3, 5, 4);
    assert_eq!(stage.now().await, "");
    stage.says([names(0, 2)]);
    let taken = (EndingKind::TakenOver, Step::OpeningTheReceiver, None);
    stage.hub.fails_openings([taken]);
    let words = stage.waits(SILENCE).await;
    assert!(words.starts_with("no receiver opened: "), "{words}");
    assert_eq!(stage.places(), [3, 4]);
}

/// Each try looks there again until something settles it. At the start itself, another hub could give the events 3 and 4 of its own without a sign.
#[tokio::test(start_paused = true)]
async fn a_failed_try_leaves_the_doubt() {
    for breaks in [false, true] {
        let mut stage = Stage::new(3, 5, 4);
        assert_eq!(stage.now().await, "");
        stage.strategy.heard();
        stage.hub.falls_silent();
        stage.hub.begins_anew();
        gets(&stage.hub, [0, 1, 2]);
        if breaks {
            let busy = (EndingKind::ConnectionFailed, Step::OpeningTheReceiver, None);
            stage.hub.fails_openings([busy, busy]);
        } else {
            // By the time of the look, the hub has come past that number and has removed it.
            stage.says([names(0, 2)]);
            gets(&stage.hub, [3, 4]);
            stage.hub.removes_up_to(4);
        }
        let words = stage.waits(SILENCE + 2 * ANSWER_TIME + SECOND).await;
        if breaks {
            assert!(
                words.contains("now it is the one with the number 2"),
                "{words}"
            );
            assert_eq!(stage.places(), [3, 4, 4, 4]);
            continue;
        }
        assert_eq!((&*words, stage.places()), ("", vec![3, 4, 4, 4]));
        assert!(stage.strategy.heard().contains("?2NoAnswer"));
        // The hub was asked for that once.
        assert_eq!(stage.hub.questions(), 2);
        // A later event settles it as far as anything can, and the start is made again.
        gets(&stage.hub, [6]);
        assert_eq!(stage.now().await, "start-unavailable[-..6] 6 ");
        assert_eq!(stage.places(), [3, 4, 4, 4, 3]);
    }
}

/// The hub was made again. Whatever has failed before, the look at its old newest event finds that out.
#[tokio::test(start_paused = true)]
async fn behind_a_failed_try_another_hub_is_still_noticed() {
    for has_come_so_far in [false, true] {
        for an_opening_fails in [false, true] {
            let mut stage = Stage::new(3, 5, 4);
            assert_eq!(stage.now().await, "");
            stage.says([names(0, 2)]);
            if an_opening_fails {
                let busy = (EndingKind::ConnectionFailed, Step::OpeningTheReceiver, None);
                stage.hub.fails_openings([busy]);
            } else {
                // The new receiver brings nothing, and stalls.
                assert_eq!(stage.waits(SILENCE + SECOND).await, "");
                assert_eq!(stage.places(), [3, 4]);
            }
            stage.hub.falls_silent();
            stage.hub.begins_anew();
            // At the start itself, the read would take 3 for the event that it was to begin with.
            if has_come_so_far {
                gets(&stage.hub, 0..=3);
                stage.hub.gets(4, message_with(4, 77, "secret"));
            } else {
                gets(&stage.hub, 0..=3);
            }
            let words = stage.waits(SILENCE + ANSWER_TIME).await;
            let expected = if has_come_so_far {
                "position-mismatch[-..-] the hub holds another event under the sequence number 4 than before: "
            } else {
                "position-mismatch[-..-] the hub has another history than before: "
            };
            assert!(words.starts_with(expected), "{words}");
            assert_eq!(stage.places(), [3, 4, 4]);
        }
    }
}

/// The link is there and breaks in the look. That is a failed try as well.
#[tokio::test(start_paused = true)]
async fn a_break_leaves_the_doubt() {
    let mut stage = Stage::new(3, 5, 4);
    assert_eq!(stage.now().await, "");
    stage.says([names(0, 2)]);
    assert_eq!(stage.waits(SILENCE + SECOND).await, "");
    stage.breaks();
    assert_eq!(stage.waits(ANSWER_TIME + SECOND).await, "");
    assert_eq!(stage.places(), [3, 4, 4, 4]);
}

/// If nothing settles it, the tries come to their end, and so does the read.
#[tokio::test(start_paused = true)]
async fn a_doubt_that_nothing_settles_ends_with_the_tries() {
    let mut stage = Stage::with_limit(3, 5, 4, Some(25 * SECOND));
    assert_eq!(stage.now().await, "");
    stage.says([names(0, 2)]);
    assert_eq!(stage.waits(SILENCE + 24 * SECOND).await, "");
    let words = stage.waits(SECOND).await;
    assert!(
        words.starts_with("the hub could not be opened: "),
        "{words}"
    );
}

/// The item says already that all has gone. So a silent receiver at the newest event from before is no failed try, and the look ends with it. The next
/// receiver begins at the start.
#[tokio::test(start_paused = true)]
async fn under_an_open_item_a_doubt_ends_with_a_silent_receiver() {
    let mut stage = Stage::new(3, 5, 4);
    assert_eq!(stage.waits(LOOK).await, "start-unavailable[-..-] ");
    stage.says([names(0, 2)]);
    assert_eq!(stage.waits(SILENCE).await, "");
    assert_eq!(stage.places(), [3, 3, 4]);
    stage.strategy.heard();
    assert_eq!(stage.waits(ANSWER_TIME).await, "");
    assert!(!stage.strategy.heard().contains("NoAnswer"));
    stage.breaks();
    assert_eq!(stage.now().await, "");
    assert_eq!(stage.places(), [3, 3, 4, 3]);
    gets(&stage.hub, [7]);
    assert_eq!(stage.now().await, "7 ");
}

/// Then nothing has been looked at yet.
#[tokio::test(start_paused = true)]
async fn under_an_open_item_a_doubt_stays_if_the_opening_fails_or_the_link_breaks() {
    for an_opening_fails in [false, true] {
        let mut stage = Stage::new(3, 5, 4);
        assert_eq!(stage.waits(LOOK).await, "start-unavailable[-..-] ");
        stage.says([names(0, 2)]);
        if an_opening_fails {
            let busy = (EndingKind::ConnectionFailed, Step::OpeningTheReceiver, None);
            stage.hub.fails_openings([busy]);
        }
        assert_eq!(stage.waits(SILENCE + SECOND).await, "");
        if !an_opening_fails {
            stage.breaks();
            assert_eq!(stage.now().await, "");
        }
        assert_eq!(stage.places(), [3, 3, 4, 4]);
        // It is still a look, and leads back to the start.
        gets(&stage.hub, [7]);
        assert_eq!(stage.now().await, "7 ");
        assert_eq!(stage.places(), [3, 3, 4, 4, 3]);
    }
}

/// The receiver began at the newest event from before. So one that can't be used says nothing of what lies before it.
#[tokio::test(start_paused = true)]
async fn during_a_doubt_an_event_that_cannot_be_used_asks_nothing() {
    // That event itself, or one without a number. The hub's oldest number is the start, which doesn't mean that the start has gone.
    for unusable in [without_an_offset(4), without_a_number()] {
        let mut stage = Stage::new(3, 5, 4);
        assert_eq!(stage.now().await, "");
        stage.hub.falls_silent();
        stage.hub.finds_again(3, message(3));
        stage.hub.finds_again(4, unusable);
        stage.says([names(0, 2)]);
        let words = stage.waits(SILENCE).await;
        assert!(!words.is_empty() && !words.contains('['), "{words}");
        assert_eq!((stage.places(), stage.hub.questions()), (vec![3, 4], 2));
    }

    // A later one. The start and what follows it are still there.
    let mut stage = Stage::new(3, 5, 4);
    assert_eq!(stage.now().await, "");
    stage.hub.falls_silent();
    stage.hub.finds_again(3, message(3));
    stage.hub.gets(6, without_an_offset(6));
    stage.says([names(0, 2)]);
    let words = stage.waits(SILENCE).await;
    assert!(words.starts_with("3 "), "{words}");
    assert_eq!(stage.places(), [3, 4, 3]);
}

/// No sound hub does that. It gives a number from before the one that it was asked for.
#[tokio::test(start_paused = true)]
async fn during_a_doubt_an_event_before_the_newest_one_ends_the_read() {
    let mut stage = Stage::new(2, 5, 4);
    assert_eq!(stage.now().await, "");
    stage.says([names(0, 1)]);
    assert_eq!(stage.waits(SILENCE + SECOND).await, "");
    stage.hub.finds_again(3, message(3));
    assert_eq!(stage.now().await, earlier_than(4, position(3)));
}

/// The hub has named a later event, so a new receiver looks for it. It brings one from before the start, and works. From there on, no time runs.
#[tokio::test(start_paused = true)]
async fn an_event_that_is_passed_over_ends_a_look() {
    let limit = 5 * SECOND;
    let mut stage = Stage::with_limit(9, 0, 4, Some(limit));
    assert_eq!(stage.now().await, "");
    stage.says([names(0, 9)]);
    assert_eq!(stage.waits(SILENCE + 2 * limit).await, "");
    stage.breaks();
    assert_eq!(stage.now().await, "");
    assert_eq!(stage.places(), [4, 4, 4]);
}

/// What comes out if the hub had the event with the number `before`, and now gives this earlier one.
pub(super) fn earlier_than(before: i64, now: EventPosition) -> String {
    format!(
        "position-mismatch[-..-] the hub has another history than before: it had the event with the sequence number {before}, enqueued at {}, and now gives the one \
         with the number {}, enqueued at {}",
        position(before).enqueued_time,
        now.sequence_number,
        now.enqueued_time
    )
}

/// The hub's name for the number is another one, so the reader finds none.
fn without_a_number() -> Vec<u8> {
    without(b"x-opt-sequence-number", 4)
}

/// The event with this number, without the value that has this name.
pub(super) fn without<const LENGTH: usize>(name: &[u8; LENGTH], number: i64) -> Vec<u8> {
    let mut message = message(number);
    let at = message.array_windows().position(|it| it == name);
    message[at.unwrap()] = b'y';
    message
}

pub(super) fn position(number: i64) -> EventPosition {
    crate::live::reader::event_of(&message(number))
        .unwrap()
        .position
}
