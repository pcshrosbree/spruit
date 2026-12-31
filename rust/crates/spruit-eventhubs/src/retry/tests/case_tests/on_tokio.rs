//! The same cases through the task that runs a request, on tokio's paused clock.
//!
//! The strategy and storage play their parts from the case. The clock moves by itself to the next moment at which something is due, once
//! nothing else can run.

use std::future::{self, Future};
use std::panic;
use std::pin::pin;
use std::sync::{Arc, Mutex};
use std::task::{Context, Waker};

use tokio::sync::Notify;
use tokio::time::{self, Instant};

use super::*;
use crate::retry::clock::TimeLimit;
use crate::retry::programs_own::Shared;
use crate::retry::run::{NotReady, Request, RequestError, RunningRequest, Sender, start};
use crate::retry::silence::Hearing;
use crate::retry::steps::WhyNoToken;
use crate::retry::strategy::RetryStrategy;

/// More often than any task of a case has to run before it waits for the clock.
const OFTEN: usize = 20;

/// Moves the clock on at once, also from inside a call that cannot wait.
fn jump(time: Duration) {
    let moved = pin!(time::advance(time)).poll(&mut Context::from_waker(Waker::noop()));
    // The clock has moved. What is left is only to let others run.
    assert!(moved.is_pending());
}

/// What happens in one case, for the strategy, for storage and for the program.
struct Stage {
    given: Value,
    kind: RequestKind,
    began: Instant,
    hub: Arc<StorageMemory>,
    acts: Mutex<Acts>,
    is_over: Notify,
}

#[derive(Default)]
struct Acts {
    answers: VecDeque<Value>,
    tries: VecDeque<Value>,
    runs_out: Option<Value>,
    ended: usize,
    calls: Vec<String>,
    sent: Vec<String>,
    /// What the program holds. It drops this to cancel.
    running: Option<RunningRequest<Option<u64>>>,
    over_at: Option<u64>,
}

impl Stage {
    fn now(&self) -> u64 {
        milliseconds(self.began.elapsed())
    }

    fn cancels_at(&self) -> Option<u64> {
        self.given["cancel_at"].as_u64()
    }

    fn act<T>(&self, act: impl FnOnce(&mut Acts) -> T) -> T {
        act(&mut self.acts.lock().unwrap())
    }

    /// The next thing that the case has. If there is none, that is written down among the calls, since the task survives a panic here.
    fn next(&self, what: &str, take: impl FnOnce(&mut Acts) -> Option<Value>) -> Value {
        self.act(take).unwrap_or_else(|| {
            self.act(|acts| acts.calls.push(format!("a {what} too many")));
            panic!("the case has no further {what}")
        })
    }

    fn cancel(&self) {
        let running = self.act(|acts| acts.running.take());
        drop(running);
    }

    fn hear_cancellation(&self) {
        if self.cancels_at().is_some_and(|at| at <= self.now()) {
            self.cancel();
        }
    }

    async fn until(&self, at: u64) {
        time::sleep_until(self.began + Duration::from_millis(at)).await;
    }

    fn write(&self, call: &str, result: &str, told: &RetryContext) {
        assert_eq!((told.request_number, told.kind), (NUMBER, self.kind));
        let line = format!(
            "{call} at {}: {result}, elapsed {}, left {}, failed {}, last {} {}, requested {}",
            self.now(),
            milliseconds(told.elapsed),
            shown(told.time_left.map(milliseconds)),
            told.failed_tries,
            failure_name(told.last_failure),
            shown(told.http_status.map(u64::from)),
            shown(told.requested_wait.map(milliseconds)),
        );
        self.act(|acts| acts.calls.push(line));
    }

    /// The strategy's next answer. It takes its time, and can panic.
    fn answer(&self, call: &str, next: &RetryContext) -> Value {
        self.write(call, "-", next);
        let answer = self.next("question", |acts| acts.answers.pop_front());
        if let Some(takes) = answer["takes"].as_u64() {
            jump(Duration::from_millis(takes));
        }
        if is_true(&answer, "cancelled_inside") {
            self.cancel();
        }
        self.hear_cancellation();
        if let Some(name) = answer["throws"].as_str() {
            // As a panic, but without a word on the terminal.
            panic::resume_unwind(Box::new(name.to_owned()));
        }
        answer
    }

    /// Gets a new token if the old one has run out.
    async fn token(&self) -> Result<(), NotReady> {
        let Some(renewal) = self.act(|acts| acts.runs_out.take()) else {
            return Ok(());
        };
        let Some(takes) = renewal["takes"].as_u64() else {
            return future::pending().await;
        };
        time::sleep(Duration::from_millis(takes)).await;
        if is_true(&renewal, "fails") {
            Err(NotReady::NoToken(WhyNoToken::Failed))
        } else {
            Ok(())
        }
    }
}

struct Strategy(Arc<Stage>);

impl RetryStrategy for Strategy {
    fn wait_before(&self, next: &RetryContext) -> Option<Duration> {
        let answer = self.0.answer("wait_before", next);
        let runs_out = answer.get("token_runs_out").cloned();
        self.0.act(|acts| acts.runs_out = runs_out);
        let wait = answer["wait"].as_u64().map(Duration::from_millis);
        assert_eq!(wait.is_none(), is_true(&answer, "give_up"));
        wait
    }

    fn may_send(&self, next: &RetryContext) -> bool {
        self.0.answer("may_send", next)["may_send"]
            .as_bool()
            .unwrap()
    }

    fn ended(&self, what: &RetryContext, result: TryResult) {
        self.0.write("ended", &snake(&format!("{result:?}")), what);
        self.0.hear_cancellation();
        let count = self.0.act(|acts| {
            acts.ended += 1;
            acts.ended
        });
        if let Some(name) = self.0.given["ended_throws"][count.to_string()].as_str() {
            panic::resume_unwind(Box::new(name.to_owned()));
        }
    }
}

struct Storage(Arc<Stage>);

impl Drop for Storage {
    /// The task drops it when the request is over.
    fn drop(&mut self) {
        let now = self.0.now();
        self.0.act(|acts| acts.over_at = Some(now));
        self.0.is_over.notify_one();
    }
}

/// Writes down a try when it ends, also if it is given up.
struct Sent<'s> {
    stage: &'s Stage,
    from: u64,
    is_given_up: bool,
}

impl Drop for Sent<'_> {
    fn drop(&mut self) {
        let line = written_try(self.from, self.stage.now(), self.is_given_up);
        self.stage.act(|acts| acts.sent.push(line));
    }
}

impl Sender for Storage {
    /// The status, or none for a token.
    type Answer = Option<u64>;

    async fn prepare(&mut self, _limit: TimeLimit) -> Result<(), NotReady> {
        match self.0.given.get("ready_at").map(Value::as_u64) {
            Some(None) => return future::pending().await,
            Some(Some(at)) => self.0.until(at).await,
            None => {}
        }
        self.0.token().await
    }

    async fn renew(&mut self, _limit: TimeLimit) -> Result<(), NotReady> {
        self.0.token().await
    }

    async fn send(&mut self, hearing: Hearing) -> Result<Option<u64>, TryFailure> {
        let stage = &*self.0;
        let script = stage.next("try", |acts| acts.tries.pop_front());
        let runs_out = script.get("token_runs_out").cloned();
        stage.act(|acts| acts.runs_out = runs_out);
        let mut sent = Sent {
            stage,
            from: stage.now(),
            is_given_up: true,
        };
        let limit = stage.given["limit"].as_u64();
        let stop = [limit, stage.cancels_at()].into_iter().flatten().min();
        if is_true(&script, "name_found") || script.get("status").is_some() {
            stage.hub.name_was_found();
        }
        if is_true(&script, "token") {
            stage.hub.token_came();
        }
        let happenings = Player::new(&stage.given).happenings(&script);
        for (after, happening) in happenings {
            let at = sent.from + after;
            if is_true(&script, "before_stop") {
                // The outcome is there before the task can act on the stop.
                jump(Duration::from_millis(at - stage.now()));
            } else if stop.is_some_and(|stop| stop <= at) {
                break;
            } else {
                stage.until(at).await;
            }
            match happening {
                Happening::Byte => hearing.begins_anew(),
                Happening::Fails(failure) => {
                    sent.is_given_up = false;
                    stage.hear_cancellation();
                    return Err(failure);
                }
                Happening::Answers => {
                    sent.is_given_up = false;
                    stage.hear_cancellation();
                    return Ok(script["status"].as_u64());
                }
            }
        }
        // Nothing more comes, or the stop is there first.
        future::pending().await
    }
}

/// The program: it cancels at its time, or takes the outcome. `None` if it has cancelled.
async fn program(stage: &Stage) -> Option<Result<Option<u64>, RequestError>> {
    if let Some(at) = stage.cancels_at() {
        // The program cancels at that moment before anything else can see that the moment has come.
        if let Some(before) = at.checked_sub(1) {
            stage.until(before).await;
            for _ in 0..OFTEN {
                tokio::task::yield_now().await;
            }
            jump(Duration::from_millis(at.saturating_sub(stage.now())));
        }
        stage.cancel();
    }
    // Longer than any case, so that a request without an end fails the test and does not hold it.
    let is_over = time::timeout(Duration::from_hours(100 * 24), stage.is_over.notified()).await;
    assert!(is_over.is_ok(), "the request does not end");
    let mut running = stage.act(|acts| acts.running.take())?;
    Some(running.outcome().await)
}

fn written_outcome(outcome: Result<Option<u64>, RequestError>, stage: &Stage) -> String {
    let (at, tries) = stage.act(|acts| (acts.over_at.unwrap(), acts.sent.len()));
    match outcome {
        Ok(status) => format!("answered at {at} after {tries}: {}", shown(status)),
        Err(RequestError::Ended { end, .. }) => written_end(end, &Player::new(&stage.given)),
        Err(RequestError::StrategyPanicked(panic)) => {
            let payload = panic.into_inner().unwrap();
            let name = payload.downcast_ref::<String>().unwrap();
            format!("threw at {at} after {tries}: {name}")
        }
        Err(other @ (RequestError::TaskIsGone | RequestError::SpruitIsAtFault)) => {
            panic!("{other:?}")
        }
    }
}

async fn play(given: &Value) -> (Arc<Stage>, Option<String>) {
    let Player { kind, hub, .. } = Player::new(given);
    let hub = Arc::new(hub);
    let stage = Arc::new(Stage {
        given: given.clone(),
        kind,
        began: Instant::now(),
        hub: Arc::clone(&hub),
        acts: Mutex::new(Acts {
            answers: list_of(given, "strategy").into(),
            tries: list_of(given, "tries").into(),
            ..Acts::default()
        }),
        is_over: Notify::new(),
    });
    let request = Request {
        number: NUMBER,
        kind,
        limit: given["limit"].as_u64().map(Duration::from_millis),
    };
    let strategy = Arc::new(Strategy(Arc::clone(&stage)));
    let running = start(
        request,
        Shared::of(strategy),
        hub,
        Storage(Arc::clone(&stage)),
    )
    .unwrap();
    stage.act(|acts| acts.running = Some(running));
    let outcome = program(&stage).await;
    let written = outcome.map(|outcome| written_outcome(outcome, &stage));
    (stage, written)
}

#[test]
fn a_case_goes_through_the_task_as_written() {
    let path = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/retry/cases.json");
    let cases = json_of(&path);
    let is_for_rust = |case: &&Value| case.get("only").is_none_or(|only| only == "Rust");
    let cases: Vec<&Value> = cases
        .as_array()
        .unwrap()
        .iter()
        .filter(is_for_rust)
        .collect();
    assert!(cases.len() >= AT_LEAST);
    for case in cases {
        let about = text_of(case, "name");
        // This stage doesn't know that key. A case with it would play as if the call took no time.
        assert!(case["given"].get("ended_takes").is_none(), "{about}");
        let runtime = tokio::runtime::Builder::new_current_thread()
            .enable_time()
            .start_paused(true)
            .build()
            .unwrap();

        let (stage, outcome) = runtime.block_on(play(&case["given"]));

        let acts = stage.acts.lock().unwrap();
        assert!(
            acts.answers.is_empty() && acts.tries.is_empty(),
            "{about}: something was not asked for"
        );
        let expected = &case["expected"];
        let calls: Vec<String> = list_of(expected, "calls")
            .iter()
            .map(expected_call)
            .collect();
        assert_eq!(acts.calls, calls, "{about}");
        let tries: Vec<String> = list_of(expected, "tries")
            .iter()
            .map(expected_try)
            .collect();
        assert_eq!(acts.sent, tries, "{about}");
        let end = &expected["end"];
        if let Some(outcome) = outcome {
            assert_eq!(outcome, expected_end(end), "{about}");
        } else {
            // The program has dropped the request, so nothing comes out, also if the strategy has panicked or an answer was there first.
            // The calls show which it was.
            let outcome = text_of(end, "outcome");
            assert!(
                matches!(outcome, "cancelled" | "threw" | "answered"),
                "{about}: {outcome}"
            );
            assert_eq!(
                acts.over_at,
                Some(end["at"].as_u64().unwrap() + paused(end)),
                "{about}"
            );
            assert_eq!(
                Some(acts.sent.len() as u64),
                end["tries"].as_u64(),
                "{about}"
            );
        }
    }
}
