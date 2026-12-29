//! The token that all requests of a hub to storage share.

use std::future;
use std::sync::{Arc, Mutex, MutexGuard, PoisonError, Weak};
use std::task::{Context, Poll};

use azure_core::credentials::TokenCredential;
use tokio::sync::OnceCell;

use super::token::Token;
use super::token_sender::TokenSender;
use super::wire::DateClock;
use crate::retry::clock::{TimeLimit, Waiters, WaitingPlace};
use crate::retry::run::{
    NotReady, Request, RequestError, RunningRequest, SharedPanic, next_request_number, start_for,
};
use crate::retry::steps::{EndReason, WhyNoToken};
use crate::retry::strategy::RetryStrategy;
use crate::retry::{RequestKind, StorageMemory};

/// One for each open hub.
///
/// The program has to make its credential for the storage account's tenant. If storage names another one, nothing here can ask for a token
/// of that tenant: Azure's interface for a credential has no place for it in Rust (decision 0124, points 1 and 3).
pub(crate) struct TokenKeeper {
    credential: Arc<dyn TokenCredential>,
    strategy: Arc<dyn RetryStrategy>,
    hub: Arc<StorageMemory>,
    since_1970: DateClock,
    state: Mutex<State>,
}

#[derive(Default)]
struct State {
    /// The last one that came.
    held: Option<Token>,
    /// The fetch under way, as long as somebody waits for it.
    fetch: Weak<Fetch>,
}

/// One fetch of a token, for all requests that wait for it. Each of them holds a share. When the last one is gone, it is dropped, and that
/// cancels the request inside (decision 0093, point 1).
struct Fetch {
    waiters: Arc<Waiters>,
    /// Locked only while it is polled, and never while anybody waits.
    running: Mutex<RunningRequest<Token>>,
    /// One of those that wait sees to it, and another goes on if that one leaves.
    outcome: OnceCell<Result<Token, NoneCame>>,
}

/// Why a fetch brought no token.
#[derive(Debug, Clone)]
enum NoneCame {
    Why(WhyNoToken),
    /// Nobody who waited had any time left, or none of them enough for the wait that the strategy chose.
    TooLate,
    StrategyPanicked(SharedPanic),
}

impl From<RequestError> for NoneCame {
    fn from(error: RequestError) -> Self {
        let reason = match error {
            RequestError::StrategyPanicked(panic) => {
                return Self::StrategyPanicked(SharedPanic::of(panic));
            }
            RequestError::TaskIsGone => return Self::Why(WhyNoToken::Failed),
            RequestError::Ended { end, .. } => end.reason,
        };
        match reason {
            EndReason::TimeIsUp | EndReason::WaitTooLong => Self::TooLate,
            EndReason::Refused => Self::Why(WhyNoToken::Refused),
            EndReason::GivenUp => Self::Why(WhyNoToken::GivenUp),
            EndReason::Failed
            | EndReason::Answered
            | EndReason::NoToken(_)
            | EndReason::NotNeeded
            | EndReason::StrategyPanicked
            | EndReason::Cancelled => Self::Why(WhyNoToken::Failed),
        }
    }
}

impl From<NoneCame> for NotReady {
    fn from(why: NoneCame) -> Self {
        match why {
            NoneCame::Why(why) => Self::NoToken(why),
            NoneCame::TooLate => Self::TimeIsUp,
            NoneCame::StrategyPanicked(panic) => Self::StrategyPanicked(panic),
        }
    }
}

impl TokenKeeper {
    pub(crate) fn new(
        credential: Arc<dyn TokenCredential>,
        strategy: Arc<dyn RetryStrategy>,
        hub: Arc<StorageMemory>,
        since_1970: DateClock,
    ) -> Self {
        Self {
            credential,
            strategy,
            hub,
            since_1970,
            state: Mutex::default(),
        }
    }

    /// The memory of the hub that this belongs to.
    pub(super) fn hub(&self) -> &Arc<StorageMemory> {
        &self.hub
    }

    pub(super) fn has_run_out(&self, token: &Token) -> bool {
        token.has_run_out((self.since_1970)())
    }

    /// Whether this is still the one that all would get, but for its time.
    pub(super) fn holds(&self, token: &Token) -> bool {
        let state = self.state();
        !token.is_refused() && state.held.as_ref().is_some_and(|held| held.is(token))
    }

    /// The token that is held, or a new one if it has run out or storage has refused it. What comes is taken, also if it looks as if it had run out too.
    pub(super) async fn token(&self, limit: TimeLimit) -> Result<Token, NotReady> {
        loop {
            let waiting = match self.held_or_fetched(limit)? {
                Ok(held) => return Ok(held),
                Err(waiting) => waiting,
            };
            let outcome = tokio::select! {
                // One that is there counts.
                biased;
                outcome = self.outcome(&waiting.fetch) => outcome,
                () = waiting.place.waits_too_long() => return Err(NotReady::TimeIsUp),
            };
            match outcome {
                // Storage can have refused it meanwhile, if another request was quicker.
                Ok(token) if token.is_refused() => {}
                Ok(token) => return Ok(token),
                // The fetch was over before this one joined, and only had not said so yet.
                Err(_) if !waiting.place.was_counted() => {}
                Err(why) => return Err(why.into()),
            }
        }
    }

    /// The token if it is good, or else a place at the fetch under way or at a new one.
    fn held_or_fetched(&self, limit: TimeLimit) -> Result<Result<Token, Waiting>, NotReady> {
        let mut state = self.state();
        let now = (self.since_1970)();
        if let Some(held) = state.held.as_ref().filter(|held| held.is_good(now)) {
            return Ok(Ok(held.clone()));
        }
        // The old one stays until the next one is there. A try that is to go out with it would otherwise wait for this fetch, and a
        // circuit breaker can hold that back until the try is over.
        // One that has brought its outcome already is over, also if somebody still holds it.
        let under_way = state
            .fetch
            .upgrade()
            .filter(|fetch| !fetch.outcome.initialized());
        if let Some(fetch) = under_way {
            let place = fetch.waiters.join(limit);
            return Ok(Err(Waiting { fetch, place }));
        }
        let waiters = Waiters::new();
        // Before the fetch begins: it would see that nobody has any time.
        let place = waiters.join(limit);
        let fetch = Arc::new(self.start(waiters)?);
        state.fetch = Arc::downgrade(&fetch);
        Ok(Err(Waiting { fetch, place }))
    }

    fn start(&self, waiters: Arc<Waiters>) -> Result<Fetch, NotReady> {
        let request = Request {
            number: next_request_number(),
            kind: RequestKind::GetToken,
            limit: None,
        };
        let sender = TokenSender {
            credential: Arc::clone(&self.credential),
        };
        let strategy = Arc::clone(&self.strategy);
        // Whoever asks for a token runs in a runtime with timers already.
        let running = start_for(&waiters, request, strategy, Arc::clone(&self.hub), sender)
            .map_err(|_| NotReady::NoToken(WhyNoToken::Failed))?;
        Ok(Fetch {
            waiters,
            running: Mutex::new(running),
            outcome: OnceCell::new(),
        })
    }

    async fn outcome(&self, fetch: &Fetch) -> Result<Token, NoneCame> {
        let first = fetch.outcome.get_or_init(async || {
            let token = future::poll_fn(|context| fetch.poll(context)).await?;
            // One that comes when nobody waits any more is not used, so it does not count either. The hub remembers it before anybody sees the
            // token: if the next fetch fails, another try is allowed.
            self.hub.token_came();
            let mut state = self.state();
            // Both at once: from now on, nobody joins this fetch any more.
            state.fetch = Weak::new();
            // The machine's clock can have been set back meanwhile, and then the old one is good again (decision 0126, point 2).
            let now = (self.since_1970)();
            if token.has_run_out(now)
                && let Some(good) = state.held.as_ref().filter(|held| held.is_good(now))
            {
                return Ok(good.clone());
            }
            state.held = Some(token.clone());
            Ok(token)
        });
        first.await.clone()
    }

    /// Nothing can panic while it is held, so it is never poisoned.
    fn state(&self) -> MutexGuard<'_, State> {
        self.state.lock().unwrap_or_else(PoisonError::into_inner)
    }
}

impl Fetch {
    fn poll(&self, context: &mut Context<'_>) -> Poll<Result<Token, NoneCame>> {
        let mut running = self.running.lock().unwrap_or_else(PoisonError::into_inner);
        let outcome = running.poll_outcome(context);
        outcome.map(|outcome| outcome.map_err(NoneCame::from))
    }
}

/// One request that waits. Its share goes before its place: if it is the last one, the fetch hears of the cancellation, and not that
/// nobody has any time left.
struct Waiting {
    fetch: Arc<Fetch>,
    place: WaitingPlace,
}
