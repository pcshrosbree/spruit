//! The tries of a read to have a receiver (decision 0110): their limit, what the program's strategy hears, and how they end.

use std::pin::pin;
use std::sync::Arc;
use std::task::{Context, Poll, Waker};
use std::time::Duration;

use tokio::runtime::Builder;
use tokio::task::{self, LocalSet};
use tokio::time;

use super::live_read_tests::{all, call, gets};
use super::messages::{message, message_with, time_of, unreadable, without_an_offset};
use super::speaking_hub::{WithAnswers, looks};
use super::stand_in::{HandsOver, StandIn, StandInReceiver};
use super::strategies::{Call, Noting, asking, usual};
use crate::live::hub::{Condition, Ending, EndingKind, HubPartition, Place, Step};
use crate::live::hub_question::NoRange;
use crate::live::hub_tries::{HubAccess, HubTries, NextTry};
use crate::live::live_read::{LiveRead, LiveReadError, Trouble};
use crate::live::reader::{LiveError, LiveFault};
use crate::live::steps::LiveStart;
use crate::partition::known_events::KnownEvent;
use crate::retry::steps::{EndReason, RequestEnd};
use crate::retry::strategy::RetryStrategy;
use crate::retry::{RetryContext, RetryFailure, TryResult};

const ANSWER_TIME: Duration = Duration::from_secs(10);
const SECOND: Duration = Duration::from_secs(1);
const MOMENT: Duration = Duration::from_millis(1);
/// A failure of an opening after which another try can help.
const BUSY: (EndingKind, Step, Option<Condition>) =
    (EndingKind::TooBusy, Step::OpeningTheReceiver, None);

fn reads(hub: &StandIn, access: HubAccess) -> LiveRead<StandIn> {
    LiveRead::new(hub.clone(), LiveStart::Earliest, 10, ANSWER_TIME, access)
}

fn breaks(hub: &StandIn) {
    hub.ends(EndingKind::ConnectionFailed, None);
}

#[track_caller]
fn words_of(read: &mut LiveRead<StandIn>) -> String {
    let (words, error) = all(read);
    assert!(error.is_none(), "{error:?}");
    words
}

/// A read whose program brings this strategy, and a hub with one event.
fn with(strategy: &Arc<Noting>, limit: Option<Duration>) -> (StandIn, LiveRead<StandIn>) {
    let hub = StandIn::new(HandsOver::All, 10);
    gets(&hub, [0]);
    let read = reads(&hub, asking(Arc::clone(strategy), limit));
    (hub, read)
}

#[track_caller]
fn gave_up(error: Option<&LiveReadError>) -> (RequestEnd, Option<Trouble>) {
    let Some(LiveReadError::GaveUp { end, trouble, .. }) = error else {
        panic!("{error:?}");
    };
    (*end, *trouble)
}

/// Each need of a receiver is one request. It begins without a failed try, also after a break.
#[tokio::test(start_paused = true)]
async fn the_strategy_hears_one_request_for_each_need() {
    let strategy = Noting::waiting([]);
    let (hub, mut read) = with(&strategy, None);
    hub.fails_openings([BUSY, BUSY]);
    assert_eq!(words_of(&mut read), "0 ");
    assert_eq!(strategy.heard(), "?0 Failed ?1Busy Failed ?2Busy Answered");
    let first = strategy.last().request_number;
    breaks(&hub);
    gets(&hub, [1]);
    assert_eq!(words_of(&mut read), "1 ");
    assert_eq!(strategy.heard(), "?0 Answered");
    assert_ne!(strategy.last().request_number, first);
}

/// It is repaired by an event that the program has not had, and not by the last one, nor by one that was reported.
#[tokio::test(start_paused = true)]
async fn an_event_that_the_program_has_had_repairs_nothing() {
    let strategy = Noting::waiting([]);
    let (hub, mut read) = with(&strategy, None);
    hub.gets(1, unreadable(1));
    assert_eq!(words_of(&mut read), "0 event-unreadable ");
    assert_eq!(strategy.heard(), "?0 Answered");
    for failed in ["?0", "Failed ?1BrokenOff", "Failed ?2BrokenOff"] {
        breaks(&hub);
        assert_eq!(words_of(&mut read), "");
        assert_eq!(strategy.heard(), failed);
    }
    hub.gets(2, unreadable(2));
    assert_eq!(words_of(&mut read), "event-unreadable ");
    assert_eq!(strategy.heard(), "Answered");
}

/// On a quiet hub, 30 seconds with an open receiver at the right place are enough.
#[tokio::test(start_paused = true)]
async fn thirty_seconds_with_an_open_receiver_repair_the_connection() {
    let strategy = Noting::waiting([]);
    let (hub, mut read) = with(&strategy, None);
    assert_eq!(words_of(&mut read), "0 ");
    breaks(&hub);
    assert_eq!(words_of(&mut read), "");
    assert_eq!(strategy.heard(), "?0 Answered ?0");
    time::advance(30 * SECOND - MOMENT).await;
    assert_eq!(words_of(&mut read), "");
    assert_eq!(strategy.heard(), "");
    time::advance(MOMENT).await;
    assert_eq!(words_of(&mut read), "");
    assert_eq!(strategy.heard(), "Answered");
    time::advance(60 * SECOND).await;
    assert_eq!(words_of(&mut read), "");
    assert_eq!(strategy.heard(), "", "it hears so once");
    breaks(&hub);
    assert_eq!(words_of(&mut read), "");
    assert_eq!(strategy.heard(), "?0");
}

/// The limit is for having a receiver, and this one is open. It is shorter than the time after which the connection counts as repaired.
#[tokio::test(start_paused = true)]
async fn a_quiet_hub_is_waited_for_beyond_a_short_limit() {
    let hub = StandIn::new(HandsOver::All, 10);
    let mut read = reads(&hub, asking(Noting::waiting([]), Some(10 * SECOND)));
    assert_eq!(words_of(&mut read), "");
    time::advance(20 * SECOND).await;
    assert_eq!(words_of(&mut read), "");
    assert_eq!((hub.openings(), hub.still_open()), (1, 1));
    gets(&hub, [0]);
    assert_eq!(words_of(&mut read), "0 ");
}

/// The time stands still while a receiver is open at the right place, and goes on from there if that breaks before the repair.
#[tokio::test(start_paused = true)]
async fn the_limit_stands_still_with_an_open_receiver() {
    let strategy = Noting::waiting([None; 0]);
    let (hub, mut read) = with(&strategy, Some(100 * SECOND));
    assert_eq!(words_of(&mut read), "0 ");
    hub.answers_no_opening();
    breaks(&hub);
    assert_eq!(words_of(&mut read), "");
    time::advance(40 * SECOND).await;
    hub.answers_openings();
    assert_eq!(words_of(&mut read), "");
    time::advance(29 * SECOND).await;
    hub.answers_no_opening();
    breaks(&hub);
    assert_eq!(words_of(&mut read), "");
    let words = strategy.last();
    assert_eq!(
        (words.elapsed, words.time_left),
        (40 * SECOND, Some(60 * SECOND))
    );
    time::advance(60 * SECOND - MOMENT).await;
    assert_eq!(words_of(&mut read), "");
    time::advance(MOMENT).await;
    let (end, trouble) = gave_up(all(&mut read).1.as_ref());
    let expected = RequestEnd {
        reason: EndReason::TimeIsUp,
        elapsed: 100 * SECOND,
        tries: 2,
        last_failure: Some(RetryFailure::BrokenOff),
    };
    assert_eq!(end, expected);
    assert!(
        matches!(trouble, Some(Trouble::Ended(ending)) if ending.kind == EndingKind::ConnectionFailed)
    );
    assert_eq!(
        strategy.heard(),
        "?0 Answered ?0 Failed ?1BrokenOff Abandoned"
    );
    assert_eq!(hub.still_open(), 0);
}

/// A receiver that is open but at no proven place doesn't stop the time. Otherwise a hub that never gives the last event would keep the read trying for
/// ever.
#[tokio::test(start_paused = true)]
async fn the_limit_runs_until_the_place_is_proven() {
    let strategy = Noting::waiting([]);
    let (hub, mut read) = with(&strategy, Some(25 * SECOND));
    assert_eq!(words_of(&mut read), "0 ");
    hub.removes_up_to(0);
    // An answer could say that the partition is only quiet.
    hub.is_told_to_say([Err(NoRange::NotFound), Err(NoRange::NotFound)]);
    breaks(&hub);
    for _ in 0..24 {
        assert_eq!(words_of(&mut read), "");
        time::advance(SECOND).await;
    }
    assert_eq!(words_of(&mut read), "");
    time::advance(SECOND).await;
    let error = all(&mut read).1.unwrap();
    assert_eq!(
        error.to_string(),
        "the hub could not be opened behind the event with the sequence number 0: the time for it was over, after 3 tries in 25.0 seconds; \
         the last trouble: a receiver was open, but the last event did not come again"
    );
    // Nobody knows what would have come of the last one.
    assert_eq!(
        strategy.heard(),
        "?0 Answered ?0 Failed ?1NoAnswer Failed ?2NoAnswer Abandoned"
    );
    assert_eq!(hub.still_open(), 0);
}

/// The strategy gives up after a receiver that was open and brought nothing.
#[tokio::test(start_paused = true)]
async fn the_error_says_that_the_last_event_did_not_come_again() {
    let nothing = Some(Duration::ZERO);
    let strategy = Noting::waiting([nothing, nothing, None]);
    let (hub, mut read) = with(&strategy, None);
    assert_eq!(words_of(&mut read), "0 ");
    hub.removes_up_to(0);
    hub.is_told_to_say([Err(NoRange::NotFound)]);
    breaks(&hub);
    assert_eq!(words_of(&mut read), "");
    time::advance(ANSWER_TIME).await;
    let (end, trouble) = gave_up(all(&mut read).1.as_ref());
    assert_eq!(
        (end.reason, trouble),
        (EndReason::GivenUp, Some(Trouble::NothingCame))
    );
}

/// After a repair, the next break has the full time again.
#[tokio::test(start_paused = true)]
async fn each_break_behind_a_repair_has_the_full_time() {
    let strategy = Noting::waiting([]);
    let (hub, mut read) = with(&strategy, Some(100 * SECOND));
    assert_eq!(words_of(&mut read), "0 ");
    for number in 1..4 {
        hub.answers_no_opening();
        breaks(&hub);
        assert_eq!(words_of(&mut read), "");
        time::advance(90 * SECOND).await;
        hub.answers_openings();
        gets(&hub, [number]);
        assert_eq!(words_of(&mut read), format!("{number} "));
    }
}

#[tokio::test(start_paused = true)]
async fn a_program_can_set_no_limit() {
    let strategy = Noting::waiting([]);
    let (hub, mut read) = with(&strategy, None);
    hub.answers_no_opening();
    assert_eq!(words_of(&mut read), "");
    assert_eq!(strategy.last().time_left, None);
    time::advance(100_000 * SECOND).await;
    assert_eq!(words_of(&mut read), "");
    hub.answers_openings();
    assert_eq!(words_of(&mut read), "0 ");
}

/// The hub had let the read in by then, although the time for all tries is over as the program looks.
#[tokio::test(start_paused = true)]
async fn an_opening_that_is_done_counts_also_behind_the_limit() {
    let strategy = Noting::waiting([]);
    let (hub, mut read) = with(&strategy, Some(100 * SECOND));
    hub.answers_no_opening();
    assert_eq!(words_of(&mut read), "");
    hub.answers_openings();
    time::advance(200 * SECOND).await;
    assert_eq!(words_of(&mut read), "0 ");
    assert_eq!(
        (strategy.heard().as_str(), hub.openings()),
        ("?0 Answered", 1)
    );
}

/// The wait goes on while the program is away, and nothing is opened before its end.
#[tokio::test(start_paused = true)]
async fn the_next_try_waits_as_long_as_the_strategy_says() {
    let strategy = Noting::waiting([Some(3 * SECOND), Some(5 * SECOND)]);
    let (hub, mut read) = with(&strategy, None);
    hub.fails_openings([BUSY]);
    for (wait, openings) in [(3, 1), (5, 2)] {
        assert!(call(&mut read).is_none());
        time::advance(wait * SECOND - MOMENT).await;
        assert!(call(&mut read).is_none());
        assert_eq!(hub.openings(), openings - 1);
        time::advance(MOMENT).await;
        if openings == 2 {
            assert_eq!(words_of(&mut read), "0 ");
        }
        assert!(call(&mut read).is_none());
        assert_eq!(hub.openings(), openings);
    }
}

#[tokio::test(start_paused = true)]
async fn the_read_ends_when_the_strategy_gives_up() {
    for (waits, reason, tries, heard) in [
        (vec![None], EndReason::Refused, 0, "?0"),
        (
            vec![Some(Duration::ZERO), None],
            EndReason::GivenUp,
            1,
            "?0 Failed ?1Busy",
        ),
        (
            vec![Some(Duration::ZERO), Some(60 * SECOND)],
            EndReason::WaitTooLong,
            1,
            "?0 Failed ?1Busy Abandoned",
        ),
    ] {
        let strategy = Noting::waiting(waits);
        let (hub, mut read) = with(&strategy, Some(60 * SECOND));
        hub.fails_openings([BUSY]);
        let (end, trouble) = gave_up(all(&mut read).1.as_ref());
        assert_eq!((end.reason, end.tries), (reason, tries));
        assert_eq!(trouble.is_some(), tries > 0);
        assert_eq!(strategy.heard(), heard);
        assert_eq!(hub.openings(), tries);
    }
}

/// The pause after a no ends with the limit, and not behind it.
#[tokio::test(start_paused = true)]
async fn a_pause_is_not_longer_than_the_limit() {
    let strategy = Noting::waiting([]);
    strategy.says_no(3);
    let (hub, mut read) = with(&strategy, Some(150 * MOMENT));
    assert_eq!(words_of(&mut read), "");
    time::advance(100 * MOMENT).await;
    // The second one goes on while the program looks again.
    for _ in 0..2 {
        assert_eq!(words_of(&mut read), "");
        time::advance(25 * MOMENT).await;
    }
    let (end, _) = gave_up(all(&mut read).1.as_ref());
    assert_eq!(
        (end.reason, end.elapsed),
        (EndReason::TimeIsUp, 150 * MOMENT)
    );
    assert_eq!(strategy.heard(), "?0 Abandoned ?0 Abandoned");
    assert_eq!(hub.openings(), 0);
}

/// At the end of a wait, the strategy hears the words of its last question again, and not those of the one before the wait.
#[tokio::test(start_paused = true)]
async fn the_end_of_a_wait_has_the_words_of_the_last_question() {
    let strategy = Noting::waiting([Some(3 * SECOND)]);
    let (hub, mut read) = with(&strategy, None);
    hub.answers_no_opening();
    assert_eq!(words_of(&mut read), "");
    time::advance(3 * SECOND).await;
    assert_eq!(words_of(&mut read), "");
    time::advance(SECOND).await;
    hub.answers_openings();
    assert_eq!(words_of(&mut read), "0 ");
    assert_eq!(strategy.heard(), "?0 Answered");
    assert_eq!(strategy.last().elapsed, 3 * SECOND);
}

/// Before the first try, the strategy hasn't given up anything.
#[tokio::test(start_paused = true)]
async fn the_error_says_whether_there_was_a_try() {
    let now = Some(Duration::ZERO);
    for (waits, why) in [
        (
            vec![None],
            "the retry strategy allowed no try, after 0 tries",
        ),
        (vec![now, None], "the retry strategy gave up, after 1 tries"),
    ] {
        let strategy = Noting::waiting(waits);
        let (hub, mut read) = with(&strategy, None);
        hub.fails_openings([BUSY]);
        let words = all(&mut read).1.unwrap().to_string();
        assert!(words.contains(why), "{words}");
    }
}

/// After a no, there is a pause of 100 milliseconds, and the strategy is asked for a wait again.
#[tokio::test(start_paused = true)]
async fn a_no_holds_the_try_back() {
    let strategy = Noting::waiting([]);
    strategy.says_no(2);
    let (hub, mut read) = with(&strategy, None);
    for expected in ["?0 Abandoned", "?0 Abandoned"] {
        assert_eq!(words_of(&mut read), "");
        assert_eq!(strategy.heard(), expected);
        time::advance(99 * MOMENT).await;
        assert_eq!(words_of(&mut read), "");
        assert_eq!((strategy.heard().as_str(), hub.openings()), ("", 0));
        time::advance(MOMENT).await;
    }
    assert_eq!(words_of(&mut read), "0 ");
    assert_eq!(strategy.heard(), "?0 Answered");
}

/// The hub's own word ends the read at once, and that is an answer.
#[tokio::test(start_paused = true)]
async fn an_ending_that_another_try_cannot_mend_is_an_answer() {
    let strategy = Noting::waiting([]);
    let (hub, mut read) = with(&strategy, None);
    hub.fails_openings([(EndingKind::RightRefused, Step::OpeningTheReceiver, None)]);
    let error = all(&mut read).1.unwrap();
    assert!(
        error
            .to_string()
            .starts_with("no receiver opened: the hub refused the right to read")
    );
    assert_eq!(
        (strategy.heard().as_str(), hub.openings()),
        ("?0 Answered", 1)
    );
}

/// The program's other tasks have their turn between two tries, and the limit can run out by then. No try is counted that never went out.
#[tokio::test(start_paused = true)]
async fn each_try_that_counts_has_gone_out() {
    let mut ended = 0;
    for left in 1..10 {
        let hub = StandIn::new(HandsOver::All, 10);
        let partition = WithAnswers {
            partition: OverAChannel(hub.clone()),
            answers: hub.clone(),
        };
        let access = asking(Noting::waiting([]), Some(10 * SECOND));
        let mut read = LiveRead::new(partition, LiveStart::Earliest, 10, ANSWER_TIME, access);
        hub.fails_openings([BUSY, BUSY]);
        // So much is left of what this task may do in one turn.
        task::yield_now().await;
        for _ in left..128 {
            task::consume_budget().await;
        }
        let mut context = Context::from_waker(Waker::noop());
        assert!(pin!(read.next()).poll(&mut context).is_pending());
        time::advance(10 * SECOND).await;
        let came = looks(pin!(read.next())).await;
        if let Some(Some(Err(error))) = came {
            let (end, _) = gave_up(Some(&error));
            assert_eq!(end.reason, EndReason::TimeIsUp);
            assert_eq!(end.tries, hub.openings(), "{left}");
            ended += 1;
        }
    }
    assert!(ended > 0);
}

/// It has been open before, so the error says how far the read had come.
#[tokio::test(start_paused = true)]
async fn an_opening_that_is_refused_after_a_break_says_where() {
    let (hub, mut read) = with(&Noting::waiting([]), None);
    assert_eq!(words_of(&mut read), "0 ");
    hub.fails_openings([(EndingKind::RightRefused, Step::OpeningTheReceiver, None)]);
    breaks(&hub);
    let error = all(&mut read).1.unwrap().to_string();
    let begin = "no receiver opened behind the event with the sequence number 0: ";
    assert!(error.starts_with(begin), "{error}");
}

/// The hub has said nothing then, so its circuit has not been shown to work.
#[tokio::test(start_paused = true)]
async fn a_fault_on_our_side_is_no_answer() {
    for (kind, step) in [
        (EndingKind::NoRuntime, Step::Connecting),
        (EndingKind::SpruitIsAtFault, Step::OpeningTheReceiver),
    ] {
        let strategy = Noting::waiting([]);
        let (hub, mut read) = with(&strategy, None);
        hub.fails_openings([(kind, step, None)]);
        let error = all(&mut read).1;
        assert!(
            matches!(error, Some(LiveReadError::NotOpened { ending, .. }) if ending.kind == kind),
            "{kind:?}"
        );
        assert_eq!(
            (strategy.heard().as_str(), hub.openings()),
            ("?0 Failed", 1)
        );
    }
}

/// Whoever drops the read right behind a failure doesn't change what came of the try.
#[tokio::test(start_paused = true)]
async fn a_try_that_has_failed_is_told_at_once() {
    let strategy = Noting::waiting([]);
    let mut tries = HubTries::new(asking(Arc::clone(&strategy), None));
    assert_eq!(tries.next(), NextTry::Opens);
    tries.has_failed(RetryFailure::Busy);
    drop(tries);
    assert_eq!(strategy.heard(), "?0 Failed");
}

/// Without a token or a name that has ever worked, another try would only hide the mistake. All reads of the hub know what has worked.
#[tokio::test(start_paused = true)]
async fn a_name_and_a_token_are_tried_again_only_once_each_has_worked() {
    let no_token = (EndingKind::NoToken, Step::SigningIn, None);
    let no_name = (EndingKind::NotFound, Step::FindingTheName, None);
    for (failure, why) in [
        (no_token, RetryFailure::NoToken),
        (no_name, RetryFailure::HostNotFound),
    ] {
        let hub = StandIn::new(HandsOver::All, 10);
        gets(&hub, [0]);
        let access = usual();
        hub.fails_openings([failure]);
        let (end, _) = gave_up(all(&mut reads(&hub, access.clone())).1.as_ref());
        assert_eq!(
            (end.reason, end.tries, end.last_failure),
            (EndReason::Failed, 1, Some(why))
        );
        assert_eq!(words_of(&mut reads(&hub, access.clone())), "0 ");
        hub.fails_openings([failure]);
        let mut read = reads(&hub, access);
        assert_eq!(words_of(&mut read), "");
        time::advance(SECOND).await;
        assert_eq!(words_of(&mut read), "0 ");
    }
}

/// What came before comes out. The event with which the connection was repaired doesn't: it comes after a restart.
#[tokio::test(start_paused = true)]
async fn a_panic_of_the_strategy_ends_the_read() {
    for (panics, words, heard) in [
        (Call::Wait, "", "?0"),
        (Call::May, "", "?0 Abandoned"),
        (Call::Ended, "", "?0 Answered"),
    ] {
        let strategy = Noting::waiting([]);
        strategy.panics_in(panics);
        let (hub, mut read) = with(&strategy, None);
        let (found, error) = all(&mut read);
        assert_eq!(found, words);
        let Some(LiveReadError::StrategyPanicked(panic)) = error else {
            panic!("{error:?}");
        };
        let payload = panic.take().unwrap().into_inner().unwrap();
        assert_eq!(payload.downcast_ref::<&str>(), Some(&"of the strategy"));
        assert_eq!((strategy.heard().as_str(), hub.still_open()), (heard, 0));
    }
}

/// Also if it panics as the thirty seconds are over, or as the hub ends the read.
#[tokio::test(start_paused = true)]
async fn a_panic_goes_before_the_hubs_answer() {
    for is_ended in [false, true] {
        let strategy = Noting::waiting([]);
        let (hub, mut read) = with(&strategy, None);
        assert_eq!(words_of(&mut read), "0 ");
        breaks(&hub);
        assert_eq!(words_of(&mut read), "");
        strategy.panics_in(Call::Ended);
        if is_ended {
            hub.ends(EndingKind::TakenOver, None);
        } else {
            time::advance(30 * SECOND).await;
        }
        assert!(matches!(
            all(&mut read).1,
            Some(LiveReadError::StrategyPanicked(_))
        ));
        assert_eq!(hub.still_open(), 0);
    }
}

/// Whatever else had ended the tries came first.
#[tokio::test(start_paused = true)]
async fn a_panic_does_not_hide_why_there_is_no_other_try() {
    let strategy = Noting::waiting([]);
    strategy.panics_in(Call::Ended);
    let (hub, mut read) = with(&strategy, None);
    hub.fails_openings([(EndingKind::NoToken, Step::SigningIn, None)]);
    let (end, trouble) = gave_up(all(&mut read).1.as_ref());
    assert_eq!(end.reason, EndReason::Failed);
    assert!(matches!(trouble, Some(Trouble::Ended(ending)) if ending.kind == EndingKind::NoToken));
    assert_eq!(strategy.heard(), "?0 Failed");
}

/// The program can poll the read where tokio lets no task block its thread.
#[test]
fn the_strategy_is_asked_in_any_task_of_the_program() {
    let runtime = Builder::new_multi_thread().enable_time().build().unwrap();
    let strategy = Noting::waiting([]);
    let (hub, mut read) = with(&strategy, None);
    hub.fails_openings([BUSY]);
    let first = LocalSet::new().block_on(&runtime, read.next());
    assert!(matches!(first, Some(Ok(_))));
    assert_eq!(strategy.heard(), "?0 Failed ?1Busy Answered");
}

/// As with a real one, the answer to an opening costs the task one of the things that it may do in one turn.
struct OverAChannel(StandIn);

impl HubPartition for OverAChannel {
    type Receiver = StandInReceiver;

    fn open(
        &self,
        place: Place,
    ) -> impl Future<Output = Result<StandInReceiver, Ending>> + Send + 'static {
        let opening = self.0.open(place);
        async move {
            task::consume_budget().await;
            opening.await
        }
    }
}

/// The panic comes with the poll in which the strategy panicked. A turn for the program's other tasks can't come between, or a read that is dropped there
/// would lose it.
#[tokio::test(start_paused = true)]
async fn a_panic_at_a_failure_waits_for_no_other_turn() {
    let mut told = 0;
    for left in 1..10 {
        let strategy = Noting::waiting([]);
        let hub = StandIn::new(HandsOver::All, 10);
        let partition = WithAnswers {
            partition: OverAChannel(hub.clone()),
            answers: hub.clone(),
        };
        let access = asking(Arc::clone(&strategy), None);
        let mut read = LiveRead::new(partition, LiveStart::Earliest, 10, ANSWER_TIME, access);
        hub.fails_openings([BUSY]);
        strategy.panics_in(Call::Ended);
        // A task may do 128 things in one turn.
        task::yield_now().await;
        for _ in left..128 {
            task::consume_budget().await;
        }
        // One poll, so it is one turn.
        let came = pin!(read.next()).poll(&mut Context::from_waker(Waker::noop()));
        if strategy.heard().contains("Failed") {
            told += 1;
            assert!(
                matches!(
                    came,
                    Poll::Ready(Some(Err(LiveReadError::StrategyPanicked(_))))
                ),
                "{left}"
            );
        }
    }
    assert!(told > 0);
}

/// The gap item is due, so it comes out. The event doesn't, and the panic comes in place of the error.
#[tokio::test(start_paused = true)]
async fn a_panic_at_an_answer_comes_behind_the_gap_item() {
    let another = message_with(0, 7, "0");
    let cannot_be_placed = without_an_offset(1);
    for (gone, number, message) in [
        (-1, 0, another),
        (0, 1, cannot_be_placed),
        (0, 1, unreadable(1)),
        (0, 1, message(1)),
    ] {
        for panics in [false, true] {
            let strategy = Noting::waiting([]);
            let (hub, mut read) = with(&strategy, None);
            assert_eq!(words_of(&mut read), "0 ");
            breaks(&hub);
            hub.removes_up_to(gone);
            if number == 0 {
                hub.holds_another(0, message.clone());
            } else {
                hub.gets(number, message.clone());
            }
            if panics {
                strategy.panics_in(Call::Ended);
            }
            let (words, error) = all(&mut read);
            assert!(!words.is_empty(), "{number}");
            assert_eq!(words.matches("position-").count(), 1, "once: {words}");
            // That item stands in the event's place, and comes after a restart too.
            assert!(!panics || !words.contains("unreadable"), "{words}");
            let is_a_panic = matches!(error, Some(LiveReadError::StrategyPanicked(_)));
            assert_eq!(is_a_panic, panics, "{number}");
            assert_eq!(strategy.heard(), "?0 Answered ?0 Answered");
        }
    }
}

/// The files have event 1, and the hub gives 2 after the break. The item for that is due too.
#[tokio::test(start_paused = true)]
async fn a_panic_at_an_answer_comes_behind_the_item_for_a_known_event() {
    for (panics, expected) in [
        (false, "known-event-missing 2 "),
        (true, "known-event-missing "),
    ] {
        let strategy = Noting::waiting([]);
        let (hub, mut read) = with(&strategy, None);
        assert_eq!(words_of(&mut read), "0 ");
        read.remembers(KnownEvent::Number(1));
        breaks(&hub);
        gets(&hub, [2]);
        if panics {
            strategy.panics_in(Call::Ended);
        }
        let (words, error) = all(&mut read);
        assert_eq!(words, expected);
        assert_eq!(
            matches!(error, Some(LiveReadError::StrategyPanicked(_))),
            panics
        );
    }
}

/// After a break, the last event comes again with another offset, or one that couldn't be read can be read now. What that means is open (ITEM-18), so it is no sign of another history.
#[tokio::test(start_paused = true)]
async fn a_panic_at_an_answer_goes_before_an_event_that_is_not_the_same() {
    for is_reported in [false, true] {
        for panics in [false, true] {
            let strategy = Noting::waiting([]);
            let (hub, mut read) = with(&strategy, None);
            assert_eq!(words_of(&mut read), "0 ");
            if is_reported {
                hub.gets(1, unreadable(1));
                assert_eq!(words_of(&mut read), "event-unreadable ");
            }
            breaks(&hub);
            if is_reported {
                hub.holds_another(1, message(1));
            } else {
                hub.holds_another(0, message_with(0, time_of(0), "other"));
            }
            if panics {
                strategy.panics_in(Call::Ended);
            }
            let (words, error) = all(&mut read);
            assert_eq!(words, "");
            let error = error.unwrap();
            let is_expected = if panics {
                matches!(error, LiveReadError::StrategyPanicked(_))
            } else {
                matches!(error, LiveReadError::NotTheSame { .. })
            };
            assert!(is_expected, "{is_reported}, {panics}: {error:?}");
        }
    }
}

/// Each says that the hub may have another history, and a new read may never meet it again.
#[tokio::test(start_paused = true)]
async fn a_panic_at_an_answer_does_not_hide_a_sign_of_another_history() {
    // A new receiver is refused.
    let strategy = Noting::waiting([]);
    let (hub, mut read) = with(&strategy, None);
    assert_eq!(words_of(&mut read), "0 ");
    breaks(&hub);
    hub.fails_openings([(EndingKind::PlaceRefused, Step::OpeningTheReceiver, None)]);
    strategy.panics_in(Call::Ended);
    let error = all(&mut read).1;
    assert!(
        matches!(error, Some(LiveReadError::PlaceRefused { .. })),
        "{error:?}"
    );
    assert!(strategy.heard().ends_with("Answered"));
    assert_eq!(hub.still_open(), 0);

    // So is the first one of all. No event has come yet, so the error names no place.
    let strategy = Noting::waiting([]);
    let (hub, mut read) = with(&strategy, None);
    hub.fails_openings([(EndingKind::PlaceRefused, Step::OpeningTheReceiver, None)]);
    strategy.panics_in(Call::Ended);
    let error = all(&mut read).1;
    assert!(
        matches!(&error, Some(LiveReadError::NotOpened { ending, .. }) if ending.kind == EndingKind::PlaceRefused),
        "{error:?}"
    );

    // The one that is open is refused, and thirty seconds are over by then too.
    let strategy = Noting::waiting([]);
    let (hub, mut read) = with(&strategy, None);
    assert_eq!(words_of(&mut read), "0 ");
    breaks(&hub);
    assert_eq!(words_of(&mut read), "");
    time::advance(30 * SECOND).await;
    hub.ends(EndingKind::PlaceRefused, None);
    strategy.panics_in(Call::Ended);
    let error = all(&mut read).1;
    assert!(
        matches!(error, Some(LiveReadError::PlaceRefused { .. })),
        "{error:?}"
    );

    // The number doesn't rise.
    let strategy = Noting::waiting([]);
    let (hub, mut read) = with(&strategy, None);
    assert_eq!(words_of(&mut read), "0 ");
    breaks(&hub);
    hub.finds_again(0, message(-1));
    strategy.panics_in(Call::Ended);
    let error = all(&mut read).1;
    assert!(
        matches!(
            error,
            Some(LiveReadError::Message(LiveError::Event {
                fault: LiveFault::SequenceNumberNotRising,
                ..
            }))
        ),
        "{error:?}"
    );
}

/// The hub's answer is there, but nobody knows what it says.
#[tokio::test(start_paused = true)]
async fn a_lack_of_memory_is_no_answer() {
    let strategy = Noting::waiting([]);
    let (_hub, mut read) = with(&strategy, None);
    read.has_no_memory_for(0);
    assert!(matches!(
        all(&mut read).1,
        Some(LiveReadError::Message(LiveError::Memory(_)))
    ));
    assert_eq!(strategy.heard(), "?0 Abandoned");
}

/// The receiver was open for long enough before the program looked, and only then is its end seen. So the next break has the full time.
#[tokio::test(start_paused = true)]
async fn a_repair_that_is_due_comes_before_the_next_break() {
    for (away, heard) in [(29, "?0 Failed ?1BrokenOff"), (30, "?0 Answered ?0")] {
        let strategy = Noting::waiting([]);
        let (hub, mut read) = with(&strategy, None);
        assert_eq!(words_of(&mut read), "0 ");
        breaks(&hub);
        strategy.heard();
        // The last event is back, and nothing new.
        assert_eq!(words_of(&mut read), "");
        time::advance(away * SECOND).await;
        hub.answers_no_opening();
        breaks(&hub);
        assert_eq!(words_of(&mut read), "");
        assert_eq!(strategy.heard(), heard, "{away}");
    }
}

/// An open receiver at a place that isn't proven is no repair, however long it was open.
#[tokio::test(start_paused = true)]
async fn no_repair_is_due_without_the_place() {
    let strategy = Noting::waiting([]);
    let (hub, mut read) = with(&strategy, None);
    assert_eq!(words_of(&mut read), "0 ");
    breaks(&hub);
    hub.removes_up_to(0);
    strategy.heard();
    assert_eq!(words_of(&mut read), "");
    time::advance(40 * SECOND).await;
    hub.answers_no_opening();
    breaks(&hub);
    assert_eq!(words_of(&mut read), "");
    assert_eq!(strategy.heard(), "?0 Failed ?1BrokenOff");
}

/// Only what has failed since the last sound opening.
#[tokio::test(start_paused = true)]
async fn an_old_trouble_is_forgotten_once_a_receiver_is_open() {
    let strategy = Noting::waiting([]);
    let (hub, mut read) = with(&strategy, None);
    hub.answers_no_opening();
    assert!(call(&mut read).is_none());
    assert_eq!(read.trouble(), Some(Trouble::NotOpenYet));
    hub.answers_openings();
    hub.fails_openings([BUSY]);
    assert_eq!(words_of(&mut read), "0 ");
    assert_eq!(read.trouble(), None);
}

/// The strategy hears of each wait that it granted, once, and a panic there stays inside: the drop can come while another one unwinds.
#[tokio::test(start_paused = true)]
async fn a_read_that_is_dropped_tells_the_strategy() {
    for panics in [false, true] {
        let strategy = Noting::waiting([Some(Duration::ZERO), Some(SECOND)]);
        let (hub, mut read) = with(&strategy, None);
        hub.fails_openings([BUSY]);
        assert_eq!(words_of(&mut read), "");
        assert_eq!(strategy.heard(), "?0 Failed ?1Busy");
        if panics {
            strategy.panics_in(Call::Ended);
        }
        drop(read);
        assert_eq!(strategy.heard(), "Abandoned");

        let strategy = Noting::waiting([]);
        let (hub, mut read) = with(&strategy, None);
        hub.answers_no_opening();
        assert_eq!(words_of(&mut read), "");
        drop(read);
        assert_eq!(
            (strategy.heard().as_str(), hub.still_open()),
            ("?0 Abandoned", 0)
        );
    }
}

/// Each try fails at once, and the strategy waits for nothing. The program's other tasks still get their turn.
#[tokio::test(start_paused = true)]
async fn tries_without_a_wait_leave_the_program_its_turn() {
    let strategy = Noting::waiting([]);
    let (hub, mut read) = with(&strategy, None);
    hub.fails_openings(std::iter::repeat_n(BUSY, 100_000));
    // One poll. The runtime allows each only so much before the next task's turn.
    assert!(call(&mut read).is_none());
    let openings = hub.openings();
    assert!(openings > 1 && openings < 1_000, "{openings}");
}

/// How the tries have ended stands in the error, for whoever reads it.
#[tokio::test(start_paused = true)]
async fn the_words_of_an_error_say_why_there_is_no_other_try() {
    let no_token = (EndingKind::NoToken, Step::SigningIn, None);
    let now = Some(Duration::ZERO);
    for (waits, failure, words) in [
        (vec![None], BUSY, "the retry strategy allowed no try"),
        (vec![now, None], BUSY, "the retry strategy gave up"),
        (
            vec![now, Some(60 * SECOND)],
            BUSY,
            "the next wait was too long for the time that was left",
        ),
        (
            vec![now],
            no_token,
            "there is no other try after such a failure",
        ),
    ] {
        let (hub, mut read) = with(&Noting::waiting(waits), Some(60 * SECOND));
        hub.fails_openings([failure]);
        let error = all(&mut read).1.unwrap().to_string();
        assert!(error.contains(words), "{error}");
    }
}

/// A strategy of the program's can hold a secret, and its own text can show it.
#[tokio::test(start_paused = true)]
async fn no_debug_text_shows_the_strategy() {
    #[derive(Debug)]
    struct Secret {
        _key: &'static str,
    }

    impl RetryStrategy for Secret {
        fn wait_before(&self, _: &RetryContext) -> Option<Duration> {
            Some(Duration::ZERO)
        }

        fn may_send(&self, _: &RetryContext) -> bool {
            true
        }

        fn ended(&self, _: &RetryContext, _: TryResult) {}
    }

    let strategy = Arc::new(Secret { _key: "hush" });
    assert!(format!("{strategy:?}").contains("hush"));
    let access = asking(strategy, Some(60 * SECOND));
    let mut tries = HubTries::new(access.clone());
    let before = format!("{tries:?}");
    assert_eq!(tries.next(), NextTry::Opens);
    let read = reads(&StandIn::new(HandsOver::All, 10), access.clone());
    for text in [
        format!("{access:?}"),
        before,
        format!("{tries:?}"),
        format!("{read:?}"),
    ] {
        assert!(text.contains(".."), "{text}");
        assert!(!text.contains("hush") && !text.contains("Secret"), "{text}");
    }
    assert!(format!("{access:?}").contains("60s"));
    assert!(format!("{tries:?}").contains("Send"));
}
