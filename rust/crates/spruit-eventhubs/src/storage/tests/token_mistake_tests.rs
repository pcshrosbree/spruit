//! Code of Spruit's own panics while it fetches a shared token (decision 0132, points 4 and 6). The clock is Spruit's, and here it is what
//! panics: every step of a fetch looks at it.

use std::cell::Cell;
use std::fmt;
use std::panic;
use std::pin::Pin;
use std::sync::{Arc, Mutex};
use std::task::{Context, Poll};
use std::time::Duration;

use azure_core::credentials::{AccessToken, TokenCredential, TokenRequestOptions};
use azure_core::error::ErrorKind;
use azure_core::time::OffsetDateTime;
use tokio::task;
use tokio::time::{self, Instant};

use super::asking::{Tries, request_with};
use super::early_token_tests::{page_of, paused_runtime};
use super::machine::{is_waiting, machine, starts_the_machine};
use super::server::{Gate, Server, answer, one_file};
use super::token_keeper_tests::{NOW, PanicsWhenDropped, Scripted, Way, ask, keeper_asking};
use crate::retry::run::RequestError;
use crate::retry::steps::{EndReason, WhyNoToken};
use crate::retry::strategy::RetryStrategy;
use crate::retry::{RetryContext, RetryFailure, TryResult};
use crate::storage::token_keeper::TokenKeeper;

const SECOND: Duration = Duration::from_secs(1);

thread_local! {
    /// The clock panics once so many looks have gone well.
    static GOOD_LOOKS: Cell<Option<usize>> = const { Cell::new(None) };
}

fn clock_that_breaks() -> Duration {
    match GOOD_LOOKS.take() {
        Some(0) => panic::resume_unwind(Box::new("of Spruit")),
        Some(more) => GOOD_LOOKS.set(Some(more - 1)),
        None => {}
    }
    machine()
}

/// Lets every try go out, and counts what it was asked and told.
#[derive(Debug, Default)]
struct Counts {
    granted: Mutex<usize>,
    heard: Mutex<Vec<TryResult>>,
}

impl RetryStrategy for Counts {
    fn wait_before(&self, _next: &RetryContext) -> Option<Duration> {
        *self.granted.lock().unwrap() += 1;
        Some(Duration::ZERO)
    }

    fn ended(&self, _what: &RetryContext, result: TryResult) {
        self.heard.lock().unwrap().push(result);
    }
}

/// Wherever in a fetch the mistake is: whoever waits goes on with the good old token, or hears that Spruit is at fault, and nobody waits until the
/// limit. For each wait that the strategy has granted, it hears once how that ended.
#[tokio::test(start_paused = true)]
async fn wherever_the_mistake_is_nobody_waits_in_vain() {
    for (old_lasts, looks_good) in [(230, true), (0, false)] {
        let mut at_fault = 0;
        for good_looks in 0.. {
            let name = format!("{old_lasts}, {good_looks}");
            starts_the_machine();
            let mut ways = vec![Way::Gives("old", old_lasts); if looks_good { 1 } else { 2 }];
            ways.push(Way::GivesAfter(SECOND, "new"));
            let credential = Scripted::doing(&ways);
            let strategy = Arc::<Counts>::default();
            let keeper = Arc::new(TokenKeeper::new(
                credential,
                Arc::clone(&strategy) as _,
                Arc::default(),
                clock_that_breaks,
            ));
            ask(&keeper, 60).await.unwrap();
            // The pause after a token with little time is over then.
            time::advance(30 * SECOND).await;
            let begun = Instant::now();
            GOOD_LOOKS.set(Some(good_looks));
            // Each in a task of its own, as a request is.
            let asks = [(); 2].map(|()| {
                let keeper = Arc::clone(&keeper);
                task::spawn(async move { ask(&keeper, 60).await })
            });
            for asked in asks {
                match asked.await {
                    Ok(Ok(token)) => {
                        let is_right = token == "Bearer new" || looks_good && token == "Bearer old";
                        assert!(is_right, "{name}: {token}");
                    }
                    Ok(Err(EndReason::NoToken(WhyNoToken::SpruitIsAtFault))) if !looks_good => {
                        at_fault += 1;
                    }
                    Ok(other) => panic!("{name}: {other:?}"),
                    // The mistake was in this one's own code.
                    Err(error) => assert!(error.is_panic(), "{name}"),
                }
            }
            assert!(begun.elapsed() < 30 * SECOND, "{name}");
            // The task of the fetch can still be on its way out.
            time::sleep(SECOND).await;
            let heard = strategy.heard.lock().unwrap().len();
            assert_eq!(heard, *strategy.granted.lock().unwrap(), "{name}");
            if GOOD_LOOKS.take().is_some() {
                assert!(good_looks >= 10, "a fetch looks at the clock: {name}");
                break;
            }
        }
        assert_eq!(at_fault > 0, !looks_good);
    }
}

/// Rows 24 and 25: the runtime of the fetch ends, and the others are told so. Nobody looks at the machine's clock for that: it can be what is
/// broken.
#[test]
fn a_loss_is_told_without_the_machines_clock() {
    for has_old in [false, true] {
        let (ends, stays) = (paused_runtime(), paused_runtime());
        starts_the_machine();
        let mut ways = if has_old {
            vec![Way::Gives("old", 230)]
        } else {
            vec![Way::Gives("old", 0); 2]
        };
        ways.push(Way::GivesAfter(100 * SECOND, "late"));
        let credential = Scripted::doing(&ways);
        let strategy = Arc::<Counts>::default();
        let keeper = TokenKeeper::new(
            Arc::clone(&credential) as _,
            Arc::clone(&strategy) as _,
            Arc::default(),
            clock_that_breaks,
        );
        ends.block_on(async {
            ask(&keeper, 60).await.unwrap();
            time::advance(30 * SECOND).await;
        });
        // Each runtime has a clock of its own.
        stays.block_on(time::advance(30 * SECOND));
        let (mut first, mut second) = (Box::pin(ask(&keeper, 90)), Box::pin(ask(&keeper, 90)));
        for (runtime, waiting) in [(&ends, &mut first), (&stays, &mut second)] {
            let outcome = runtime.block_on(async { time::timeout(SECOND, waiting).await });
            assert!(outcome.is_err(), "it waits");
        }
        GOOD_LOOKS.set(Some(0));
        ends.shutdown_background();
        assert_eq!(GOOD_LOOKS.take(), Some(0), "the clock was asked");
        let heard = strategy.heard.lock().unwrap().clone();
        let (last, before) = heard.split_last().unwrap();
        assert_eq!(*last, TryResult::Abandoned);
        assert!(before.iter().all(|heard| *heard == TryResult::Answered));
        // It hears at once. With a good old token it goes on, and without one it has begun another fetch.
        let calls = credential.calls();
        let outcome = stays.block_on(async { time::timeout(SECOND, second).await });
        if has_old {
            assert_eq!(outcome, Ok(Ok("Bearer old".to_owned())));
        } else {
            assert!(outcome.is_err());
        }
        assert_eq!(credential.calls() - calls, usize::from(!has_old));
    }
}

/// The old token is still good, but another request has brought a new one by the time when the one that waited hears of the loss. The one that is held then
/// counts (decision 0144, point 1).
#[test]
fn after_a_loss_the_token_that_is_held_as_the_request_goes_on_counts() {
    let (ends, stays) = (paused_runtime(), paused_runtime());
    starts_the_machine();
    let late = Way::GivesAfter(200 * SECOND, "late");
    let ways = [Way::Gives("old", 230), late, Way::Gives("new", 3_600)];
    let credential = Scripted::doing(&ways);
    let keeper = keeper_asking(&credential, Arc::<Counts>::default());
    ends.block_on(async {
        ask(&keeper, 60).await.unwrap();
        time::advance(30 * SECOND).await;
    });
    let (mut first, mut second) = (Box::pin(ask(&keeper, 150)), Box::pin(ask(&keeper, 150)));
    // Each runtime has a clock of its own.
    stays.block_on(time::advance(30 * SECOND));
    for (runtime, waiting) in [(&ends, &mut first), (&stays, &mut second)] {
        let outcome = runtime.block_on(async { time::timeout(SECOND, waiting).await });
        assert!(outcome.is_err(), "it waits");
    }
    ends.shutdown_background();
    // The pause after the loss is over then.
    stays.block_on(time::advance(60 * SECOND));
    assert_eq!(stays.block_on(ask(&keeper, 60)).unwrap(), "Bearer new");
    assert_eq!(stays.block_on(second).unwrap(), "Bearer new");
    assert_eq!(credential.calls(), 3);
}

/// The clock that broke stays broken. Without an old token there is nothing to ask it for, so the one that waits has its error, and no panic of its own.
#[tokio::test(start_paused = true)]
async fn a_clock_that_stays_broken_is_not_asked_for_nothing() {
    thread_local! {
        static IS_BROKEN: Cell<bool> = const { Cell::new(false) };
    }

    fn clock() -> Duration {
        assert!(!IS_BROKEN.get(), "of Spruit");
        machine()
    }

    #[derive(Debug)]
    struct BreaksTheClock;

    impl RetryStrategy for BreaksTheClock {
        fn wait_before(&self, _next: &RetryContext) -> Option<Duration> {
            Some(Duration::ZERO)
        }

        fn may_send(&self, _next: &RetryContext) -> bool {
            IS_BROKEN.set(true);
            true
        }
    }

    starts_the_machine();
    let credential = Scripted::doing(&[Way::Gives("new", 60)]);
    let keeper = TokenKeeper::new(credential, Arc::new(BreaksTheClock), Arc::default(), clock);
    let at_fault = EndReason::NoToken(WhyNoToken::SpruitIsAtFault);
    assert_eq!(ask(&keeper, 60).await, Err(at_fault));
}

/// A credential with futures of its own.
struct Odd {
    /// What happens when one of its tokens is taken.
    then: fn(),
    fails: bool,
    drops_badly: bool,
    calls: Mutex<usize>,
}

impl Odd {
    fn that_gives(then: fn()) -> Self {
        Self {
            then,
            fails: false,
            drops_badly: false,
            calls: Mutex::default(),
        }
    }
}

impl fmt::Debug for Odd {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        formatter.write_str("Odd")
    }
}

struct Gives {
    then: fn(),
    fails: bool,
    _last: Option<PanicsWhenDropped>,
}

impl Future for Gives {
    type Output = azure_core::Result<AccessToken>;

    fn poll(self: Pin<&mut Self>, _context: &mut Context<'_>) -> Poll<Self::Output> {
        (self.then)();
        if self.fails {
            let failed = azure_core::Error::with_message(ErrorKind::Credential, "no token");
            return Poll::Ready(Err(failed));
        }
        let until = i64::try_from(NOW).unwrap() + 3_600;
        let until = OffsetDateTime::from_unix_timestamp(until).unwrap();
        Poll::Ready(Ok(AccessToken::new("new", until)))
    }
}

/// The library writes this trait with the macro of `async-trait`. This is what the macro makes of `async fn get_token`.
impl TokenCredential for Odd {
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
        *self.calls.lock().unwrap() += 1;
        Box::pin(Gives {
            then: self.then,
            fails: self.fails,
            // Made only if it is wanted: to drop it panics.
            _last: if self.drops_badly {
                Some(PanicsWhenDropped)
            } else {
                None
            },
        })
    }
}

/// Row 25, N: the mistake comes right after the credential has given a token. Each request ends with an error that says who is at fault, and nobody fetches
/// anew. The strategy hears that the try was answered (decision 0132, point 4).
#[tokio::test(start_paused = true)]
async fn each_request_hears_that_spruit_is_at_fault() {
    starts_the_machine();
    let credential = Arc::new(Odd::that_gives(|| GOOD_LOOKS.set(Some(0))));
    let strategy = Arc::<Counts>::default();
    let keeper = Arc::new(TokenKeeper::new(
        Arc::clone(&credential) as _,
        Arc::clone(&strategy) as _,
        Arc::default(),
        clock_that_breaks,
    ));
    let server = Server::always(answer("200 OK", &one_file())).await;
    let tries = Tries::at_most(1);
    let hub = Arc::clone(keeper.hub());
    let requests = [(); 2].map(|()| {
        let sender = page_of(&server, Arc::clone(&keeper));
        request_with(Some(60 * SECOND), &hub, sender, &tries)
    });
    for mut request in requests {
        let outcome = request.outcome().await;
        assert!(
            matches!(outcome, Err(RequestError::SpruitIsAtFault)),
            "{outcome:?}"
        );
    }
    assert_eq!(*credential.calls.lock().unwrap(), 1);
    assert_eq!(*strategy.heard.lock().unwrap(), [TryResult::Answered]);
    assert_eq!(server.requests().len(), 0);
}

/// The credential's future gives a token and panics when it is dropped. The token has come by then, and it counts.
#[tokio::test(start_paused = true)]
async fn a_credential_that_panics_as_it_goes_has_given_its_token() {
    let credential = Arc::new(Odd {
        drops_badly: true,
        ..Odd::that_gives(|| {})
    });
    let strategy = Arc::<Counts>::default();
    let keeper = keeper_asking(&credential, Arc::clone(&strategy) as _);
    let got = ask(&keeper, 60).await;
    assert_eq!(got, Ok("Bearer new".to_owned()));
    assert_eq!(*strategy.heard.lock().unwrap(), [TryResult::Answered]);
}

/// It panics twice, the second time as its future goes. Neither goes further than the failed try.
#[tokio::test(start_paused = true)]
async fn a_credential_that_panics_and_panics_again_as_it_goes_has_failed() {
    let credential = Arc::new(Odd {
        drops_badly: true,
        ..Odd::that_gives(|| panic::resume_unwind(Box::new("of the credential")))
    });
    let strategy = Arc::<Counts>::default();
    let keeper = keeper_asking(&credential, Arc::clone(&strategy) as _);
    let got = ask(&keeper, 60).await;
    assert_eq!(got, Err(EndReason::NoToken(WhyNoToken::Failed)));
    assert_eq!(*strategy.heard.lock().unwrap(), [TryResult::Failed]);
}

/// The credential has answered, and the mistake comes before Spruit has done anything with that. What came counts, and only the token is lost
/// (decision 0133, points 3 and 6).
#[tokio::test(start_paused = true)]
async fn what_the_credential_has_said_counts_if_a_mistake_follows() {
    for fails in [false, true] {
        starts_the_machine();
        let credential = Arc::new(Odd {
            fails,
            ..Odd::that_gives(|| GOOD_LOOKS.set(Some(0)))
        });
        let strategy = Arc::<Counts>::default();
        let keeper = TokenKeeper::new(
            credential,
            Arc::clone(&strategy) as _,
            Arc::default(),
            clock_that_breaks,
        );
        let got = ask(&keeper, 60).await;
        assert_eq!(GOOD_LOOKS.take(), None, "the clock has not failed");
        let (why, result) = if fails {
            (WhyNoToken::Failed, TryResult::Failed)
        } else {
            (WhyNoToken::SpruitIsAtFault, TryResult::Answered)
        };
        assert_eq!(got, Err(EndReason::NoToken(why)));
        assert_eq!(*strategy.heard.lock().unwrap(), [result]);
        let has_had_one = keeper.hub().allows_another_try(RetryFailure::NoToken);
        assert_eq!(has_had_one, !fails);
    }
}

/// A try has failed, and the mistake comes in the next one, before that goes out. The strategy hears that the second one was given up, and not that it
/// failed too.
#[tokio::test(start_paused = true)]
async fn a_mistake_in_the_next_try_has_nothing_to_do_with_the_last_answer() {
    #[derive(Debug, Default)]
    struct BreaksTheSecondTry(Mutex<Vec<TryResult>>);

    impl RetryStrategy for BreaksTheSecondTry {
        fn wait_before(&self, _next: &RetryContext) -> Option<Duration> {
            Some(Duration::ZERO)
        }

        fn may_send(&self, next: &RetryContext) -> bool {
            if next.failed_tries > 0 {
                GOOD_LOOKS.set(Some(0));
            }
            true
        }

        fn ended(&self, _what: &RetryContext, result: TryResult) {
            self.0.lock().unwrap().push(result);
        }
    }

    starts_the_machine();
    let credential = Scripted::doing(&[Way::Gives("old", 10), Way::Fails]);
    let strategy = Arc::<BreaksTheSecondTry>::default();
    let keeper = TokenKeeper::new(
        Arc::clone(&credential) as _,
        Arc::clone(&strategy) as _,
        Arc::default(),
        clock_that_breaks,
    );
    // The hub has had a token then, so a failed try is followed by another.
    ask(&keeper, 60).await.unwrap();
    time::advance(10 * SECOND).await;
    let at_fault = EndReason::NoToken(WhyNoToken::SpruitIsAtFault);
    assert_eq!(ask(&keeper, 60).await, Err(at_fault));
    assert_eq!(credential.calls(), 2);
    let heard = strategy.0.lock().unwrap();
    use TryResult::{Abandoned, Answered, Failed};
    assert_eq!(*heard, [Answered, Failed, Abandoned]);
}

/// The hub's first token comes while a request waits. That request is dropped before the run has looked at the token. The hub has had one all the same
/// (decision 0133, point 6), and what the strategy hears of the try is another matter.
#[tokio::test(start_paused = true)]
async fn a_hub_has_had_the_token_that_came_just_before_the_last_one_left() {
    thread_local! {
        static LEAVES: Arc<Gate> = Arc::default();
    }

    starts_the_machine();
    // Who leaves is woken before the run is.
    let credential = Arc::new(Odd::that_gives(|| LEAVES.with(|gate| gate.opens())));
    let strategy = Arc::<Counts>::default();
    let keeper = keeper_asking(&credential, Arc::clone(&strategy) as _);
    let leaves = task::spawn({
        let keeper = Arc::clone(&keeper);
        async move {
            let mut asks = Box::pin(ask(&keeper, 60));
            assert!(is_waiting(asks.as_mut()));
            assert!(!keeper.hub().allows_another_try(RetryFailure::NoToken));
            LEAVES.with(Arc::clone).is_open().await;
        }
    });
    leaves.await.unwrap();
    time::sleep(SECOND).await;
    assert!(keeper.hub().allows_another_try(RetryFailure::NoToken));
    // Otherwise the run has looked first, and this has shown nothing.
    assert_eq!(*strategy.heard.lock().unwrap(), [TryResult::Abandoned]);
}
