//! The retry cases in `testdata/retry/`, which both languages share. What was asked, told and sent is written down as text, and so is
//! what has to come.
//!
//! A player stands in for all around the steps of a request: the clock, the strategy, storage, and the 30 seconds without a byte.

#[cfg(feature = "storage")]
mod on_tokio;

use std::collections::VecDeque;
use std::path::Path;
use std::time::Duration;

use serde_json::Value;

use crate::canonical_form::json_of;
use crate::retry::steps::{
    EndReason, PAUSE_AFTER_NO, RequestEnd, RequestStep, RequestSteps, RequestTime, Stop,
    TryFailure, WhyNoToken,
};
use crate::retry::{RequestKind, RetryContext, RetryFailure, StorageMemory, TryResult};

/// So that cases for Rust cannot get lost. There can be more, and each is read.
const AT_LEAST: usize = 78;
const NUMBER: u64 = 7;
/// The same for a new token that is fetched while the old one is valid.
const AT_LEAST_RENEWALS: usize = 28;
/// So long nothing may come from storage. A new token has as long to come while the old one is valid.
const SILENCE: u64 = 30_000;

fn text_of<'v>(value: &'v Value, key: &str) -> &'v str {
    value[key].as_str().unwrap()
}

fn is_true(value: &Value, key: &str) -> bool {
    value[key].as_bool().unwrap_or(false)
}

fn list_of(value: &Value, key: &str) -> Vec<Value> {
    value[key].as_array().cloned().unwrap_or_default()
}

fn milliseconds(time: Duration) -> u64 {
    assert_eq!(time.subsec_nanos() % 1_000_000, 0);
    u64::try_from(time.as_millis()).unwrap()
}

fn shown(number: Option<u64>) -> String {
    number.map_or_else(|| "-".to_owned(), |number| number.to_string())
}

/// A name as the cases write it.
fn snake(name: &str) -> String {
    let mut snake = String::new();
    for sign in name.chars() {
        if sign.is_ascii_uppercase() && !snake.is_empty() {
            snake.push('_');
        }
        snake.push(sign.to_ascii_lowercase());
    }
    snake
}

fn failure_name(failure: Option<RetryFailure>) -> String {
    failure.map_or_else(|| "-".to_owned(), |failure| snake(&format!("{failure:?}")))
}

/// Which fetch of a token a call is about, if it is not the first.
fn shown_fetch(fetch: Option<u64>) -> String {
    let later = fetch.filter(|fetch| *fetch > 1);
    later.map_or_else(String::new, |fetch| format!(" for fetch {fetch}"))
}

/// The time that the pauses after a "no" have taken.
fn paused(value: &Value) -> u64 {
    value["pauses"].as_u64().unwrap_or(0) * milliseconds(PAUSE_AFTER_NO)
}

fn expected_call(call: &Value) -> String {
    let later = |key: &str| shown(call[key].as_u64().map(|at| at + paused(call)));
    let less = |key: &str| shown(call[key].as_u64().map(|left| left - paused(call)));
    format!(
        "{}{} at {}: {}, elapsed {}, left {}, failed {}, last {} {}, requested {}",
        text_of(call, "call"),
        shown_fetch(call["fetch"].as_u64()),
        later("at"),
        call["result"].as_str().unwrap_or("-"),
        later("elapsed"),
        less("time_left"),
        call["failed_tries"],
        call["last_failure"].as_str().unwrap_or("-"),
        shown(call["http_status"].as_u64()),
        less("requested_wait"),
    )
}

fn expected_try(sent: &Value) -> String {
    let at = |key: &str| sent[key].as_u64().unwrap() + paused(sent);
    written_try(at("from"), at("to"), is_true(sent, "given_up"))
}

fn written_try(from: u64, to: u64, is_given_up: bool) -> String {
    format!(
        "{from} to {to}{}",
        if is_given_up { ", given up" } else { "" }
    )
}

fn expected_end(end: &Value) -> String {
    let outcome = text_of(end, "outcome");
    let more = match outcome {
        "answered" => shown(end["http_status"].as_u64()),
        "gave_up" | "not_tried_again" => text_of(end, "last_failure").to_owned(),
        "threw" => text_of(end, "exception").to_owned(),
        _ => String::new(),
    };
    let at = end["at"].as_u64().unwrap() + paused(end);
    format!("{outcome} at {at} after {}: {more}", end["tries"])
}

struct Player<'c> {
    given: &'c Value,
    kind: RequestKind,
    steps: RequestSteps,
    hub: StorageMemory,
    now: u64,
    answers: VecDeque<Value>,
    tries: VecDeque<Value>,
    /// A second fetch of a token follows if the first one has come too old. For the strategy it is a request of its own.
    fetch: u64,
    /// When the present fetch began.
    began: u64,
    /// When the new token runs out, if that is soon.
    new_token_until: Option<u64>,
    /// The token runs out at the end of the present wait, or during the present try.
    runs_out: Option<Value>,
    ended: usize,
    /// The status of the answer.
    status: Option<u64>,
    /// The first panic of the strategy.
    panic: Option<String>,
    calls: Vec<String>,
    sent: Vec<String>,
}

/// What happens during a try.
enum Happening {
    Byte,
    SignInBegins,
    SignInEnds,
    Fails(TryFailure),
    Answers,
}

impl<'c> Player<'c> {
    fn new(given: &'c Value) -> Self {
        let kind = match given["kind"].as_str() {
            None if given.get("old_token_until").is_some() => RequestKind::GetToken,
            None | Some("read_file") => RequestKind::ReadFile,
            Some("list_files") => RequestKind::ListFiles,
            Some("get_token") => RequestKind::GetToken,
            Some(other) => panic!("{other}"),
        };
        let hub = StorageMemory::default();
        if given["had_token"].as_bool().unwrap_or(true) {
            hub.token_came();
        }
        if given["found_name"].as_bool().unwrap_or(true) {
            hub.name_was_found();
        }
        Self {
            given,
            kind,
            steps: RequestSteps::new(NUMBER, kind),
            hub,
            now: 0,
            answers: list_of(given, "strategy").into(),
            tries: list_of(given, "tries").into(),
            fetch: 1,
            began: 0,
            new_token_until: None,
            runs_out: None,
            ended: 0,
            status: None,
            panic: None,
            calls: Vec::new(),
            sent: Vec::new(),
        }
    }

    fn time(&self) -> RequestTime {
        let limit = self.given["limit"].as_u64();
        RequestTime {
            elapsed: Duration::from_millis(self.now - self.began),
            left: limit.map(|limit| Duration::from_millis(limit.saturating_sub(self.now))),
            is_optional: self.old_token_is_good(),
        }
    }

    fn old_token_is_good(&self) -> bool {
        let until = self.given["old_token_until"].as_u64();
        until.is_some_and(|until| self.now < until)
    }

    /// The part of the one that keeps the tokens: it looks at a new one after the strategy has heard of it (decision 0124, point 4).
    fn play(&mut self) -> RequestEnd {
        let mut end = self.play_fetch();
        while end.reason == EndReason::Answered
            && self.new_token_until.is_some_and(|until| until <= self.now)
        {
            if self.old_token_is_good() {
                end.reason = EndReason::NotNeeded;
            } else if self.fetch == 1 {
                (self.fetch, self.began, self.new_token_until) = (2, self.now, None);
                self.steps = RequestSteps::new(NUMBER + 1, self.kind);
                let tries = end.tries;
                end = self.play_fetch();
                end.tries += tries;
            } else {
                break;
            }
        }
        assert!(self.answers.is_empty() && self.tries.is_empty());
        end
    }

    fn play_fetch(&mut self) -> RequestEnd {
        loop {
            match self.steps.step() {
                RequestStep::Prepare => self.prepare(),
                RequestStep::AskWaitBefore => self.wait_before(),
                RequestStep::Wait(time) => self.wait(milliseconds(time)),
                RequestStep::AskMaySend => self.may_send(),
                RequestStep::Send => self.send(),
                RequestStep::TellEnded(result) => self.tell_ended(result),
                RequestStep::Pause => {
                    if self.goes_on_until(Some(self.now + milliseconds(PAUSE_AFTER_NO))) {
                        self.steps.pause_is_over(self.time());
                    }
                }
                RequestStep::Done(_) => break,
            }
        }
        let cancelled = self.given["cancel_at"].as_u64();
        if cancelled > Some(self.now) && cancelled < self.given["taken_at"].as_u64() {
            self.now = cancelled.unwrap();
            self.steps.stop(Stop::Cancelled, self.time());
        }
        let RequestStep::Done(mut end) = self.steps.step() else {
            panic!("a request that is over goes on");
        };
        end.elapsed += Duration::from_millis(self.began);
        end
    }

    /// Lets the time pass. The limit or a cancellation can come first, also at the same moment.
    fn goes_on_until(&mut self, at: Option<u64>) -> bool {
        let cancelled = self.given["cancel_at"].as_u64();
        let limit = self.given["limit"].as_u64();
        let stop = match (cancelled, limit) {
            (Some(cancelled), limit) if limit.is_none_or(|limit| cancelled <= limit) => {
                Some((cancelled, Stop::Cancelled))
            }
            (_, Some(limit)) => Some((limit, Stop::Limit)),
            _ => None,
        };
        if let Some((moment, stop)) = stop
            && at.is_none_or(|at| moment <= at)
        {
            self.now = self.now.max(moment);
            self.steps.stop(stop, self.time());
            return false;
        }
        // Without a stop or this, the request would wait for ever.
        self.now = self.now.max(at.unwrap());
        true
    }

    fn hear_cancellation(&mut self) {
        let cancelled = self.given["cancel_at"].as_u64();
        if cancelled.is_some_and(|at| at <= self.now) {
            self.steps.stop(Stop::Cancelled, self.time());
        }
    }

    fn prepare(&mut self) {
        let ready = self.given.get("ready_at");
        if self.goes_on_until(ready.map_or(Some(0), Value::as_u64)) && self.has_token() {
            self.steps.ready(self.time());
        }
    }

    /// Gets a new token if the old one has run out.
    fn has_token(&mut self) -> bool {
        let Some(renewal) = self.runs_out.take() else {
            return true;
        };
        let takes = renewal["takes"].as_u64();
        if !self.goes_on_until(takes.map(|takes| self.now + takes)) {
            return false;
        }
        let fails = is_true(&renewal, "fails");
        if fails {
            self.steps.has_no_token(WhyNoToken::Failed, self.time());
        }
        !fails
    }

    fn wait(&mut self, time: u64) {
        if self.goes_on_until(Some(self.now + time)) && self.has_token() {
            self.steps.wait_is_over(self.time());
        }
    }

    fn write(&mut self, call: &str, result: &str) {
        let RetryContext {
            request_number,
            kind,
            failed_tries,
            last_failure,
            http_status,
            elapsed,
            time_left,
            requested_wait,
        } = *self.steps.context();
        let number = NUMBER + self.fetch - 1;
        assert_eq!((request_number, kind), (number, self.kind));
        self.calls.push(format!(
            "{call}{} at {}: {result}, elapsed {}, left {}, failed {failed_tries}, last {} {}, requested {}",
            shown_fetch(Some(self.fetch)),
            self.now,
            milliseconds(elapsed),
            shown(time_left.map(milliseconds)),
            failure_name(last_failure),
            shown(http_status.map(u64::from)),
            shown(requested_wait.map(milliseconds)),
        ));
    }

    /// The strategy's next answer. `None` if it has panicked.
    fn answer(&mut self, call: &str) -> Option<Value> {
        self.write(call, "-");
        let answer = self.answers.pop_front().unwrap();
        self.now += answer["takes"].as_u64().unwrap_or(0);
        if is_true(&answer, "cancelled_inside") {
            self.steps.stop(Stop::Cancelled, self.time());
        }
        self.hear_cancellation();
        if let Some(name) = answer["throws"].as_str() {
            self.panic(name);
            return None;
        }
        Some(answer)
    }

    fn panic(&mut self, name: &str) {
        self.panic.get_or_insert_with(|| name.to_owned());
        self.steps.panicked(self.time());
    }

    fn wait_before(&mut self) {
        let Some(answer) = self.answer("wait_before") else {
            return;
        };
        self.runs_out = answer.get("token_runs_out").cloned();
        let wait = answer["wait"].as_u64().map(Duration::from_millis);
        assert_eq!(wait.is_none(), is_true(&answer, "give_up"));
        self.steps.granted(wait, self.time());
    }

    fn may_send(&mut self) {
        if let Some(answer) = self.answer("may_send") {
            let yes = answer["may_send"].as_bool().unwrap();
            self.steps.may_go(yes, self.time());
        }
    }

    fn tell_ended(&mut self, result: TryResult) {
        self.write("ended", &snake(&format!("{result:?}")));
        self.ended += 1;
        let takes = &self.given["ended_takes"][self.ended.to_string()];
        self.now += takes.as_u64().unwrap_or(0);
        self.hear_cancellation();
        let throws = &self.given["ended_throws"][self.ended.to_string()];
        if let Some(name) = throws.as_str() {
            self.panic(name);
        } else {
            self.steps.told(self.time());
        }
    }

    fn send(&mut self) {
        let script = self.tries.pop_front().unwrap();
        self.runs_out = script.get("token_runs_out").cloned();
        self.new_token_until = script["new_token_until"].as_u64();
        let from = self.now;
        let is_for_token = self.kind == RequestKind::GetToken;
        let mut silent_at = (!is_for_token || self.time().is_optional).then(|| from + SILENCE);
        let mut coming = VecDeque::from(self.happenings(&script));
        let before_stop = is_true(&script, "before_stop");
        loop {
            let next = coming.front().map(|(after, _)| from + after);
            if let Some(silent) = silent_at
                && next.is_none_or(|next| silent <= next)
                && !(is_for_token && before_stop)
            {
                if self.goes_on_until(Some(silent)) {
                    if is_for_token && !self.time().is_optional {
                        // The old token has run out meanwhile. So the try goes on.
                        silent_at = None;
                        continue;
                    }
                    let failure = failed(if is_for_token {
                        RetryFailure::NoToken
                    } else {
                        RetryFailure::NoAnswer
                    });
                    self.steps.try_failed(failure, &self.hub, self.time());
                }
                break self.sent.push(written_try(from, self.now, true));
            }
            if before_stop {
                // The outcome is all that happens in such a try.
                self.now = next.unwrap();
            } else if !self.goes_on_until(next) {
                break self.sent.push(written_try(from, self.now, true));
            }
            match coming.pop_front().unwrap().1 {
                Happening::Byte => silent_at = Some(self.now + SILENCE),
                Happening::SignInBegins => silent_at = None,
                Happening::SignInEnds => {
                    self.hub.token_came();
                    silent_at = Some(self.now + SILENCE);
                }
                Happening::Fails(failure) => {
                    self.steps.try_failed(failure, &self.hub, self.time());
                    self.hear_cancellation();
                    break self.sent.push(written_try(from, self.now, false));
                }
                Happening::Answers => {
                    self.status = script["status"].as_u64();
                    self.steps.answer_came(self.time());
                    self.hear_cancellation();
                    break self.sent.push(written_try(from, self.now, false));
                }
            }
        }
    }

    /// What happens during a try, in the order of the times after its start. The hub remembers what the outcome shows.
    fn happenings(&self, script: &Value) -> Vec<(u64, Happening)> {
        let bytes = list_of(script, "bytes_at");
        let mut all: Vec<(u64, Happening)> = bytes
            .iter()
            .map(|at| (at.as_u64().unwrap(), Happening::Byte))
            .collect();
        if let Some(sign_in) = script.get("sign_in") {
            let at = sign_in["at"].as_u64().unwrap();
            all.push((at, Happening::SignInBegins));
            let ends = if is_true(sign_in, "fails") {
                Happening::Fails(failed(RetryFailure::NoToken))
            } else {
                Happening::SignInEnds
            };
            all.push((at + sign_in["takes"].as_u64().unwrap(), ends));
        }
        if is_true(script, "name_found") || script.get("status").is_some() {
            self.hub.name_was_found();
        }
        if is_true(script, "token") {
            self.hub.token_came();
        }
        if !is_true(script, "hangs") {
            all.push((script["after"].as_u64().unwrap(), outcome_of(script)));
        }
        all.sort_by_key(|(after, _)| *after);
        all
    }
}

fn failed(why: RetryFailure) -> TryFailure {
    TryFailure {
        why,
        http_status: None,
        requested_wait: None,
    }
}

fn outcome_of(script: &Value) -> Happening {
    let http_status = script["status"]
        .as_u64()
        .map(|status| u16::try_from(status).unwrap());
    let why = match (script["fault"].as_str(), http_status) {
        (Some("no_connection"), _) => RetryFailure::NoConnection,
        (Some("host_not_found"), _) => RetryFailure::HostNotFound,
        (Some("no_token"), _) => RetryFailure::NoToken,
        (Some("broken_off"), _) => RetryFailure::BrokenOff,
        (Some(other), _) => panic!("{other}"),
        (None, Some(429 | 503)) => RetryFailure::Busy,
        (None, Some(408 | 500 | 502 | 504)) => RetryFailure::ServerError,
        (None, _) => return Happening::Answers,
    };
    let requested_wait = script["requested_wait"].as_u64().map(Duration::from_millis);
    Happening::Fails(TryFailure {
        why,
        http_status,
        requested_wait,
    })
}

fn written_end(end: RequestEnd, player: &Player<'_>) -> String {
    let (outcome, more) = match end.reason {
        EndReason::Answered => ("answered", shown(player.status)),
        EndReason::Failed => ("not_tried_again", failure_name(end.last_failure)),
        EndReason::Refused => ("refused", String::new()),
        EndReason::GivenUp => ("gave_up", failure_name(end.last_failure)),
        EndReason::TimeIsUp | EndReason::WaitTooLong => ("time_up", String::new()),
        EndReason::NoToken(_) => ("no_token", String::new()),
        EndReason::NotNeeded => ("old_token", String::new()),
        EndReason::StrategyPanicked => ("threw", player.panic.clone().unwrap()),
        EndReason::Cancelled => ("cancelled", String::new()),
    };
    let at = milliseconds(end.elapsed);
    format!("{outcome} at {at} after {}: {more}", end.tries)
}

#[test]
fn a_case_is_asked_told_sent_and_ended_as_written() {
    play_all("cases.json", AT_LEAST);
}

#[test]
fn a_renewal_is_asked_told_sent_and_ended_as_written() {
    play_all("renewals.json", AT_LEAST_RENEWALS);
}

fn play_all(file: &str, at_least: usize) {
    let folder = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/retry");
    let path = folder.join(file);
    let cases = json_of(&path);
    let cases = cases.as_array().unwrap();
    let is_for_rust = |case: &&Value| case.get("only").is_none_or(|only| only == "Rust");
    let cases: Vec<&Value> = cases.iter().filter(is_for_rust).collect();
    assert!(cases.len() >= at_least);
    for case in cases {
        let about = text_of(case, "name");
        let mut player = Player::new(&case["given"]);

        let end = player.play();

        let expected = &case["expected"];
        let calls: Vec<String> = list_of(expected, "calls")
            .iter()
            .map(expected_call)
            .collect();
        assert_eq!(player.calls, calls, "{about}");
        let tries: Vec<String> = list_of(expected, "tries")
            .iter()
            .map(expected_try)
            .collect();
        assert_eq!(player.sent, tries, "{about}");
        assert_eq!(
            written_end(end, &player),
            expected_end(&expected["end"]),
            "{about}"
        );
    }
}
