//! The shared cases in `testdata/retry/renewals.json` through the real way of a token: the keeper, its desk, the fetch and its task. The case
//! plays the program's credential and its strategy, on tokio's paused clock.

use std::collections::VecDeque;
use std::fmt;
use std::future::{self, Future};
use std::panic;
use std::path::Path;
use std::pin::Pin;
use std::sync::{Arc, Mutex};
use std::time::Duration;

use azure_core::credentials::{AccessToken, TokenCredential, TokenRequestOptions};
use azure_core::error::ErrorKind;
use azure_core::time::OffsetDateTime;
use serde_json::{Value, json};
use tokio::sync::Notify;
use tokio::task::yield_now;
use tokio::time::{self, Instant};

use super::machine::{goes_on, machine, starts_the_machine};
use super::token_keeper_tests::NOW;
use crate::canonical_form::json_of;
use crate::retry::clock::TimeLimit;
use crate::retry::run::NotReady;
use crate::retry::steps::WhyNoToken;
use crate::retry::strategy::RetryStrategy;
use crate::retry::{RequestKind, RetryContext, RetryFailure, TryResult};
use crate::storage::held_place::HeldPlace;
use crate::storage::token_desk::Need;
use crate::storage::token_keeper::TokenKeeper;

/// So that cases cannot get lost. There can be more, and each is read.
const AT_LEAST: usize = 38;
/// The old token is so old when a case begins. It was fresh when it came, so no pause follows it.
const AGE: Duration = Duration::from_secs(600);
/// After a "no" of the strategy.
const PAUSE: u64 = 100;
/// More often than any task has to run before it waits for the clock.
const OFTEN: usize = 20;

/// One case as it runs. Nothing is written down before it begins.
#[derive(Debug, Default)]
struct Stage {
    given: Value,
    acts: Mutex<Acts>,
    /// For an outcome that has to be there before any timer runs.
    comes_now: Notify,
}

#[derive(Debug, Default)]
struct Acts {
    began: Option<Instant>,
    answers: VecDeque<Value>,
    tries: VecDeque<Value>,
    calls: Vec<Value>,
    sent: Vec<Value>,
    /// The number of each fetch, in their order.
    fetches: Vec<u64>,
    ended: usize,
}

fn milliseconds(time: Duration) -> u64 {
    assert_eq!(time.subsec_nanos() % 1_000_000, 0);
    u64::try_from(time.as_millis()).unwrap()
}

fn is_true(value: &Value, key: &str) -> bool {
    value[key].as_bool().unwrap_or(false)
}

fn list(value: &Value) -> VecDeque<Value> {
    value.as_array().unwrap().iter().cloned().collect()
}

fn failure(why: RetryFailure) -> &'static str {
    assert_eq!(why, RetryFailure::NoToken);
    "no_token"
}

impl Stage {
    fn acts<T>(&self, act: impl FnOnce(&mut Acts) -> T) -> T {
        act(&mut self.acts.lock().unwrap())
    }

    /// `None` before the case begins.
    fn now(&self) -> Option<u64> {
        self.acts(|acts| acts.began.map(|began| milliseconds(began.elapsed())))
    }

    /// Writes down a call as the cases have it.
    fn writes(&self, call: &str, told: &RetryContext, result: Option<&str>) {
        assert_eq!(told.kind, RequestKind::GetToken);
        let at = self.now();
        self.acts(|acts| {
            let place = acts.fetches.iter().position(|x| *x == told.request_number);
            let fetch = place.unwrap_or_else(|| {
                acts.fetches.push(told.request_number);
                acts.fetches.len() - 1
            });
            let mut line = json!({
                "call": call,
                "at": at,
                "elapsed": milliseconds(told.elapsed),
                "time_left": told.time_left.map(milliseconds),
                "failed_tries": told.failed_tries,
                "last_failure": told.last_failure.map(failure),
                "http_status": told.http_status,
                "requested_wait": told.requested_wait.map(milliseconds),
            });
            if let Some(result) = result {
                line["result"] = json!(result);
            }
            if fetch > 0 {
                line["fetch"] = json!(fetch + 1);
            }
            acts.calls.push(line);
        });
    }

    fn answer(&self, call: &str, next: &RetryContext) -> Value {
        self.writes(call, next, None);
        let answer = self.acts(|acts| acts.answers.pop_front()).unwrap();
        if let Some(name) = answer["throws"].as_str() {
            // As a panic, but without a word on the terminal.
            panic::resume_unwind(Box::new(name.to_owned()));
        }
        answer
    }
}

impl RetryStrategy for Stage {
    fn wait_before(&self, next: &RetryContext) -> Option<Duration> {
        if self.now().is_none() {
            return Some(Duration::ZERO);
        }
        let answer = self.answer("wait_before", next);
        let wait = answer["wait"].as_u64().map(Duration::from_millis);
        assert_eq!(wait.is_none(), is_true(&answer, "give_up"));
        wait
    }

    fn may_send(&self, next: &RetryContext) -> bool {
        self.now().is_none() || is_true(&self.answer("may_send", next), "may_send")
    }

    fn ended(&self, what: &RetryContext, result: TryResult) {
        if self.now().is_none() {
            return;
        }
        let result = match result {
            TryResult::Answered => "answered",
            TryResult::Failed => "failed",
            TryResult::Abandoned => "abandoned",
        };
        self.writes("ended", what, Some(result));
        let ended = self.acts(|acts| {
            acts.ended += 1;
            acts.ended
        });
        if let Some(takes) = self.given["ended_takes"][ended.to_string()].as_u64() {
            goes_on(Duration::from_millis(takes));
        }
    }
}

/// A call of the credential. It is given up if it is dropped before its end.
struct Try<'s> {
    stage: &'s Stage,
    from: u64,
    is_given_up: bool,
}

impl Drop for Try<'_> {
    fn drop(&mut self) {
        let sent = json!({
            "from": self.from,
            "to": self.stage.now(),
            "given_up": self.is_given_up,
        });
        self.stage.acts(|acts| acts.sent.push(sent));
    }
}

struct Credential(Arc<Stage>);

impl fmt::Debug for Credential {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        formatter.write_str("Credential")
    }
}

/// So long after the start of the case it runs out.
fn token(name: &'static str, until: Duration) -> AccessToken {
    let until = OffsetDateTime::UNIX_EPOCH + Duration::from_secs(NOW) + AGE + until;
    AccessToken::new(name, until)
}

impl Credential {
    async fn gives(&self) -> azure_core::Result<AccessToken> {
        let stage = &self.0;
        let Some(from) = stage.now() else {
            let until = stage.given["old_token_until"].as_u64().unwrap();
            return Ok(token("old", Duration::from_millis(until)));
        };
        let script = stage.acts(|acts| acts.tries.pop_front()).unwrap();
        let mut sent = Try {
            stage,
            from,
            is_given_up: true,
        };
        if is_true(&script, "hangs") {
            future::pending::<()>().await;
        } else if is_true(&script, "before_stop") {
            stage.comes_now.notified().await;
        } else {
            time::sleep(Duration::from_millis(script["after"].as_u64().unwrap())).await;
        }
        sent.is_given_up = false;
        if is_true(&script, "token") {
            let until = script["new_token_until"].as_u64();
            let until = until.map_or(Duration::from_secs(3_600), Duration::from_millis);
            return Ok(token("new", until));
        }
        assert_eq!(script["fault"], "no_token");
        let message = "of the case";
        Err(azure_core::Error::with_message(
            ErrorKind::Credential,
            message,
        ))
    }
}

/// As the library's macro writes it.
impl TokenCredential for Credential {
    fn get_token<'this, 'scopes, 'scope, 'options, 'answer>(
        &'this self,
        _scopes: &'scopes [&'scope str],
        _options: Option<TokenRequestOptions<'options>>,
    ) -> Pin<Box<dyn Future<Output = azure_core::Result<AccessToken>> + Send + 'answer>>
    where
        Self: 'answer,
        'this: 'answer,
        'scopes: 'answer,
        'scope: 'answer,
        'options: 'answer,
    {
        Box::pin(self.gives())
    }
}

/// What a request does before it is sent, without a wait of its own.
async fn asks(keeper: &TokenKeeper, limit: TimeLimit) -> String {
    let place = HeldPlace::default();
    match keeper.gets(Need::Fresh, &mut None, limit, &place).await {
        Ok(token) if token.header() == "Bearer old" => "old_token".to_owned(),
        Ok(_) => "answered".to_owned(),
        Err(NotReady::TimeIsUp) => "time_up".to_owned(),
        Err(NotReady::NoToken(WhyNoToken::GivenUp)) => "gave_up".to_owned(),
        Err(NotReady::NoToken(WhyNoToken::Refused)) => "refused".to_owned(),
        Err(NotReady::NoToken(why)) => format!("{why:?}"),
        Err(NotReady::StrategyPanicked(panic)) => {
            let panic = panic.take().unwrap().into_inner().unwrap();
            format!("threw {}", panic.downcast_ref::<String>().unwrap())
        }
    }
}

/// An outcome that has to be there first: it comes together with the last millisecond, so that no timer has run yet.
async fn brings_what_comes_first(stage: &Stage) {
    let first = stage.given["tries"][0].clone();
    if is_true(&first, "before_stop") {
        let after = Duration::from_millis(first["after"].as_u64().unwrap());
        time::sleep(after - Duration::from_millis(1)).await;
        stage.comes_now.notify_one();
        goes_on(Duration::from_millis(1));
    }
    future::pending::<()>().await;
}

/// Comes back when the program cancels. If something has to come before that, the strategy has heard of it.
async fn is_cancelled(stage: &Stage) {
    let Some(at) = stage.given["cancel_at"].as_u64() else {
        return future::pending().await;
    };
    time::sleep(Duration::from_millis(at)).await;
    while is_true(&stage.given["tries"][0], "before_stop") && stage.acts(|acts| acts.ended) == 0 {
        yield_now().await;
    }
}

/// Moments and lengths count the pauses after a "no", which the cases write down as their number.
fn with_pauses(mut line: Value) -> Value {
    let paused = line["pauses"].as_u64().unwrap_or(0) * PAUSE;
    for key in ["at", "elapsed", "from", "to"] {
        if let Some(time) = line[key].as_u64() {
            line[key] = json!(time + paused);
        }
    }
    if let Some(left) = line["time_left"].as_u64() {
        line["time_left"] = json!(left - paused);
    }
    line.as_object_mut().unwrap().remove("pauses");
    line
}

fn expected(lines: &Value) -> Vec<Value> {
    list(lines).into_iter().map(with_pauses).collect()
}

async fn plays(case: &Value) {
    let about = case["name"].as_str().unwrap();
    let given = &case["given"];
    let stage = Arc::new(Stage {
        given: given.clone(),
        ..Stage::default()
    });
    starts_the_machine();
    let credential = Arc::new(Credential(Arc::clone(&stage)));
    let strategy = Arc::clone(&stage) as _;
    let keeper = TokenKeeper::new(credential, strategy, Arc::default(), machine);
    let old = asks(&keeper, TimeLimit::starting_now(None)).await;
    assert_eq!(old, "old_token");
    time::advance(AGE).await;

    let began = Instant::now();
    stage.acts(|acts| {
        acts.began = Some(began);
        acts.answers = list(&given["strategy"]);
        acts.tries = list(&given["tries"]);
    });
    let limit = given["limit"].as_u64().map(Duration::from_millis);
    let outcome = tokio::select! {
        biased;
        () = is_cancelled(&stage) => "cancelled".to_owned(),
        outcome = asks(&keeper, TimeLimit::starting_now(limit)) => outcome,
        () = brings_what_comes_first(&stage) => String::new(),
    };
    let at = milliseconds(began.elapsed());
    for _ in 0..OFTEN {
        yield_now().await;
    }
    // A call that was given up goes in a thread of its own. The paused clock waits for that.
    time::sleep(Duration::from_millis(1)).await;

    let end = with_pauses(case["expected"]["end"].clone());
    let how = end["outcome"].as_str().unwrap();
    let how = end["exception"]
        .as_str()
        .map_or_else(|| how.to_owned(), |name| format!("{how} {name}"));
    let acts = stage.acts(std::mem::take);
    assert_eq!(acts.calls, expected(&case["expected"]["calls"]), "{about}");
    assert_eq!(acts.sent, expected(&case["expected"]["tries"]), "{about}");
    assert_eq!((outcome, json!(at)), (how, end["at"].clone()), "{about}");
    assert_eq!(json!(acts.sent.len()), end["tries"], "{about}");
    assert!(acts.answers.is_empty() && acts.tries.is_empty(), "{about}");
}

#[tokio::test(start_paused = true)]
async fn a_renewal_goes_as_its_case_says_through_the_keeper() {
    let folder = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/retry");
    let cases = json_of(&folder.join("renewals.json"));
    let is_for_rust = |case: &&Value| case.get("only").is_none_or(|only| only == "Rust");
    let cases: Vec<_> = cases
        .as_array()
        .unwrap()
        .iter()
        .filter(is_for_rust)
        .collect();
    assert!(cases.len() >= AT_LEAST);
    for case in cases {
        plays(case).await;
    }
}
