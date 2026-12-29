//! When a request looks for its token, and what the strategy has heard by then (decision 0090, point 5, and decision 0124, point 4).

use std::cell::Cell;
use std::collections::VecDeque;
use std::future::{self, Future};
use std::path::Path;
use std::pin::Pin;
use std::sync::{Arc, Mutex};
use std::task::Poll;
use std::time::Duration;

use azure_core::credentials::{AccessToken, TokenCredential, TokenRequestOptions};
use azure_core::error::ErrorKind;
use azure_core::time::OffsetDateTime;
use serde_json::{Value, json};
use tokio::task::yield_now;
use tokio::time::{self, Instant};

use super::asking::{Answer, StillClock, page_with_one_file};
use super::server::{Server, Step, answer, one_file};
use super::token_tests::tokens;
use crate::canonical_form::json_of;
use crate::retry::clock::TimeLimit;
use crate::retry::run::{Request, RequestError, Sender, next_request_number, start};
use crate::retry::silence::{Hearing, Silence};
use crate::retry::steps::{EndReason, WhyNoToken};
use crate::retry::strategy::RetryStrategy;
use crate::retry::{RequestKind, RetryContext, TryResult};
use crate::storage::Unusable;
use crate::storage::container::{Container, PageSender};
use crate::storage::list_page::WhichPage;
use crate::storage::lookup::Lookup;
use crate::storage::token::Token;
use crate::storage::token_keeper::TokenKeeper;
use crate::storage::wire::since_1970;

const LIMIT: Duration = Duration::from_secs(5);
/// The start of each test, as seconds since 1970 on the clock of its machine.
const START: i64 = 1_000_000;

thread_local! {
    /// The same moment on tokio's clock. All tasks of a test here run on its one thread.
    static BEGUN: Cell<Option<Instant>> = const { Cell::new(None) };
    /// By so much the machine's clock has been set back since.
    static SET_BACK: Cell<Duration> = const { Cell::new(Duration::ZERO) };
}

/// The machine's clock. It goes as tokio's does.
fn machine_clock() -> Duration {
    let begun = BEGUN.get().unwrap();
    Duration::from_secs(START.unsigned_abs()) + begun.elapsed() - SET_BACK.get()
}

/// One call of the credential.
#[derive(Debug, Clone, Copy)]
enum Call {
    /// It gives a token that runs out so many milliseconds after the start of the test.
    Until(i64),
    Good,
    Fails,
    /// It never answers.
    Hangs,
}

/// The text of a token is its number.
#[derive(Debug)]
struct Counting {
    calls: Mutex<VecDeque<Call>>,
    made: Mutex<u32>,
}

impl TokenCredential for Counting {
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
        let call = self.calls.lock().unwrap().pop_front();
        let number = {
            let mut made = self.made.lock().unwrap();
            *made += 1;
            *made
        };
        let start = OffsetDateTime::from_unix_timestamp(START).unwrap();
        let call = call.unwrap();
        let until = match call {
            Call::Until(milliseconds) => {
                Some(start + Duration::from_millis(milliseconds.unsigned_abs()))
            }
            Call::Good => Some(start + Duration::from_secs(3_600)),
            Call::Fails | Call::Hangs => None,
        };
        let failed = || azure_core::Error::with_message(ErrorKind::Credential, "no token");
        let token = until.map(|until| AccessToken::new(number.to_string(), until));
        Box::pin(async move {
            // The others that need a token come to wait for this one meanwhile.
            for _ in 0..10 {
                yield_now().await;
            }
            if let Call::Hangs = call {
                future::pending::<()>().await;
            }
            token.ok_or_else(failed)
        })
    }
}

#[derive(Debug, Clone, Copy, PartialEq)]
enum Breaker {
    None,
    PicksInWaitBefore,
    PicksInMaySend,
}

/// Writes down what it is asked and told.
struct Listening {
    breaker: Breaker,
    /// The wait of the request itself.
    wait: Duration,
    /// How often it says no to the request, before it says yes.
    noes: Mutex<u32>,
    /// The number of the fetch for which it grants no wait.
    gives_up_on: Mutex<Option<u64>>,
    picked: Mutex<Option<u64>>,
    /// The numbers of the fetches, in their order.
    fetches: Mutex<Vec<u64>>,
    /// The number of the request itself.
    request: Mutex<Option<u64>>,
    calls: Mutex<Vec<Value>>,
    /// How each try ended, of the fetches too.
    results: Mutex<Vec<(RequestKind, TryResult)>>,
    /// What the request's own waits have come to.
    heard: Mutex<Vec<TryResult>>,
    /// From the moment when the request goes out, only the network takes time.
    still: Mutex<Option<StillClock>>,
}

impl Listening {
    fn with(breaker: Breaker, wait: Duration) -> Arc<Self> {
        Self::saying_no(0, breaker, wait)
    }

    fn saying_no(times: u32, breaker: Breaker, wait: Duration) -> Arc<Self> {
        Arc::new(Self {
            breaker,
            wait,
            noes: Mutex::new(times),
            gives_up_on: Mutex::default(),
            picked: Mutex::default(),
            fetches: Mutex::default(),
            request: Mutex::default(),
            calls: Mutex::default(),
            results: Mutex::default(),
            heard: Mutex::default(),
            still: Mutex::default(),
        })
    }

    fn writes(&self, call: &str, about: &RetryContext, more: Option<(&str, Value)>) {
        let mut entry = json!({ "call": call, "about": "request" });
        if about.kind == RequestKind::GetToken {
            let mut fetches = self.fetches.lock().unwrap();
            if !fetches.contains(&about.request_number) {
                fetches.push(about.request_number);
            }
            let place = fetches
                .iter()
                .position(|number| *number == about.request_number);
            entry["about"] = json!("fetch");
            entry["fetch"] = json!(place.unwrap() + 1);
        } else {
            let mut request = self.request.lock().unwrap();
            assert_eq!(
                *request.get_or_insert(about.request_number),
                about.request_number
            );
            assert!(!self.fetches.lock().unwrap().contains(&about.request_number));
        }
        if let Some((key, value)) = more {
            entry[key] = value;
        }
        self.calls.lock().unwrap().push(entry);
    }

    /// Whether this is about the fetch on which it gives up. It has written down the question already.
    fn gives_up(&self, next: &RetryContext) -> bool {
        let last = self.calls.lock().unwrap().last().cloned().unwrap();
        let fetch = last["fetch"].as_u64();
        next.kind == RequestKind::GetToken && fetch == *self.gives_up_on.lock().unwrap()
    }

    fn is_picked(&self, number: u64) -> bool {
        *self.picked.lock().unwrap().get_or_insert(number) == number
    }
}

impl RetryStrategy for Listening {
    fn wait_before(&self, next: &RetryContext) -> Option<Duration> {
        self.writes("wait_before", next, None);
        if self.gives_up(next) {
            return None;
        }
        if self.breaker == Breaker::PicksInWaitBefore {
            self.is_picked(next.request_number);
        }
        // So that no test goes on for ever if the credential has no more to give.
        (next.failed_tries < 3).then(|| match (next.kind, next.failed_tries) {
            (RequestKind::GetToken, 0) => Duration::ZERO,
            (RequestKind::GetToken, _) => 2 * LIMIT,
            _ => self.wait,
        })
    }

    fn may_send(&self, next: &RetryContext) -> bool {
        let mut says = self.breaker == Breaker::None || self.is_picked(next.request_number);
        if next.kind != RequestKind::GetToken {
            let mut noes = self.noes.lock().unwrap();
            if *noes > 0 {
                *noes -= 1;
                says = false;
            }
            if says {
                self.still
                    .lock()
                    .unwrap()
                    .get_or_insert_with(StillClock::new);
            }
        }
        self.writes("may_send", next, Some(("says", json!(says))));
        says
    }

    fn ended(&self, what: &RetryContext, result: TryResult) {
        let word = match result {
            TryResult::Answered => "answered",
            TryResult::Failed => "failed",
            TryResult::Abandoned => "abandoned",
        };
        self.writes("ended", what, Some(("result", json!(word))));
        self.results.lock().unwrap().push((what.kind, result));
        if what.kind != RequestKind::GetToken {
            self.heard.lock().unwrap().push(result);
        }
        let mut picked = self.picked.lock().unwrap();
        if *picked == Some(what.request_number) {
            *picked = None;
        }
    }
}

/// A container whose requests ask this strategy about their tokens.
fn container(
    server: &Server,
    calls: &[Call],
    strategy: &Arc<Listening>,
) -> (Container, Arc<Counting>) {
    BEGUN.set(Some(Instant::now()));
    SET_BACK.set(Duration::ZERO);
    let credential = Arc::new(Counting {
        calls: Mutex::new(calls.iter().copied().collect()),
        made: Mutex::default(),
    });
    let keeper = TokenKeeper::new(
        Arc::clone(&credential) as _,
        Arc::clone(strategy) as _,
        Arc::default(),
        machine_clock,
    );
    let lookup = Lookup::of_the_system(Arc::default());
    let container = Container::with(server.container(), Arc::new(keeper), lookup, since_1970);
    (container.unwrap(), credential)
}

async fn asks(container: Container, strategy: &Arc<Listening>) -> Result<Answer, RequestError> {
    let request = Request {
        number: next_request_number(),
        kind: RequestKind::ListFiles,
        limit: Some(LIMIT),
    };
    let sender = PageSender::asking(container, WhichPage::default());
    let mut running = start(request, Arc::clone(strategy) as _, Arc::default(), sender).unwrap();
    running.outcome().await
}

async fn plays(case: &Value) {
    let given = &case["given"];
    let breaker = match given
        .get("breaker")
        .map(|breaker| breaker.as_str().unwrap())
    {
        None => Breaker::None,
        Some("wait_before") => Breaker::PicksInWaitBefore,
        Some("may_send") => Breaker::PicksInMaySend,
        other => panic!("{other:?}"),
    };
    let calls = given["tokens"].as_array().unwrap().iter();
    let calls: Vec<_> = calls
        .map(|until| until.as_i64().map_or(Call::Good, Call::Until))
        .collect();
    let strategy = Listening::with(
        breaker,
        Duration::from_millis(given["wait"].as_u64().unwrap()),
    );
    *strategy.gives_up_on.lock().unwrap() = given.get("gives_up_on").map(|n| n.as_u64().unwrap());
    let server = Server::always(answer("200 OK", &one_file())).await;
    let (container, credential) = container(&server, &calls, &strategy);

    let outcome = asks(container, &strategy).await;

    let name = &case["name"];
    let expected = &case["expected"];
    let end = match outcome {
        Ok(page) => {
            assert_eq!(page, Ok(page_with_one_file()), "{name}");
            "answered"
        }
        Err(RequestError::Ended { end, .. }) => {
            let refused = EndReason::NoToken(WhyNoToken::Refused);
            assert_eq!((end.reason, end.tries), (refused, 0), "{name}");
            "no_token"
        }
        Err(other) => panic!("{name}: {other:?}"),
    };
    assert_eq!(expected["end"], end, "{name}");
    let heard = Value::from(strategy.calls.lock().unwrap().clone());
    assert_eq!(heard, expected["calls"], "{name}");
    let sent = expected["sent"].as_u64();
    let sent: Vec<_> = sent
        .map(|token| format!("Bearer {token}"))
        .into_iter()
        .collect();
    assert_eq!(tokens(&server), sent, "{name}");
    let made = usize::try_from(*credential.made.lock().unwrap()).unwrap();
    assert_eq!(made, calls.len(), "{name}");
}

#[tokio::test(start_paused = true)]
async fn the_shared_cases_on_when_a_request_looks_for_its_token() {
    let path = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/retry/looks.json");
    let cases = json_of(&path);
    let cases = cases.as_array().unwrap();
    for case in cases {
        plays(case).await;
    }
    assert!(cases.len() >= 9, "{} cases", cases.len());
}

/// The wait was granted, so the strategy hears what became of it.
#[tokio::test(start_paused = true)]
async fn without_a_token_after_the_wait_the_request_ends_and_its_wait_is_abandoned() {
    let server = Server::always(answer("200 OK", &one_file())).await;
    let wait = Duration::from_secs(1);
    let strategy = Listening::with(Breaker::None, wait);
    let calls = [Call::Until(500), Call::Fails];
    let (container, _) = container(&server, &calls, &strategy);
    let outcome = asks(container, &strategy).await;
    let Err(RequestError::Ended { end, .. }) = outcome else {
        panic!("{outcome:?}");
    };
    // The next try for the token would come after the request's limit.
    assert_eq!((end.reason, end.tries), (EndReason::TimeIsUp, 0));
    assert_eq!(BEGUN.get().unwrap().elapsed(), wait);
    assert_eq!(*strategy.heard.lock().unwrap(), [TryResult::Abandoned]);
    assert!(server.requests().is_empty());
}

/// A strategy can say no for a long time, and the machine's clock can be fast all the while.
#[tokio::test(start_paused = true)]
async fn after_a_no_a_token_that_had_run_out_twice_is_not_fetched_again() {
    let server = Server::always(answer("200 OK", &one_file())).await;
    let strategy = Listening::saying_no(3, Breaker::None, Duration::ZERO);
    let (container, _) = container(&server, &[Call::Until(0), Call::Until(0)], &strategy);
    let outcome = asks(container, &strategy).await;
    assert_eq!(outcome.unwrap(), Ok(page_with_one_file()));
    assert_eq!(tokens(&server), ["Bearer 2"]);
    let heard = strategy.heard.lock().unwrap().clone();
    let no = TryResult::Abandoned;
    assert_eq!(heard, [no, no, no, TryResult::Answered]);
}

#[tokio::test(start_paused = true)]
async fn the_next_try_looks_for_another_token() {
    let server = Server::with(|number| {
        let status = if number == 0 { "503 Busy" } else { "200 OK" };
        vec![Step::Send(answer(status, &one_file()))]
    })
    .await;
    let strategy = Listening::with(Breaker::None, Duration::ZERO);
    let calls = [Call::Until(0), Call::Until(0), Call::Good];
    let (container, _) = container(&server, &calls, &strategy);
    let outcome = asks(container, &strategy).await;
    assert_eq!(outcome.unwrap(), Ok(page_with_one_file()));
    assert_eq!(tokens(&server), ["Bearer 2", "Bearer 3"]);
}

/// A credential can give the same token again, for example from a store of its own. For Spruit, that is another one: storage has refused only
/// the first.
#[test]
fn a_token_is_the_same_only_as_its_copies() {
    let until = OffsetDateTime::from_unix_timestamp(START).unwrap();
    let [one, other] = [(); 2].map(|()| Token::of(&AccessToken::new("text", until)).unwrap());
    assert!(one.is(&one.clone()));
    assert!(!one.is(&other));
}

/// Two requests whose tokens had run out twice. Neither has gone out yet.
fn two_requests(container: &Container) -> [PageSender; 2] {
    [(); 2].map(|()| PageSender::asking(container.clone(), WhichPage::default()))
}

/// Polls it once.
async fn is_ready(work: &mut Pin<Box<impl Future>>) -> bool {
    future::poll_fn(|context| Poll::Ready(work.as_mut().poll(context).is_ready())).await
}

fn hearing() -> Hearing {
    Silence::of(RequestKind::ListFiles).hearing()
}

#[tokio::test(start_paused = true)]
async fn a_token_that_had_run_out_is_not_kept_after_storage_has_refused_it() {
    let _still = StillClock::new();
    let server = Server::with(|number| {
        let status = if number == 0 {
            "401 Unauthorized"
        } else {
            "200 OK"
        };
        vec![Step::Send(answer(status, &one_file()))]
    })
    .await;
    let strategy = Listening::with(Breaker::None, Duration::ZERO);
    let calls = [Call::Until(0), Call::Until(0), Call::Good];
    let (container, credential) = container(&server, &calls, &strategy);
    let limit = TimeLimit::starting_now(Some(LIMIT));
    let [mut first, mut second] = two_requests(&container);
    // Both wait for the same two fetches.
    let ready = tokio::join!(first.prepare(limit), second.prepare(limit));
    ready.0.unwrap();
    ready.1.unwrap();
    assert_eq!(*credential.made.lock().unwrap(), 2);

    let page = second.send(hearing()).await.unwrap();
    assert_eq!(page.unwrap_err().why, Unusable::Refused);
    first.renew(limit).await.unwrap();
    let page = first.send(hearing()).await.unwrap();
    assert_eq!(page, Ok(page_with_one_file()));
    assert_eq!(tokens(&server), ["Bearer 2", "Bearer 3"]);
}

/// The newer one can have run out too. Then there is a second fetch.
#[tokio::test(start_paused = true)]
async fn a_token_that_had_run_out_is_not_kept_after_another_request_has_brought_a_newer_one() {
    for (newer, sent) in [
        (&[Call::Good][..], "Bearer 3"),
        (
            &[Call::Until(0), Call::Until(0), Call::Until(0), Call::Good],
            "Bearer 6",
        ),
    ] {
        let _still = StillClock::new();
        let server = Server::always(answer("200 OK", &one_file())).await;
        let strategy = Listening::with(Breaker::None, Duration::ZERO);
        let calls = [&[Call::Until(0), Call::Until(0)], newer].concat();
        let (container, credential) = container(&server, &calls, &strategy);
        let limit = TimeLimit::starting_now(Some(LIMIT));
        let [mut first, mut second] = two_requests(&container);
        first.prepare(limit).await.unwrap();
        second.prepare(limit).await.unwrap();
        first.renew(limit).await.unwrap();
        let page = first.send(hearing()).await.unwrap();
        assert_eq!(page, Ok(page_with_one_file()));
        assert_eq!(tokens(&server), [sent]);
        let made = usize::try_from(*credential.made.lock().unwrap()).unwrap();
        assert_eq!(made, calls.len());
    }
}

/// Another request has begun a fetch meanwhile, and it isn't over. A breaker can hold it back until the first request has ended.
#[tokio::test(start_paused = true)]
async fn a_token_that_had_run_out_is_kept_while_another_request_fetches() {
    let _still = StillClock::new();
    let server = Server::always(answer("200 OK", &one_file())).await;
    let strategy = Listening::with(Breaker::None, Duration::ZERO);
    let calls = [Call::Until(0), Call::Until(0), Call::Hangs];
    let (container, credential) = container(&server, &calls, &strategy);
    let limit = TimeLimit::starting_now(Some(LIMIT));
    let [mut first, mut second] = two_requests(&container);
    first.prepare(limit).await.unwrap();
    let mut others = Box::pin(second.prepare(limit));
    for _ in 0..50 {
        assert!(!is_ready(&mut others).await);
        yield_now().await;
    }
    assert_eq!(*credential.made.lock().unwrap(), 3);
    {
        // At once. If it waited for that fetch, it would wait for ever.
        let mut look = Box::pin(first.renew(limit));
        assert!(is_ready(&mut look).await);
    }
    let page = first.send(hearing()).await.unwrap();
    assert_eq!(page, Ok(page_with_one_file()));
    assert_eq!(tokens(&server), ["Bearer 2"]);
    assert_eq!(*credential.made.lock().unwrap(), 3);
}

/// Whoever polls the look can end it between its two fetches: if the request is over by then, nobody hears of a second one.
#[tokio::test(start_paused = true)]
async fn a_look_lets_its_request_end_before_the_second_fetch_begins() {
    let server = Server::always(answer("200 OK", &one_file())).await;
    let strategy = Listening::with(Breaker::None, Duration::ZERO);
    let (container, _) = container(&server, &[Call::Until(0), Call::Good], &strategy);
    let limit = TimeLimit::starting_now(Some(LIMIT));
    let mut sender = PageSender::asking(container, WhichPage::default());
    let mut look = Box::pin(sender.prepare(limit));
    let others_run = async || {
        for _ in 0..50 {
            yield_now().await;
        }
    };
    assert!(!is_ready(&mut look).await);
    others_run().await;
    assert_eq!(strategy.results.lock().unwrap().len(), 1);

    // It sees the first token, which has run out.
    assert!(!is_ready(&mut look).await);
    others_run().await;
    assert_eq!(strategy.fetches.lock().unwrap().len(), 1);
    look.await.unwrap();
    assert_eq!(strategy.fetches.lock().unwrap().len(), 2);
}

/// Storage has refused the old one, whose time isn't up. It never comes back, also not if the next one has run out.
#[tokio::test(start_paused = true)]
async fn a_refused_token_does_not_go_before_one_that_has_run_out() {
    let _still = StillClock::new();
    let server = Server::with(|number| {
        let status = if number == 0 {
            "401 Unauthorized"
        } else {
            "200 OK"
        };
        vec![Step::Send(answer(status, &one_file()))]
    })
    .await;
    let strategy = Listening::with(Breaker::None, Duration::ZERO);
    let calls = [Call::Good, Call::Until(0), Call::Until(0)];
    let (container, credential) = container(&server, &calls, &strategy);
    let limit = TimeLimit::starting_now(Some(LIMIT));
    let [mut first, mut second] = two_requests(&container);
    first.prepare(limit).await.unwrap();
    let page = first.send(hearing()).await.unwrap();
    assert_eq!(page.unwrap_err().why, Unusable::Refused);
    second.prepare(limit).await.unwrap();
    let page = second.send(hearing()).await.unwrap();
    assert_eq!(page, Ok(page_with_one_file()));
    assert_eq!(tokens(&server), ["Bearer 1", "Bearer 3"]);
    assert_eq!(*credential.made.lock().unwrap(), 3);
}

/// The token runs out, and a new one is fetched. By the time when that comes, somebody has set the machine's clock back.
#[tokio::test(start_paused = true)]
async fn a_token_that_is_good_again_goes_before_one_that_had_run_out() {
    let server = Server::always(answer("200 OK", &one_file())).await;
    let strategy = Listening::with(Breaker::None, Duration::ZERO);
    let calls = [Call::Until(500), Call::Until(100)];
    let (container, credential) = container(&server, &calls, &strategy);
    let limit = TimeLimit::starting_now(Some(LIMIT));
    let [mut first, mut second] = two_requests(&container);
    first.prepare(limit).await.unwrap();
    time::advance(Duration::from_millis(600)).await;

    let mut look = Box::pin(second.prepare(limit));
    assert!(!is_ready(&mut look).await);
    SET_BACK.set(Duration::from_millis(300));
    look.await.unwrap();
    let _still = StillClock::new();
    let page = second.send(hearing()).await.unwrap();
    assert_eq!(page, Ok(page_with_one_file()));
    assert_eq!(tokens(&server), ["Bearer 1"]);
    assert_eq!(*credential.made.lock().unwrap(), 2);
}
