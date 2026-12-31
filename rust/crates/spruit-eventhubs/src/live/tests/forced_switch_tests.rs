//! A read of the hub that decides a switch after a stall of Capture (decision 0187): when it asks, what an answer means there, and when two receivers have
//! brought nothing.

use std::pin::pin;
use std::sync::Arc;
use std::time::Duration;

use tokio::time::{self, Instant, timeout_at};

use super::live_read_tests::gets;
use super::messages::{message, message_with, time_of};
use super::silence_tests::{names, written};
use super::stand_in::questions::range_at;
use super::stand_in::{HandsOver, StandIn};
use super::strategies::{Call, Noting, asking, silence};
use crate::live::hub::{EndingKind, Step};
use crate::live::hub_question::NoRange;
use crate::live::hub_tries::HubAccess;
use crate::live::live_read::LiveRead;
use crate::live::reader::event_of;
use crate::live::steps::LiveStart;
use crate::partition::resume::Side;
use crate::question::PartitionRange;

const ANSWER_TIME: Duration = Duration::from_secs(10);
const SILENCE: Duration = Duration::from_secs(60);
const SECOND: Duration = Duration::from_secs(1);

/// The files end with the event 3.
struct Stage {
    hub: StandIn,
    read: LiveRead<StandIn>,
    strategy: Arc<Noting>,
}

/// How far the read has come.
#[derive(Debug, PartialEq, Eq)]
enum Now {
    Waits,
    BothWereSilent,
    /// The hub's first event has come, or the read has ended.
    IsSettled,
}

impl Stage {
    fn new(answer_time: Duration, limit: Option<Duration>) -> Self {
        let hub = StandIn::new(HandsOver::All, 10);
        let strategy = Noting::waiting([]);
        let access = HubAccess {
            silence: silence(SILENCE),
            ..asking(Arc::clone(&strategy), limit)
        };
        let start = LiveStart::Event {
            event: event_of(&message(3)).unwrap(),
            side: Side::After { merge_time: None },
        };
        let mut read = LiveRead::new(hub.clone(), start, 10, answer_time, access);
        read.decides_a_switch();
        Self {
            hub,
            read,
            strategy,
        }
    }

    /// The hub has had events up to 5 and holds none.
    fn with_nothing_left() -> Self {
        let stage = Self::new(ANSWER_TIME, None);
        stage.loses_all_up_to(5);
        stage
    }

    fn loses_all_up_to(&self, number: i64) {
        gets(&self.hub, [number]);
        self.hub.removes_up_to(number);
    }

    async fn waits(&mut self, time: Duration) -> Now {
        let end = Instant::now() + time;
        match timeout_at(end, self.read.settles_the_switch()).await {
            Err(_) => Now::Waits,
            Ok(()) if self.read.both_were_silent() => Now::BothWereSilent,
            Ok(()) => Now::IsSettled,
        }
    }

    /// What the stream gives once the switch has its outcome.
    async fn gives(&mut self, time: Duration) -> String {
        self.read.has_switched();
        let end = Instant::now() + time;
        let mut words = String::new();
        while let Ok(Some(next)) = timeout_at(end, self.read.next()).await {
            written(&next, &mut words);
        }
        words
    }

    /// Whether it has waited since the last call.
    fn has_waited(&mut self) -> bool {
        let has_waited = self.read.has_waited();
        self.read.files_are_listed();
        has_waited
    }

    /// The openings and the questions so far.
    fn calls(&self) -> (u64, usize) {
        (self.hub.openings(), self.hub.questions())
    }
}

#[tokio::test(start_paused = true)]
async fn the_reference_settles_it() {
    let mut stage = Stage::new(ANSWER_TIME, None);
    gets(&stage.hub, [3, 4]);
    assert_eq!(stage.waits(Duration::ZERO).await, Now::IsSettled);
    assert!(!stage.has_waited());
    assert_eq!(stage.gives(Duration::ZERO).await, "4 ");
}

#[tokio::test(start_paused = true)]
async fn a_later_event_settles_it() {
    let mut stage = Stage::new(ANSWER_TIME, None);
    gets(&stage.hub, [5]);
    assert_eq!(stage.waits(Duration::ZERO).await, Now::IsSettled);
    assert!(!stage.has_waited());
    let given = stage.gives(Duration::ZERO).await;
    assert_eq!(given, "live-position-missing[3..5] 5 ");
}

/// Each receiver has the whole answer time, and the hub is asked once.
#[tokio::test(start_paused = true)]
async fn two_silent_receivers_and_a_later_event_are_a_loss() {
    let mut stage = Stage::with_nothing_left();
    assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, Now::Waits);
    assert_eq!(stage.calls(), (1, 0));
    assert!(!stage.has_waited());
    assert_eq!(stage.waits(SECOND).await, Now::Waits);
    assert_eq!(stage.calls(), (2, 1));
    assert!(stage.has_waited());
    assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, Now::Waits);
    assert_eq!(stage.waits(SECOND).await, Now::BothWereSilent);
    assert_eq!(stage.calls(), (2, 1));
    assert!(stage.has_waited());
    // The second receiver goes on, and the item covers all up to the next event.
    gets(&stage.hub, [9]);
    let given = stage.gives(SECOND).await;
    assert_eq!(given, "live-position-missing[3..-] 9 ");
    assert_eq!(stage.calls(), (2, 1));
}

/// Its try has failed, since it fell silent. Both belong to one request.
#[tokio::test(start_paused = true)]
async fn the_strategy_hears_that_the_first_receiver_failed() {
    let mut stage = Stage::with_nothing_left();
    assert_eq!(stage.waits(ANSWER_TIME).await, Now::Waits);
    assert_eq!(stage.strategy.heard(), "?0 Failed ?1NoAnswer");
    assert_eq!(stage.waits(ANSWER_TIME).await, Now::BothWereSilent);
    assert_eq!(stage.strategy.heard(), "");
}

/// If the answer time is longer than it takes to be repaired, the second receiver belongs to a new request.
#[tokio::test(start_paused = true)]
async fn a_repaired_connection_ends_the_request() {
    let mut stage = Stage::new(40 * SECOND, None);
    stage.loses_all_up_to(5);
    assert_eq!(stage.waits(30 * SECOND).await, Now::Waits);
    assert_eq!(stage.strategy.heard(), "?0 Answered");
    assert_eq!(stage.waits(10 * SECOND).await, Now::Waits);
    assert_eq!((stage.calls(), &*stage.strategy.heard()), ((2, 1), "?0"));
    assert_eq!(stage.waits(30 * SECOND).await, Now::Waits);
    assert_eq!(stage.strategy.heard(), "Answered");
    assert_eq!(stage.waits(10 * SECOND).await, Now::BothWereSilent);
    assert_eq!((stage.calls(), &*stage.strategy.heard()), ((2, 1), ""));
}

/// Such an answer is old, since the hub has had a later event. It confirms no place and opens no receiver, and the hub is asked again after a silence.
#[tokio::test(start_paused = true)]
async fn any_other_answer_shows_nothing() {
    let answers = [
        names(3),
        names(2),
        range_at(0, 3, time_of(3) + 1),
        Ok(PartitionRange::NeverHadAnEvent),
        Err(NoRange::RequestUnknown),
    ];
    for answer in answers {
        let mut stage = Stage::with_nothing_left();
        stage.hub.is_told_to_say([answer.clone()]);
        assert_eq!(stage.waits(ANSWER_TIME).await, Now::Waits, "{answer:?}");
        assert_eq!(stage.calls(), (1, 1), "{answer:?}");
        let almost = SILENCE - SECOND;
        assert_eq!(stage.waits(almost).await, Now::Waits, "{answer:?}");
        assert_eq!(stage.calls(), (1, 1), "{answer:?}");
        assert_eq!(stage.waits(SECOND).await, Now::Waits, "{answer:?}");
        assert_eq!(stage.calls(), (2, 2), "{answer:?}");
    }
}

/// After a break in a live read, the hub would have confirmed the place with this answer, and the step to 5 would be a jump to ask about.
#[tokio::test(start_paused = true)]
async fn an_old_answer_does_not_confirm_the_place() {
    let mut stage = Stage::with_nothing_left();
    stage.hub.is_told_to_say([names(3)]);
    assert_eq!(stage.waits(ANSWER_TIME).await, Now::Waits);
    gets(&stage.hub, [6]);
    assert_eq!(stage.waits(Duration::ZERO).await, Now::IsSettled);
    let given = stage.gives(Duration::ZERO).await;
    assert_eq!(given, "live-position-missing[3..6] 6 ");
    assert_eq!(stage.calls(), (1, 1));
}

/// One that has been silent counts for nothing once the next one has broken.
#[tokio::test(start_paused = true)]
async fn after_a_break_all_begins_anew() {
    for before in [ANSWER_TIME + SECOND, 2 * ANSWER_TIME] {
        let mut stage = Stage::with_nothing_left();
        let was_silent = stage.waits(before).await == Now::BothWereSilent;
        assert_eq!(was_silent, before == 2 * ANSWER_TIME);
        stage.hub.ends(EndingKind::ConnectionFailed, None);
        // The joined read goes on reading while it lists the files.
        let meets = stage.read.meets_the_first_event();
        assert!(time::timeout(SECOND, meets).await.is_err());
        assert!(!stage.read.both_were_silent());
        assert_eq!(stage.calls(), (3, 1));
        assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, Now::Waits);
        assert_eq!(stage.calls(), (4, 2));
        assert_eq!(stage.waits(ANSWER_TIME).await, Now::BothWereSilent);
        assert_eq!(stage.calls(), (4, 2));
    }
}

/// The files are listed once more before the loss is told, and the receiver goes on meanwhile. The hub isn't asked again for that long.
#[tokio::test(start_paused = true)]
async fn what_comes_after_two_silent_receivers_still_counts() {
    for (comes, expected) in [(3, "4 5 "), (4, "live-position-missing[3..4] 4 5 ")] {
        let mut stage = Stage::with_nothing_left();
        assert_eq!(stage.waits(2 * ANSWER_TIME).await, Now::BothWereSilent);
        let meets = stage.read.meets_the_first_event();
        assert!(time::timeout(2 * SILENCE, meets).await.is_err());
        assert_eq!(stage.calls(), (2, 1));
        stage.hub.falls_silent();
        stage.hub.finds_again(4, message(4));
        stage.hub.finds_again(5, message(5));
        stage.hub.finds_again(comes, message(comes));
        stage.hub.goes_on();
        stage.read.meets_the_first_event().await;
        assert!(!stage.read.both_were_silent());
        assert_eq!(stage.gives(Duration::ZERO).await, expected, "{comes}");
    }
}

/// The limit is only about the opening (decision 0174, point 4).
#[tokio::test(start_paused = true)]
async fn an_open_receiver_uses_up_no_limit() {
    let mut stage = Stage::new(ANSWER_TIME, Some(5 * SECOND));
    stage.loses_all_up_to(5);
    assert_eq!(stage.waits(2 * ANSWER_TIME).await, Now::BothWereSilent);
    assert_eq!(stage.gives(SECOND).await, "live-position-missing[3..-] ");
}

#[tokio::test(start_paused = true)]
async fn the_limit_runs_until_the_second_receiver_is_open() {
    let mut stage = Stage::new(ANSWER_TIME, Some(5 * SECOND));
    stage.loses_all_up_to(5);
    assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, Now::Waits);
    stage.hub.answers_no_opening();
    assert_eq!(stage.waits(5 * SECOND).await, Now::Waits);
    assert_eq!(stage.waits(SECOND).await, Now::IsSettled);
    assert_eq!(stage.gives(Duration::ZERO).await, "GaveUp ");
}

/// However long it takes to open the second one, it has the whole answer time to bring something.
#[tokio::test(start_paused = true)]
async fn the_answer_time_begins_once_a_receiver_is_open() {
    let mut stage = Stage::with_nothing_left();
    assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, Now::Waits);
    stage.hub.answers_no_opening();
    assert_eq!(stage.waits(3 * ANSWER_TIME).await, Now::Waits);
    stage.hub.answers_openings();
    assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, Now::Waits);
    assert_eq!(stage.waits(SECOND).await, Now::BothWereSilent);
}

/// The program was away as the answer time ran out, and an event is there once it looks again.
#[tokio::test(start_paused = true)]
async fn an_answer_time_that_ran_out_unseen_counts_as_waiting() {
    for (away, expected) in [(ANSWER_TIME, true), (ANSWER_TIME - 2 * SECOND, false)] {
        // That of the question.
        let mut stage = Stage::with_nothing_left();
        stage.hub.answers_no_question();
        assert_eq!(stage.waits(ANSWER_TIME + SECOND).await, Now::Waits);
        assert_eq!(stage.calls(), (1, 1));
        assert!(stage.has_waited());
        time::advance(away).await;
        gets(&stage.hub, [9]);
        assert_eq!(stage.waits(Duration::ZERO).await, Now::IsSettled);
        assert_eq!(stage.has_waited(), expected, "question, {away:?}");
        // That of the first receiver. The question goes out before the event is met.
        let mut stage = Stage::with_nothing_left();
        assert_eq!(stage.waits(SECOND).await, Now::Waits);
        time::advance(away).await;
        gets(&stage.hub, [9]);
        assert_eq!(stage.waits(Duration::ZERO).await, Now::IsSettled);
        assert_eq!(stage.calls(), (1, usize::from(expected)));
        assert_eq!(stage.has_waited(), expected, "first receiver, {away:?}");
        // That of the second receiver.
        let mut stage = Stage::with_nothing_left();
        assert_eq!(stage.waits(ANSWER_TIME + SECOND).await, Now::Waits);
        assert_eq!(stage.calls(), (2, 1));
        assert!(stage.has_waited());
        time::advance(away).await;
        gets(&stage.hub, [9]);
        assert_eq!(stage.waits(Duration::ZERO).await, Now::IsSettled);
        assert_eq!(stage.has_waited(), expected, "receiver, {away:?}");
    }
}

/// The program kept its call and didn't look at it, so the hub hasn't been asked for its newest event.
#[tokio::test(start_paused = true)]
async fn the_first_answer_time_counts_as_waiting_in_a_call_that_was_kept() {
    for (away, expected) in [(ANSWER_TIME, true), (ANSWER_TIME - 2 * SECOND, false)] {
        let mut stage = Stage::with_nothing_left();
        {
            let mut call = pin!(stage.read.settles_the_switch());
            let looks_until = Instant::now() + SECOND;
            assert!(timeout_at(looks_until, call.as_mut()).await.is_err());
            time::advance(away).await;
            gets(&stage.hub, [9]);
            call.await;
        }
        assert_eq!(stage.calls(), (1, 0));
        assert_eq!(stage.has_waited(), expected, "{away:?}");
    }
}

#[tokio::test(start_paused = true)]
async fn a_failed_opening_counts_as_waiting() {
    let mut stage = Stage::new(ANSWER_TIME, None);
    gets(&stage.hub, [3]);
    stage
        .hub
        .fails_openings([(EndingKind::ConnectionFailed, Step::Connecting, None)]);
    assert_eq!(stage.waits(Duration::ZERO).await, Now::IsSettled);
    assert!(stage.has_waited());
    assert!(!stage.has_waited());
}

/// The same number with another time is another history, also here.
#[tokio::test(start_paused = true)]
async fn another_event_under_its_number_ends_the_read() {
    let mut stage = Stage::new(ANSWER_TIME, None);
    stage.hub.gets(3, message_with(3, time_of(3) + 1, "3"));
    assert_eq!(stage.waits(Duration::ZERO).await, Now::IsSettled);
    let given = stage.gives(Duration::ZERO).await;
    assert_eq!(given, "position-mismatch[3..-] PositionMismatch ");
}

#[tokio::test(start_paused = true)]
async fn a_strategy_that_panics_ends_the_read() {
    let mut stage = Stage::with_nothing_left();
    assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, Now::Waits);
    stage.strategy.panics_in(Call::Ended);
    assert_eq!(stage.waits(SECOND).await, Now::IsSettled);
    assert_eq!(stage.gives(Duration::ZERO).await, "StrategyPanicked ");
}

/// Once the switch has its outcome, the usual rules hold: after a break, one silent receiver is enough.
#[tokio::test(start_paused = true)]
async fn behind_the_outcome_the_usual_rules_hold() {
    let mut stage = Stage::new(ANSWER_TIME, None);
    gets(&stage.hub, [3]);
    assert_eq!(stage.waits(Duration::ZERO).await, Now::IsSettled);
    assert_eq!(stage.gives(Duration::ZERO).await, "");
    stage.hub.removes_up_to(3);
    stage.hub.ends(EndingKind::ConnectionFailed, None);
    stage.hub.is_told_to_say([names(5)]);
    let given = stage.gives(ANSWER_TIME).await;
    assert_eq!(given, "live-position-missing[3..-] ");
    assert_eq!(stage.calls(), (2, 1));
}
