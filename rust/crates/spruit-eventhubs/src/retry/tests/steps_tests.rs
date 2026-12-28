//! What holds for a request in any order of events. The names in brackets are the promises of the model in `spec/models/retry.md`.

use std::time::Duration;

use proptest::option;
use proptest::prelude::*;

use crate::retry::steps::{
    EndReason, LONGEST_OPTIONAL_TRY, PAUSE_AFTER_NO, RequestEnd, RequestStep, RequestSteps,
    RequestTime, Stop, TryFailure, WhyNoToken,
};
use crate::retry::{RequestKind, RetryContext, RetryFailure, StorageMemory, TryResult};

const FAILURES: [RetryFailure; 7] = [
    RetryFailure::NoConnection,
    RetryFailure::HostNotFound,
    RetryFailure::NoToken,
    RetryFailure::NoAnswer,
    RetryFailure::BrokenOff,
    RetryFailure::Busy,
    RetryFailure::ServerError,
];

fn seconds(count: u64) -> Duration {
    Duration::from_secs(count)
}

fn tenths(count: u64) -> Duration {
    Duration::from_millis(100 * count)
}

fn failed(why: RetryFailure) -> TryFailure {
    TryFailure {
        why,
        http_status: None,
        requested_wait: None,
    }
}

fn busy(requested_wait: Option<Duration>) -> TryFailure {
    TryFailure {
        why: RetryFailure::Busy,
        http_status: Some(503),
        requested_wait,
    }
}

/// What can happen next, of what fits the step. The numbers choose.
type Move = (u32, usize, u64);

/// A request, the time, and what an observer has seen. It looks at the calls alone and not at the machine's own fields.
struct Walk {
    steps: RequestSteps,
    hub: StorageMemory,
    limit: Option<Duration>,
    now: Duration,
    /// Until then, the answer is optional.
    needed_from: Duration,
    granted: Option<RetryContext>,
    last_question: Option<RetryContext>,
    failed: u64,
    sent: u64,
    may_retry: bool,
    had_token: bool,
    found_name: bool,
    /// What came of the present wait. `None` if nothing went out for it, or no outcome was seen.
    outcome: Option<TryResult>,
    /// There was trouble while the answer was optional.
    goes_without: bool,
    is_stopped: bool,
    is_cancelled: bool,
    is_over: bool,
}

impl Walk {
    fn time(&self) -> RequestTime {
        RequestTime {
            elapsed: self.now,
            left: self.limit.map(|limit| limit.saturating_sub(self.now)),
            is_optional: self.now < self.needed_from,
        }
    }

    /// One event. The time goes on by a part of it that the move chooses.
    fn take(&mut self, (what, outcome, time): Move) {
        self.now += tenths(time);
        // The limit or a cancellation can come at any moment, also while the strategy is being asked.
        if self.time().left == Some(Duration::ZERO) && !self.is_stopped {
            self.is_stopped = true;
            self.steps.stop(Stop::Limit, self.time());
        }
        if what.is_multiple_of(11) && !self.is_cancelled {
            (self.is_stopped, self.is_cancelled) = (true, true);
            self.steps.stop(Stop::Cancelled, self.time());
        }
        match self.steps.step() {
            RequestStep::Prepare | RequestStep::Wait(_) if what % 7 == 1 => {
                self.steps.has_no_token(WhyNoToken::Failed, self.time());
            }
            RequestStep::Prepare => {
                let RequestTime {
                    left, is_optional, ..
                } = self.time();
                self.goes_without |= is_optional && left.is_some_and(|left| left <= seconds(30));
                self.steps.ready(self.time());
                assert!(
                    !self.goes_without || matches!(self.steps.step(), RequestStep::Done(_)),
                    "nobody is asked with so little time"
                );
            }
            RequestStep::AskWaitBefore => self.ask_wait_before(what, outcome),
            RequestStep::Wait(wait) => {
                self.now += wait;
                self.steps.wait_is_over(self.time());
            }
            RequestStep::AskMaySend => self.ask_may_send(what),
            RequestStep::Send => self.send(outcome),
            RequestStep::TellEnded(_) => self.tell_ended(what),
            RequestStep::Pause => {
                self.now += PAUSE_AFTER_NO;
                self.steps.pause_is_over(self.time());
            }
            RequestStep::Done(_) => {}
        }
        if let RequestStep::Done(end) = self.steps.step()
            && !self.is_over
        {
            self.is_over = true;
            assert_eq!(
                self.granted, None,
                "a request that is over owes no Ended [P2]"
            );
            assert_eq!(end.tries, self.sent);
            let may_be_answered = self.outcome == Some(TryResult::Answered);
            assert!(
                end.reason != EndReason::Answered || may_be_answered,
                "only an answer is one [P20]"
            );
            assert!(
                matches!(
                    end.reason,
                    EndReason::Answered | EndReason::StrategyPanicked
                ) || !may_be_answered,
                "nothing else hides an answer [P20]"
            );
            assert!(end.reason != EndReason::NotNeeded || self.goes_without);
            assert!(
                end.reason != EndReason::Refused || !self.goes_without,
                "the old token does"
            );
        }
    }

    fn ask_wait_before(&mut self, what: u32, outcome: usize) {
        let asked = *self.steps.context();
        assert!(
            !self.is_over,
            "nobody is asked about a request that is over [P5]"
        );
        assert_eq!(
            self.granted, None,
            "the Ended comes before the next question [P3]"
        );
        assert_eq!(
            asked.failed_tries, self.failed,
            "one more for each failed try [P3]"
        );
        assert!(self.may_retry, "that failure allows no other try [P7]");
        self.last_question = Some(asked);
        match what % 5 {
            0 => {
                self.goes_without |= self.time().is_optional;
                self.steps.granted(None, self.time());
                let is_over = matches!(self.steps.step(), RequestStep::Done(_));
                assert!(is_over, "giving up ends the request at once [P5]");
            }
            1 => self.steps.panicked(self.time()),
            _ => {
                self.granted = Some(asked);
                self.outcome = None;
                let wait = tenths(u64::try_from(outcome).unwrap());
                self.goes_without |= self.time().is_optional && !wait.is_zero();
                self.steps.granted(Some(wait), self.time());
            }
        }
    }

    fn ask_may_send(&mut self, what: u32) {
        let asked = *self.steps.context();
        assert!(
            self.granted.is_some(),
            "only a granted wait is asked about [P4]"
        );
        let granted = self.granted.unwrap();
        assert_eq!(asked.failed_tries, granted.failed_tries);
        self.last_question = Some(asked);
        if what % 5 == 1 {
            self.steps.panicked(self.time());
            return;
        }
        let yes = what % 5 > 1;
        self.goes_without |= self.time().is_optional && !yes;
        self.steps.may_go(yes, self.time());
        if self.steps.step() == RequestStep::Send {
            assert!(yes, "no try without a yes [P4]");
            assert!(!self.is_stopped, "no try after a stop [P6]");
            self.sent += 1;
        }
    }

    fn send(&mut self, outcome: usize) {
        let result = if let Some(why) = FAILURES.get(outcome) {
            self.may_retry = match why {
                RetryFailure::NoToken => self.had_token,
                RetryFailure::HostNotFound => self.found_name,
                RetryFailure::NoConnection
                | RetryFailure::NoAnswer
                | RetryFailure::BrokenOff
                | RetryFailure::Busy
                | RetryFailure::ServerError => true,
            };
            self.failed += 1;
            self.goes_without |= self.time().is_optional;
            self.steps.try_failed(failed(*why), &self.hub, self.time());
            TryResult::Failed
        } else {
            self.may_retry = false;
            self.steps.answer_came(self.time());
            TryResult::Answered
        };
        self.outcome = Some(result);
    }

    fn tell_ended(&mut self, what: u32) {
        let result = self.outcome.unwrap_or(TryResult::Abandoned);
        assert_eq!(
            self.steps.step(),
            RequestStep::TellEnded(result),
            "[P8, P20]"
        );
        assert!(
            self.granted.take().is_some(),
            "one Ended for each granted wait [P2]"
        );
        let told = *self.steps.context();
        assert_eq!(
            Some(told),
            self.last_question,
            "the same as with the last question [P3]"
        );
        if what % 13 == 1 {
            self.steps.panicked(self.time());
        } else {
            self.steps.told(self.time());
        }
        let goes_on = !matches!(self.steps.step(), RequestStep::Done(_));
        assert!(
            !(goes_on && self.is_stopped),
            "nothing begins after a stop [P6]"
        );
        assert!(
            !(goes_on && self.goes_without),
            "nothing goes on after trouble with an optional answer"
        );
    }
}

proptest! {
    #![proptest_config(ProptestConfig::with_cases(10_000))]

    #[test]
    fn any_order_of_events_keeps_the_promises(
        moves in proptest::collection::vec((1_u32..=1_000, 0_usize..=8, 0_u64..=5), 1..=80),
        limit in option::of((1_u64..=600).prop_map(tenths)),
        needed_from in (0_u64..=60).prop_map(tenths),
        had_token: bool,
        found_name: bool,
    ) {
        let hub = StorageMemory::default();
        if had_token {
            hub.token_came();
        }
        if found_name {
            hub.name_was_found();
        }
        let mut walk = Walk {
            steps: RequestSteps::new(1, RequestKind::ReadFile),
            hub,
            limit,
            now: Duration::ZERO,
            needed_from,
            granted: None,
            last_question: None,
            failed: 0,
            sent: 0,
            may_retry: true,
            had_token,
            found_name,
            outcome: None,
            goes_without: false,
            is_stopped: false,
            is_cancelled: false,
            is_over: false,
        };
        for next in moves {
            walk.take(next);
        }
        // This move cancels. After that, at most the call that is under way, and the one that is owed, are left.
        for _ in 0..3 {
            walk.take((22, 0, 0));
        }
        prop_assert!(walk.is_over, "a cancellation ends every request [P12]");
    }
}

/// Without a token or the account's name, there is another try only if the hub has had that one.
#[test]
fn a_missing_token_or_name_is_tried_again_only_if_there_was_one() {
    let hub = StorageMemory::default();
    let refused = |hub: &StorageMemory| -> Vec<RetryFailure> {
        let refuses = |why: &RetryFailure| !hub.allows_another_try(*why);
        FAILURES.into_iter().filter(refuses).collect()
    };
    assert_eq!(
        refused(&hub),
        [RetryFailure::HostNotFound, RetryFailure::NoToken]
    );
    hub.token_came();
    assert_eq!(refused(&hub), [RetryFailure::HostNotFound]);

    let hub = StorageMemory::default();
    hub.name_was_found();
    assert_eq!(refused(&hub), [RetryFailure::NoToken]);
}

/// The moment so many seconds after the beginning, with a limit of 100.
fn at(moment: u64) -> RequestTime {
    RequestTime {
        elapsed: seconds(moment),
        left: Some(seconds(100_u64.saturating_sub(moment))),
        is_optional: false,
    }
}

/// A request whose strategy is being asked for the first wait.
fn asked() -> RequestSteps {
    let mut steps = RequestSteps::new(1, RequestKind::ReadFile);
    steps.ready(at(0));
    assert_eq!(steps.step(), RequestStep::AskWaitBefore);
    steps
}

/// A request whose first try is under way.
fn sent() -> RequestSteps {
    let mut steps = asked();
    steps.granted(Some(Duration::ZERO), at(0));
    steps.wait_is_over(at(0));
    steps.may_go(true, at(0));
    assert_eq!(steps.step(), RequestStep::Send);
    steps
}

/// The strategy has been told, and room and a token are there again.
fn told_and_ready(steps: &mut RequestSteps, now: RequestTime) {
    steps.told(now);
    assert_eq!(steps.step(), RequestStep::Prepare);
    steps.ready(now);
}

/// A request whose strategy has said no to a first try, and has yet to be told of it.
fn denied() -> RequestSteps {
    let mut steps = asked();
    steps.granted(Some(Duration::ZERO), at(0));
    steps.wait_is_over(at(0));
    steps.may_go(false, at(0));
    assert_eq!(steps.step(), RequestStep::TellEnded(TryResult::Abandoned));
    steps
}

fn end_of(steps: &RequestSteps) -> RequestEnd {
    let RequestStep::Done(end) = steps.step() else {
        panic!("not over: {:?}", steps.step());
    };
    end
}

/// The same moment, while the answer is optional.
fn optional_at(moment: u64) -> RequestTime {
    RequestTime {
        is_optional: true,
        ..at(moment)
    }
}

/// While the old token is still good, whatever holds the new one up ends its fetch (decision 0107).
#[test]
fn an_optional_answer_is_done_without_after_any_trouble() {
    let mut wait = asked();
    wait.granted(Some(seconds(1)), optional_at(0));
    let mut no = asked();
    no.granted(Some(Duration::ZERO), optional_at(0));
    no.wait_is_over(optional_at(0));
    no.may_go(false, optional_at(0));
    let hub = StorageMemory::default();
    hub.token_came();
    let mut failure = sent();
    failure.try_failed(failed(RetryFailure::NoToken), &hub, optional_at(1));

    for (mut steps, told, tries, last_failure) in [
        (wait, TryResult::Abandoned, 0, None),
        (no, TryResult::Abandoned, 0, None),
        (failure, TryResult::Failed, 1, Some(RetryFailure::NoToken)),
    ] {
        assert_eq!(steps.step(), RequestStep::TellEnded(told));

        steps.told(optional_at(1));

        let end = end_of(&steps);
        assert_eq!(
            (end.reason, end.tries, end.last_failure),
            (EndReason::NotNeeded, tries, last_failure)
        );
    }
}

/// No wait is no trouble. The try goes out.
#[test]
fn an_optional_answer_that_nobody_holds_back_is_asked_for() {
    let mut steps = asked();

    steps.granted(Some(Duration::ZERO), optional_at(0));
    steps.wait_is_over(optional_at(0));
    steps.may_go(true, optional_at(0));

    assert_eq!(steps.step(), RequestStep::Send);
}

/// The old token has run out during the try. From then on, the request is like any other.
#[test]
fn an_answer_that_is_needed_by_now_is_tried_for_again() {
    let hub = StorageMemory::default();
    hub.token_came();
    let mut steps = asked();
    steps.granted(Some(Duration::ZERO), optional_at(0));
    steps.wait_is_over(optional_at(0));
    steps.may_go(true, optional_at(0));
    steps.try_failed(failed(RetryFailure::NoToken), &hub, at(1));

    told_and_ready(&mut steps, at(1));

    assert_eq!(steps.step(), RequestStep::AskWaitBefore);
    assert_eq!(steps.context().failed_tries, 1);
}

/// The strategy allows no try. The old token is still good, and nobody has to hear of a refusal (decision 0107, point 3). It is so too if
/// the limit has passed during the call, as for any refusal.
#[test]
fn no_try_for_an_optional_answer_is_no_refusal() {
    let too_late = RequestTime {
        left: Some(Duration::ZERO),
        ..optional_at(1)
    };
    for now in [optional_at(0), too_late] {
        let mut steps = asked();

        steps.granted(None, now);

        assert_eq!(end_of(&steps).reason, EndReason::NotNeeded);
    }
}

/// An attempt could use up all the time that the request has left (decision 0107, point 4).
#[test]
fn nobody_is_asked_for_an_optional_answer_with_little_time_left() {
    let ready = |left, is_optional| {
        let mut steps = RequestSteps::new(1, RequestKind::GetToken);
        steps.ready(RequestTime {
            left: Some(Duration::from_millis(left)),
            is_optional,
            ..at(0)
        });
        steps
    };
    assert_eq!(LONGEST_OPTIONAL_TRY, seconds(30));

    assert_eq!(end_of(&ready(30_000, true)).reason, EndReason::NotNeeded);
    assert_eq!(ready(30_001, true).step(), RequestStep::AskWaitBefore);
    assert_eq!(ready(30_000, false).step(), RequestStep::AskWaitBefore);
    // Then it is the limit that has ended the request.
    assert_eq!(end_of(&ready(0, true)).reason, EndReason::TimeIsUp);
}

/// The try has failed just when the time was up. So it is the limit that ends the request.
#[test]
fn a_limit_goes_before_trouble_with_an_optional_answer() {
    let hub = StorageMemory::default();
    hub.token_came();
    let mut steps = sent();
    let last = RequestTime {
        left: Some(Duration::ZERO),
        ..optional_at(1)
    };
    steps.try_failed(failed(RetryFailure::NoToken), &hub, last);

    steps.told(last);

    assert_eq!(end_of(&steps).reason, EndReason::TimeIsUp);
}

/// The limit has passed while the strategy thought about a wait. That goes before the wait that it asks for.
#[test]
fn a_limit_that_passes_during_the_call_goes_before_the_wait_for_an_optional_answer() {
    let mut steps = asked();

    steps.granted(Some(seconds(1)), optional_at(100));

    assert_eq!(steps.step(), RequestStep::TellEnded(TryResult::Abandoned));
    steps.told(optional_at(100));
    assert_eq!(end_of(&steps).reason, EndReason::TimeIsUp);
}

/// The same for a no.
#[test]
fn a_limit_that_passes_during_the_call_goes_before_the_no_for_an_optional_answer() {
    let mut steps = asked();
    steps.granted(Some(Duration::ZERO), optional_at(0));
    steps.wait_is_over(optional_at(0));

    steps.may_go(false, optional_at(100));

    assert_eq!(steps.step(), RequestStep::TellEnded(TryResult::Abandoned));
    steps.told(optional_at(100));
    assert_eq!(end_of(&steps).reason, EndReason::TimeIsUp);
}

/// It is the program that ends the request, and not the trouble.
#[test]
fn a_cancellation_goes_before_trouble_with_an_optional_answer() {
    let hub = StorageMemory::default();
    hub.token_came();
    let mut steps = sent();
    steps.try_failed(failed(RetryFailure::NoToken), &hub, optional_at(1));
    steps.stop(Stop::Cancelled, optional_at(1));

    steps.told(optional_at(1));

    assert_eq!(end_of(&steps).reason, EndReason::Cancelled);
}

/// A token can run out during a try or a pause. The strategy is not asked before there is a new one (decision 0090, point 5).
#[test]
fn a_token_that_is_gone_before_the_next_question_is_missed_there() {
    let mut after_failure = sent();
    after_failure.try_failed(busy(None), &StorageMemory::default(), at(1));
    after_failure.told(at(1));
    let mut after_no = denied();
    after_no.told(at(1));
    after_no.pause_is_over(at(1));

    for (mut steps, tries) in [(after_failure, 1), (after_no, 0)] {
        assert_eq!(steps.step(), RequestStep::Prepare);

        steps.has_no_token(WhyNoToken::Refused, at(2));

        let end = end_of(&steps);
        let reason = EndReason::NoToken(WhyNoToken::Refused);
        assert_eq!((end.reason, end.tries), (reason, tries));
    }
}

/// The strategy hears of a try also if another one follows. Only what ends the request decides anything about it.
#[test]
fn an_end_is_decided_before_the_strategy_hears_of_it() {
    let hub = StorageMemory::default();
    let mut steps = RequestSteps::new(1, RequestKind::ListFiles);
    steps.ready(at(0));
    steps.granted(Some(seconds(0)), at(0));
    steps.wait_is_over(at(0));
    steps.may_go(true, at(0));
    steps.try_failed(busy(None), &hub, at(1));
    assert_eq!(steps.step(), RequestStep::TellEnded(TryResult::Failed));
    assert!(!steps.is_ending());

    steps.told(at(1));
    steps.ready(at(1));
    let too_little = RequestTime {
        left: Some(seconds(5)),
        ..at(1)
    };
    steps.granted(Some(seconds(10)), too_little);
    assert_eq!(steps.step(), RequestStep::TellEnded(TryResult::Abandoned));
    assert!(steps.is_ending());
    steps.told(at(1));
    assert_eq!(end_of(&steps).reason, EndReason::WaitTooLong);
    assert!(steps.is_ending());
}

/// The strategy was asked about the token, and not about this request. A wait that this request was granted is still owed its result.
#[test]
fn a_panic_about_the_token_ends_the_request_before_a_question_and_after_a_wait() {
    let begun = || RequestSteps::new(1, RequestKind::ListFiles);

    let mut before = begun();
    before.panicked(at(1));
    assert_eq!(end_of(&before).reason, EndReason::StrategyPanicked);

    let mut after = begun();
    after.ready(at(0));
    after.granted(Some(seconds(1)), at(0));
    after.panicked(at(1));
    assert_eq!(after.step(), RequestStep::TellEnded(TryResult::Abandoned));
    after.told(at(1));
    assert_eq!(end_of(&after).reason, EndReason::StrategyPanicked);
}

/// There is no pause then, and no new round.
#[test]
fn a_stop_while_a_no_is_told_ends_the_request() {
    for (stop, reason) in [
        (Stop::Limit, EndReason::TimeIsUp),
        (Stop::Cancelled, EndReason::Cancelled),
    ] {
        let mut steps = denied();
        steps.stop(stop, at(1));

        steps.told(at(1));

        assert_eq!(end_of(&steps).reason, reason);
    }
}

/// The program cancels and the limit passes during one call of the strategy, in either order.
#[test]
fn a_cancellation_and_the_limit_during_one_call_are_a_cancellation() {
    for stops in [
        [Stop::Limit, Stop::Cancelled],
        [Stop::Cancelled, Stop::Limit],
    ] {
        let mut waits = asked();
        let mut may_send = asked();
        may_send.granted(Some(Duration::ZERO), at(0));
        may_send.wait_is_over(at(0));
        let mut told = denied();
        for steps in [&mut waits, &mut may_send, &mut told] {
            for stop in stops {
                steps.stop(stop, at(100));
            }
        }

        waits.granted(Some(Duration::ZERO), at(100));
        waits.told(at(100));
        may_send.may_go(true, at(100));
        may_send.told(at(100));
        told.told(at(100));

        for steps in [waits, may_send, told] {
            assert_eq!(end_of(&steps).reason, EndReason::Cancelled);
        }
    }
}

/// The request has failed when the try has, and not when the strategy has been told (decision 0093, point 5).
#[test]
fn a_failure_without_any_time_left_ends_the_request_then() {
    let mut steps = sent();
    steps.try_failed(busy(None), &StorageMemory::default(), at(100));
    assert_eq!(steps.step(), RequestStep::TellEnded(TryResult::Failed));

    steps.told(at(102));

    let end = end_of(&steps);
    assert_eq!(
        (end.reason, end.elapsed),
        (EndReason::TimeIsUp, seconds(100))
    );
}

/// With a limit, a request ends whatever the strategy says \[P11\]. Here it says no for ever.
#[test]
fn with_a_strategy_that_always_says_no_the_limit_ends_the_request() {
    // Without a pause, the loop would not end.
    assert_eq!(PAUSE_AFTER_NO, Duration::from_millis(100));
    let mut steps = asked();
    let mut now = Duration::ZERO;
    let mut count = 0;
    while steps.step() == RequestStep::AskWaitBefore {
        let time = |now: Duration| RequestTime {
            elapsed: now,
            left: Some(seconds(1).saturating_sub(now)),
            is_optional: false,
        };
        count += 1;
        steps.granted(Some(Duration::ZERO), time(now));
        steps.wait_is_over(time(now));
        steps.may_go(false, time(now));
        steps.told(time(now));
        assert_eq!(steps.step(), RequestStep::Pause);
        now += PAUSE_AFTER_NO;
        steps.pause_is_over(time(now));
        if steps.step() == RequestStep::Prepare {
            steps.ready(time(now));
        }
    }

    assert_eq!(count, 10);
    assert_eq!(end_of(&steps).reason, EndReason::TimeIsUp);
}

#[test]
fn a_wait_has_to_end_before_the_limit() {
    let mut steps = asked();
    let almost = seconds(100) - Duration::from_nanos(1);
    steps.granted(Some(almost), at(0));
    assert_eq!(steps.step(), RequestStep::Wait(almost));

    let mut steps = asked();
    steps.granted(Some(seconds(100)), at(0));
    assert_eq!(steps.step(), RequestStep::TellEnded(TryResult::Abandoned));
    steps.told(at(0));
    assert_eq!(end_of(&steps).reason, EndReason::WaitTooLong);
}

/// The call cannot be interrupted. What it grants still gets its end, and nothing is waited for.
#[test]
fn a_cancellation_during_a_question_counts_when_the_call_returns() {
    let mut steps = asked();
    steps.stop(Stop::Cancelled, at(0));
    assert_eq!(steps.step(), RequestStep::AskWaitBefore);

    steps.granted(Some(seconds(10)), at(1));

    assert_eq!(steps.step(), RequestStep::TellEnded(TryResult::Abandoned));
    steps.told(at(1));
    assert_eq!(end_of(&steps).reason, EndReason::Cancelled);
}

/// Nobody has told the machine that the time is up. It sees that itself, and the strategy is not asked any more.
#[test]
fn the_time_is_looked_at_before_each_question() {
    let mut late = RequestSteps::new(1, RequestKind::ReadFile);
    late.ready(at(100));
    assert_eq!(end_of(&late).reason, EndReason::TimeIsUp);

    let mut overslept = asked();
    overslept.granted(Some(seconds(99)), at(0));
    let before = *overslept.context();
    overslept.wait_is_over(at(100));
    assert_eq!(
        overslept.step(),
        RequestStep::TellEnded(TryResult::Abandoned)
    );
    assert_eq!(*overslept.context(), before);
    overslept.told(at(100));
    assert_eq!(end_of(&overslept).reason, EndReason::TimeIsUp);
}

/// Here too, nobody has told the machine that the time is up.
#[test]
fn the_time_is_looked_at_after_each_call_and_each_pause() {
    let mut allowed = asked();
    allowed.granted(Some(Duration::ZERO), at(0));
    allowed.wait_is_over(at(0));
    allowed.may_go(true, at(100));
    assert_eq!(allowed.step(), RequestStep::TellEnded(TryResult::Abandoned));
    allowed.told(at(100));

    let mut after_failure = sent();
    after_failure.try_failed(busy(None), &StorageMemory::default(), at(1));
    after_failure.told(at(100));

    let mut after_no = denied();
    after_no.told(at(100));

    let mut after_pause = denied();
    after_pause.told(at(1));
    assert_eq!(after_pause.step(), RequestStep::Pause);
    after_pause.pause_is_over(at(100));

    for steps in [allowed, after_failure, after_no, after_pause] {
        let end = end_of(&steps);
        assert_eq!(
            (end.reason, end.elapsed),
            (EndReason::TimeIsUp, seconds(100))
        );
    }
}

/// The call takes time too. What is left counts from its end.
#[test]
fn a_wait_that_fitted_when_the_question_began_can_be_too_long_after_it() {
    let mut steps = asked();

    steps.granted(Some(seconds(98)), at(2));

    assert_eq!(steps.step(), RequestStep::TellEnded(TryResult::Abandoned));
    steps.told(at(2));
    let end = end_of(&steps);
    assert_eq!(
        (end.reason, end.elapsed),
        (EndReason::WaitTooLong, seconds(2))
    );
}

/// The strategy has given up, and the error says so.
#[test]
fn a_refusal_counts_also_if_the_limit_has_passed_meanwhile() {
    for is_told in [true, false] {
        let mut steps = asked();
        if is_told {
            steps.stop(Stop::Limit, at(100));
        }

        steps.granted(None, at(101));

        assert_eq!(end_of(&steps).reason, EndReason::Refused);
    }
}

#[test]
fn a_limit_after_a_cancellation_changes_nothing() {
    let mut steps = asked();
    steps.stop(Stop::Cancelled, at(99));
    steps.stop(Stop::Limit, at(100));

    steps.granted(None, at(101));

    assert_eq!(end_of(&steps).reason, EndReason::Cancelled);
}

/// A request that has ended so, after one second.
fn ended_with(reason: EndReason) -> RequestSteps {
    let is_not_sent = matches!(reason, EndReason::Refused | EndReason::WaitTooLong);
    let mut steps = if is_not_sent { asked() } else { sent() };
    let hub = StorageMemory::default();
    match reason {
        EndReason::TimeIsUp => steps.stop(Stop::Limit, at(1)),
        EndReason::WaitTooLong => steps.granted(Some(seconds(200)), at(1)),
        EndReason::Refused => steps.granted(None, at(1)),
        EndReason::Failed => steps.try_failed(failed(RetryFailure::NoToken), &hub, at(1)),
        EndReason::Answered => steps.answer_came(at(1)),
        EndReason::StrategyPanicked => {
            steps.answer_came(at(1));
            steps.panicked(at(1));
        }
        EndReason::GivenUp => {
            steps.try_failed(busy(None), &hub, at(1));
            told_and_ready(&mut steps, at(1));
            steps.granted(None, at(1));
        }
        EndReason::NoToken(why) => {
            steps.try_failed(busy(None), &hub, at(1));
            told_and_ready(&mut steps, at(1));
            steps.granted(Some(seconds(1)), at(1));
            steps.has_no_token(why, at(2));
        }
        EndReason::NotNeeded => steps.try_failed(busy(None), &hub, optional_at(1)),
        EndReason::Cancelled => steps.stop(Stop::Cancelled, at(1)),
    }
    if matches!(steps.step(), RequestStep::TellEnded(_)) {
        steps.told(at(3));
    }
    steps
}

/// The program drops the stream before it has taken the end \[P19\]. How long the request took does not change.
#[test]
fn a_cancellation_after_the_end_goes_before_every_error_but_a_panic() {
    for (reason, is_hidden) in [
        (EndReason::TimeIsUp, true),
        (EndReason::WaitTooLong, true),
        (EndReason::Refused, true),
        (EndReason::GivenUp, true),
        (EndReason::Failed, true),
        (EndReason::NoToken(WhyNoToken::GivenUp), true),
        (EndReason::NoToken(WhyNoToken::StrategyPanicked), true),
        (EndReason::NotNeeded, true),
        (EndReason::Answered, false),
        (EndReason::StrategyPanicked, false),
    ] {
        let mut steps = ended_with(reason);
        let before = end_of(&steps);
        assert_eq!(before.reason, reason);

        steps.stop(Stop::Cancelled, at(50));

        let reason = if is_hidden {
            EndReason::Cancelled
        } else {
            reason
        };
        assert_eq!(end_of(&steps), RequestEnd { reason, ..before });
    }
}

#[test]
fn a_cancellation_while_a_last_failure_is_told_goes_first() {
    let mut steps = sent();
    let failure = failed(RetryFailure::HostNotFound);
    steps.try_failed(failure, &StorageMemory::default(), at(1));
    steps.stop(Stop::Cancelled, at(1));

    steps.told(at(2));

    assert_eq!(
        end_of(&steps),
        RequestEnd {
            reason: EndReason::Cancelled,
            elapsed: seconds(1),
            tries: 1,
            last_failure: Some(RetryFailure::HostNotFound),
        }
    );
}

/// The first cause counts: the limit, a failure after which there is no other try, or a panic of `may_send`.
#[test]
fn a_panic_of_ended_does_not_take_the_place_of_an_earlier_end() {
    let mut limit = sent();
    limit.stop(Stop::Limit, at(100));
    let mut last_failure = sent();
    let failure = failed(RetryFailure::NoToken);
    last_failure.try_failed(failure, &StorageMemory::default(), at(1));
    let mut panicked = asked();
    panicked.granted(Some(Duration::ZERO), at(0));
    panicked.wait_is_over(at(0));
    panicked.panicked(at(1));

    for (mut steps, reason, elapsed) in [
        (limit, EndReason::TimeIsUp, 100),
        (last_failure, EndReason::Failed, 1),
        (panicked, EndReason::StrategyPanicked, 1),
    ] {
        steps.panicked(at(101));

        let end = end_of(&steps);
        assert_eq!((end.reason, end.elapsed), (reason, seconds(elapsed)));
    }
}

/// The strategy hears what is left of storage's wait at each question. After a failure that brought neither a wait nor a status, both
/// are gone.
#[test]
fn storages_wait_and_status_are_those_of_the_last_failure() {
    let hub = StorageMemory::default();
    let mut steps = sent();
    steps.try_failed(busy(Some(seconds(10))), &hub, at(1));
    told_and_ready(&mut steps, at(1));
    assert_eq!(steps.context().last_failure, Some(RetryFailure::Busy));
    assert_eq!(steps.context().http_status, Some(503));
    assert_eq!(steps.context().requested_wait, Some(seconds(10)));
    assert_eq!(steps.context().time_left, Some(seconds(99)));

    steps.granted(Some(seconds(4)), at(1));
    steps.wait_is_over(at(5));
    assert_eq!(steps.context().requested_wait, Some(seconds(6)));
    assert_eq!(steps.context().elapsed, seconds(5));

    steps.may_go(true, at(5));
    let broken_off = TryFailure {
        http_status: Some(200),
        ..failed(RetryFailure::BrokenOff)
    };
    steps.try_failed(broken_off, &hub, at(7));
    told_and_ready(&mut steps, at(7));
    assert_eq!(steps.context().last_failure, Some(RetryFailure::BrokenOff));
    assert_eq!(steps.context().failed_tries, 2);
    assert_eq!(steps.context().http_status, None);
    assert_eq!(steps.context().requested_wait, None);
}

#[test]
fn storages_wait_that_has_passed_is_none() {
    for wait in [2, 3] {
        let mut steps = sent();
        let failure = busy(Some(seconds(2)));
        steps.try_failed(failure, &StorageMemory::default(), at(1));
        told_and_ready(&mut steps, at(1));
        steps.granted(Some(seconds(wait)), at(1));

        steps.wait_is_over(at(1 + wait));

        assert_eq!(steps.context().requested_wait, None);
    }
}

#[test]
fn the_longest_wait_that_storage_can_ask_for_does_not_overflow() {
    let mut steps = sent();
    let failure = busy(Some(Duration::MAX));
    steps.try_failed(failure, &StorageMemory::default(), at(1));

    told_and_ready(&mut steps, at(1));
    assert_eq!(steps.context().requested_wait, Some(Duration::MAX));

    steps.granted(Some(seconds(1)), at(1));
    steps.wait_is_over(at(2));
    let left = Duration::MAX - seconds(1);
    assert_eq!(steps.context().requested_wait, Some(left));
}
