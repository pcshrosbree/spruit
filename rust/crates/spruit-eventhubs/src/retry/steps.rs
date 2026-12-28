//! The order in which a request asks its strategy, waits, is sent and ends (decisions 0085, 0086, 0090 and 0093).

use std::time::Duration;

use super::{RequestKind, RetryContext, RetryFailure, StorageMemory, TryResult};

/// What is to be done next for a request.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum RequestStep {
    /// See to it that it has the room and the token that it needs. This comes before each question for a wait, since a token can run out during a try.
    Prepare,
    /// Ask the strategy how long to wait.
    AskWaitBefore,
    /// Wait so long, and see to it that the token is still good then.
    Wait(Duration),
    /// Ask the strategy whether the try may go out.
    AskMaySend,
    /// Send it. That happens at once, before anything else is told: the try counts from here on.
    Send,
    /// Tell the strategy what came of the wait that it granted.
    TellEnded(TryResult),
    /// Wait for [`PAUSE_AFTER_NO`].
    Pause,
    /// Nothing. It ended so.
    Done(RequestEnd),
}

/// So that a strategy that always says no keeps no processor busy.
pub(crate) const PAUSE_AFTER_NO: Duration = Duration::from_millis(100);

/// So long a try can last while nobody needs the answer yet. A request with no more time than that does not begin one (decision 0107).
pub(super) const LONGEST_OPTIONAL_TRY: Duration = Duration::from_secs(30);

/// The time of a request at one moment.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct RequestTime {
    /// Since it began.
    pub(crate) elapsed: Duration,
    /// Until its limit. `None` if it has none, and zero once it is over.
    pub(crate) left: Option<Duration>,
    /// At this moment, it goes on without the answer if there is any trouble: a new token is fetched while the old one is still good. Once
    /// that has run out, the same request is like any other.
    pub(crate) is_optional: bool,
}

/// Why a request with all its tries is over.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum EndReason {
    /// The service has answered.
    Answered,
    /// The last try failed in a way that allows no other one.
    Failed,
    /// The strategy gave up before any try.
    Refused,
    /// The strategy gave up after a failed try.
    GivenUp,
    /// The limit is over.
    TimeIsUp,
    /// The wait that the strategy chose does not end before the limit.
    WaitTooLong,
    /// A token that the request needs before a try did not come.
    NoToken(WhyNoToken),
    /// It goes on without what this request was to bring: a new token, while the old one is still good. One try has failed, the
    /// strategy has held it back, or there was too little time for a try (decision 0107).
    NotNeeded,
    /// The strategy panicked.
    StrategyPanicked,
    /// The program has dropped the stream.
    Cancelled,
}

/// What ended the request for the token (decision 0093, points 20 and 22).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum WhyNoToken {
    /// The strategy gave up before the credential was asked.
    Refused,
    /// The strategy gave up after the credential had failed.
    GivenUp,
    /// The credential failed, and could not be asked again.
    Failed,
    /// The strategy panicked, and another request that waited for the same token passes the panic on.
    StrategyPanicked,
}

/// How a request ended.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct RequestEnd {
    pub(crate) reason: EndReason,
    /// How long it took.
    pub(crate) elapsed: Duration,
    /// How many tries went out.
    pub(crate) tries: u64,
    /// Why the last failed try failed. `None` if none has.
    pub(crate) last_failure: Option<RetryFailure>,
}

/// Why a request has to stop before it has an answer.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Stop {
    /// The time is up.
    Limit,
    /// The program has dropped the stream.
    Cancelled,
}

/// Why a try failed, and what came with it.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct TryFailure {
    pub(crate) why: RetryFailure,
    pub(crate) http_status: Option<u16>,
    /// How long storage asks to wait.
    pub(crate) requested_wait: Option<Duration>,
}

/// It is told what has happened and says what is to be done next. It has no clock, waits for nothing and calls nobody.
///
/// While the strategy is being asked, only [`stop`](Self::stop) may come, since Spruit cannot interrupt it: the stop is kept, and
/// counts when the call has returned.
#[derive(Debug)]
pub(crate) struct RequestSteps {
    step: RequestStep,
    /// What the strategy is told with the next call.
    context: RetryContext,
    failed_tries: u64,
    tries: u64,
    last_failure: Option<TryFailure>,
    /// When the last try failed, counted from the request's beginning.
    failed_at: Duration,
    /// A stop that came. A cancellation goes before the end of the limit.
    stop: Option<Stop>,
    /// How the request will have ended once the strategy has been told of its last wait.
    end: Option<RequestEnd>,
}

impl RequestSteps {
    pub(crate) fn new(request_number: u64, kind: RequestKind) -> Self {
        Self {
            step: RequestStep::Prepare,
            context: RetryContext {
                request_number,
                kind,
                failed_tries: 0,
                last_failure: None,
                http_status: None,
                elapsed: Duration::ZERO,
                time_left: None,
                requested_wait: None,
            },
            failed_tries: 0,
            tries: 0,
            last_failure: None,
            failed_at: Duration::ZERO,
            stop: None,
            end: None,
        }
    }

    /// What to do now.
    pub(crate) fn step(&self) -> RequestStep {
        self.step
    }

    /// It is decided how the request ends. The strategy may still have to hear of it.
    pub(crate) fn is_ending(&self) -> bool {
        self.end.is_some() || matches!(self.step, RequestStep::Done(_))
    }

    /// What the strategy is told with the next call.
    pub(crate) fn context(&self) -> &RetryContext {
        &self.context
    }

    /// The room and the token that it needs are there.
    pub(crate) fn ready(&mut self, now: RequestTime) {
        debug_assert_eq!(self.step, RequestStep::Prepare);
        let has_little_time = now.left.is_some_and(|left| left <= LONGEST_OPTIONAL_TRY);
        if self.stop_at(now).is_none() && now.is_optional && has_little_time {
            self.close(EndReason::NotNeeded, now);
            return;
        }
        self.ask(RequestStep::AskWaitBefore, now);
    }

    /// The token did not come, before a question or after a wait.
    pub(crate) fn has_no_token(&mut self, why: WhyNoToken, now: RequestTime) {
        debug_assert!(matches!(
            self.step,
            RequestStep::Prepare | RequestStep::Wait(_)
        ));
        self.finish(EndReason::NoToken(why), now);
    }

    /// The strategy has said how long to wait. `None` gives the request up.
    pub(crate) fn granted(&mut self, wait: Option<Duration>, now: RequestTime) {
        debug_assert_eq!(self.step, RequestStep::AskWaitBefore);
        let Some(wait) = wait else {
            // Nothing was granted, so nothing is owed. It counts also if the limit has passed meanwhile.
            let gave_up = if now.is_optional {
                EndReason::NotNeeded
            } else if self.tries == 0 {
                EndReason::Refused
            } else {
                EndReason::GivenUp
            };
            self.close(gave_up, now);
            return;
        };
        self.step = RequestStep::Wait(wait);
        if let Some(stop) = self.stop_at(now) {
            self.finish(stop, now);
        } else if now.is_optional && !wait.is_zero() {
            self.finish(EndReason::NotNeeded, now);
        } else if now.left.is_some_and(|left| wait >= left) {
            self.finish(EndReason::WaitTooLong, now);
        }
    }

    /// The wait is over, and the token is good.
    pub(crate) fn wait_is_over(&mut self, now: RequestTime) {
        debug_assert!(matches!(self.step, RequestStep::Wait(_)));
        self.ask(RequestStep::AskMaySend, now);
    }

    /// The strategy has said whether the try may go out.
    pub(crate) fn may_go(&mut self, yes: bool, now: RequestTime) {
        debug_assert_eq!(self.step, RequestStep::AskMaySend);
        if let Some(stop) = self.stop_at(now) {
            self.finish(stop, now);
        } else if yes {
            self.tries = self.tries.saturating_add(1);
            self.step = RequestStep::Send;
        } else if now.is_optional {
            self.finish(EndReason::NotNeeded, now);
        } else {
            self.step = RequestStep::TellEnded(TryResult::Abandoned);
        }
    }

    /// The service has answered. That counts, also if the time is up by now or the program has cancelled.
    pub(crate) fn answer_came(&mut self, now: RequestTime) {
        debug_assert_eq!(self.step, RequestStep::Send);
        self.end = Some(self.end_of(EndReason::Answered, now));
        self.step = RequestStep::TellEnded(TryResult::Answered);
    }

    /// The try has failed. That counts as an answer does.
    pub(crate) fn try_failed(
        &mut self,
        failure: TryFailure,
        hub: &StorageMemory,
        now: RequestTime,
    ) {
        debug_assert_eq!(self.step, RequestStep::Send);
        self.failed_tries = self.failed_tries.saturating_add(1);
        self.last_failure = Some(failure);
        self.failed_at = now.elapsed;
        if !hub.allows_another_try(failure.why) {
            self.end = Some(self.end_of(EndReason::Failed, now));
        } else if let Some(stop) = self.stop_at(now) {
            // Without any time left, the request has failed here, and not only once the strategy has been told.
            self.end = Some(self.end_of(stop, now));
        } else if now.is_optional {
            self.end = Some(self.end_of(EndReason::NotNeeded, now));
        }
        self.step = RequestStep::TellEnded(TryResult::Failed);
    }

    /// The strategy has been told.
    pub(crate) fn told(&mut self, now: RequestTime) {
        debug_assert!(matches!(self.step, RequestStep::TellEnded(_)));
        if let Some(end) = self.end {
            self.close_with(end);
        } else if self.step == RequestStep::TellEnded(TryResult::Abandoned) {
            self.go_on_with(RequestStep::Pause, now);
        } else {
            self.go_on_with(RequestStep::Prepare, now);
        }
    }

    /// The pause after a no is over.
    pub(crate) fn pause_is_over(&mut self, now: RequestTime) {
        debug_assert_eq!(self.step, RequestStep::Pause);
        self.go_on_with(RequestStep::Prepare, now);
    }

    /// The time is up, or the program has cancelled. During a call to the strategy, this is only kept. If the request has ended with an
    /// error, a cancellation still goes before that, as long as the program has not taken the end.
    pub(crate) fn stop(&mut self, stop: Stop, now: RequestTime) {
        if self.stop != Some(Stop::Cancelled) {
            self.stop = Some(stop);
        }
        match self.step {
            RequestStep::AskWaitBefore | RequestStep::AskMaySend | RequestStep::TellEnded(_) => {}
            RequestStep::Done(end) => self.close_with(end),
            RequestStep::Prepare
            | RequestStep::Wait(_)
            | RequestStep::Send
            | RequestStep::Pause => self.finish(reason_of(stop), now),
        }
    }

    /// The strategy has panicked: when this request asked it, or when it was asked about the token that this request waits for. If it does
    /// so twice, the first panic stays.
    pub(crate) fn panicked(&mut self, now: RequestTime) {
        debug_assert!(!matches!(
            self.step,
            RequestStep::Send | RequestStep::Pause | RequestStep::Done(_)
        ));
        let end = self.end_of(EndReason::StrategyPanicked, now);
        match self.step {
            RequestStep::Wait(_) | RequestStep::AskMaySend => {
                self.end = Some(end);
                self.step = RequestStep::TellEnded(TryResult::Abandoned);
            }
            RequestStep::TellEnded(_) => {
                // An answer does not hide it. Whatever else has ended the request came first.
                let first = self.end.filter(|end| end.reason != EndReason::Answered);
                self.close_with(first.unwrap_or(end));
            }
            RequestStep::Prepare
            | RequestStep::AskWaitBefore
            | RequestStep::Send
            | RequestStep::Pause
            | RequestStep::Done(_) => self.close_with(end),
        }
    }

    /// Goes on, unless the request has to stop here.
    fn go_on_with(&mut self, step: RequestStep, now: RequestTime) {
        if let Some(stop) = self.stop_at(now) {
            self.finish(stop, now);
        } else {
            self.step = step;
        }
    }

    /// Asks, unless the request has to stop here.
    fn ask(&mut self, question: RequestStep, now: RequestTime) {
        self.go_on_with(question, now);
        if self.step != question {
            // The strategy hears of its last wait with the values of the last question.
            return;
        }
        // What is left of storage's wait. The time that has passed is taken from it, so nothing can overflow.
        let passed = now.elapsed.saturating_sub(self.failed_at);
        let requested = self.last_failure.and_then(|failure| failure.requested_wait);
        self.context = RetryContext {
            failed_tries: self.failed_tries,
            last_failure: self.last_failure.map(|failure| failure.why),
            http_status: self.last_failure.and_then(status_to_tell),
            elapsed: now.elapsed,
            time_left: now.left,
            requested_wait: requested
                .map(|wait| wait.saturating_sub(passed))
                .filter(|left| !left.is_zero()),
            ..self.context
        };
    }

    fn stop_at(&self, now: RequestTime) -> Option<EndReason> {
        let is_up = now.left == Some(Duration::ZERO);
        self.stop
            .map(reason_of)
            .or_else(|| is_up.then_some(EndReason::TimeIsUp))
    }

    /// Ends the request. A wait that was granted gets its result first.
    fn finish(&mut self, reason: EndReason, now: RequestTime) {
        if matches!(
            self.step,
            RequestStep::Wait(_) | RequestStep::AskMaySend | RequestStep::Send
        ) {
            self.end = Some(self.end_of(reason, now));
            self.step = RequestStep::TellEnded(TryResult::Abandoned);
        } else {
            self.close(reason, now);
        }
    }

    fn close(&mut self, reason: EndReason, now: RequestTime) {
        self.close_with(self.end_of(reason, now));
    }

    /// A cancellation goes before any other error, as long as that has not come out. An answer stays, and so does a panic of the
    /// strategy. The request was over when it was over.
    fn close_with(&mut self, end: RequestEnd) {
        let stays = matches!(
            end.reason,
            EndReason::Answered | EndReason::StrategyPanicked
        );
        let reason = if self.stop == Some(Stop::Cancelled) && !stays {
            EndReason::Cancelled
        } else {
            end.reason
        };
        self.step = RequestStep::Done(RequestEnd { reason, ..end });
    }

    fn end_of(&self, reason: EndReason, now: RequestTime) -> RequestEnd {
        RequestEnd {
            reason,
            elapsed: now.elapsed,
            tries: self.tries,
            last_failure: self.last_failure.map(|failure| failure.why),
        }
    }
}

fn reason_of(stop: Stop) -> EndReason {
    match stop {
        Stop::Limit => EndReason::TimeIsUp,
        Stop::Cancelled => EndReason::Cancelled,
    }
}

/// An answer that broke off can have a status too. That says nothing of the failure.
fn status_to_tell(failure: TryFailure) -> Option<u16> {
    match failure.why {
        RetryFailure::Busy | RetryFailure::ServerError => failure.http_status,
        RetryFailure::NoConnection
        | RetryFailure::HostNotFound
        | RetryFailure::NoToken
        | RetryFailure::NoAnswer
        | RetryFailure::BrokenOff => None,
    }
}
