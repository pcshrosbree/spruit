//! Who carries out the fetch of a token: it asks the strategy, waits, calls the credential, and takes each step at the desk.
//!
//! The desk alone decides how the fetch ends. If a step says that it has ended, this only has to tell the strategy what it is owed, and its own
//! drop does that.

use std::sync::{Arc, OnceLock};
use std::time::Duration;

use azure_core::credentials::TokenCredential;
use tokio::runtime::Handle;
use tokio::sync::{Mutex, watch};
use tokio::task;
use tokio::time::{self, Instant};

use super::shared_desk::SharedDesk;
use super::token::Token;
use super::token_desk::{Came, Goes, HowGone, LONGEST_ATTEMPT, Outcome, TryLook};
use super::token_sender::AskedCredential;
use crate::credential_call::Wanted;
use crate::retry::clock::{GrantedWait, passes};
use crate::retry::outermost::{Promise, may_block};
use crate::retry::owed::OwedEnd;
use crate::retry::programs_own::Shared;
use crate::retry::run::{SharedPanic, caught, next_request_number};
use crate::retry::steps::{PAUSE_AFTER_NO, WhyNoToken};
use crate::retry::strategy::RetryStrategy;
use crate::retry::{RequestKind, RetryContext, RetryFailure, StorageMemory, TryResult};

/// A run and the number of its fetch. The task of the run and its promise share it: if the task's own code panics, only its hold on the run goes,
/// and what can block as it is dropped stays here until those who wait have been told.
pub(super) struct SharedRun {
    fetch: OnceLock<u64>,
    run: Mutex<TokenRun>,
}

impl SharedRun {
    pub(super) fn new(run: TokenRun) -> Arc<Self> {
        Arc::new(Self {
            fetch: OnceLock::new(),
            run: Mutex::new(run),
        })
    }

    /// Said once, in the step that begins the fetch.
    pub(super) fn is_for(&self, fetch: u64) {
        self.fetch.get_or_init(|| fetch);
    }

    #[cfg(test)]
    pub(super) fn fetch(&self) -> u64 {
        *self.fetch.get().unwrap()
    }

    #[cfg(test)]
    pub(super) fn has_in_hand(&self, panic: SharedPanic) {
        self.run.try_lock().unwrap().panic = Some((panic, Instant::now()));
    }

    pub(super) async fn is_carried_out(self: Arc<Self>) {
        if let Some(fetch) = self.fetch.get().copied() {
            let mut run = self.run.lock().await;
            while run.makes_a_try(fetch).await == Goes::On {}
        }
    }
}

/// The run gets to its end, or those who wait hear how it has gone.
pub(super) struct RunPromise {
    desk: Arc<SharedDesk>,
    run: Arc<SharedRun>,
    /// What was known of the last try as the run went.
    known: Option<TryResult>,
}

impl RunPromise {
    pub(super) fn new(desk: Arc<SharedDesk>, run: Arc<SharedRun>) -> Self {
        Self {
            desk,
            run,
            known: None,
        }
    }

    fn ends(&mut self, how: HowGone) {
        // Without a number, no fetch has begun.
        let Some(fetch) = self.run.fetch.get().copied() else {
            return;
        };
        // If the task is dropped, it still holds the run. But then it has stopped at a wait, and has no panic in hand.
        let in_hand = self.run.run.try_lock().ok();
        let in_hand = in_hand.as_ref().and_then(|run| run.panic.as_ref());
        let now = Instant::now();
        self.known = self.desk.step_without_date(|desk, out| {
            let Some((panic, called)) = in_hand else {
                return desk.is_gone(fetch, how, now, out);
            };
            // It came first (decision 0093, point 22). The pause is for the mistake (decision 0132, point 4).
            desk.has_broken(fetch, now);
            desk.strategy_panicked(fetch, panic, *called, now, out);
            None
        });
    }
}

/// The task has gone before this, so nobody holds the run. As that goes, the strategy hears what it is owed.
impl Drop for RunPromise {
    fn drop(&mut self) {
        if let Some(known) = self.known
            && let Ok(mut run) = self.run.run.try_lock()
            && let Some(owed) = &mut run.owed
        {
            owed.came_to(known);
        }
    }
}

impl Promise for RunPromise {
    fn was_lost(&mut self) {
        self.ends(HowGone::Lost);
    }

    fn was_at_fault(&mut self) {
        self.ends(HowGone::SpruitIsAtFault);
    }
}

pub(super) struct TokenRun {
    /// First, so that the strategy hears of the end before anything of the program's goes.
    owed: Option<OwedEnd>,
    /// What the strategy has panicked with, and when that call began.
    panic: Option<(SharedPanic, Instant)>,
    strategy: Shared<dyn RetryStrategy>,
    credential: Shared<dyn TokenCredential>,
    wanted: &'static Wanted<Token>,
    hub: Arc<StorageMemory>,
    desk: Arc<SharedDesk>,
    changes: watch::Receiver<()>,
    /// Those of the last question.
    words: RetryContext,
}

impl TokenRun {
    pub(super) fn new(
        desk: Arc<SharedDesk>,
        hub: Arc<StorageMemory>,
        strategy: Shared<dyn RetryStrategy>,
        credential: Shared<dyn TokenCredential>,
        wanted: &'static Wanted<Token>,
    ) -> Self {
        Self {
            owed: None,
            panic: None,
            strategy,
            credential,
            wanted,
            hub,
            changes: desk.changes(),
            desk,
            words: RetryContext {
                request_number: next_request_number(),
                kind: RequestKind::GetToken,
                failed_tries: 0,
                last_failure: None,
                http_status: None,
                elapsed: Duration::ZERO,
                time_left: None,
                requested_wait: None,
            },
        }
    }

    /// From the question for a wait to the end of the try, or of the fetch.
    async fn makes_a_try(&mut self, fetch: u64) -> Goes {
        // If each try fails at once and no wait is granted, nothing else here would let the program's other tasks run.
        task::consume_budget().await;
        let Some(granted) = self.asks(fetch, |strategy, next| strategy.wait_before(next)) else {
            return Goes::Over;
        };
        let Some(wait) = granted else {
            return self.gives_up(fetch);
        };
        self.owed = Some(OwedEnd::for_a_wait(self.strategy.clone(), self.words));
        let (goes, since) = self.desk.step(|desk, look, out| {
            let wait = GrantedWait::new(look.now, wait);
            (desk.wait_is_granted(fetch, wait, look, out), look.now)
        });
        if goes == Goes::Over || self.waits(fetch, since, wait).await == Goes::Over {
            return Goes::Over;
        }
        match self.asks(fetch, |strategy, next| strategy.may_send(next)) {
            None => Goes::Over,
            Some(false) => self.holds(fetch).await,
            Some(true) => self.calls_the_credential(fetch).await,
        }
    }

    /// Asks the strategy, as long as somebody has time left. `None` if the fetch has ended, also by a panic of the strategy.
    fn asks<T>(
        &mut self,
        fetch: u64,
        question: impl FnOnce(&dyn RetryStrategy, &RetryContext) -> T,
    ) -> Option<T> {
        let (time, called) = self.desk.step(|desk, look, out| {
            let goes = desk.limits_are_over(fetch, look, out);
            let time = desk.time(fetch, look).filter(|_| goes == Goes::On);
            (time, look.now)
        });
        let time = time?;
        self.words.elapsed = time.elapsed;
        self.words.time_left = time.left;
        if let Some(owed) = &mut self.owed {
            owed.was_asked(self.words);
        }
        let answer = caught(|| may_block(|| question(&*self.strategy, &self.words)));
        answer
            .map_err(|panic| self.strategy_panicked(fetch, SharedPanic::of(panic), called))
            .ok()
    }

    fn strategy_panicked(&mut self, fetch: u64, panic: SharedPanic, called: Instant) {
        // It is in hand before the step: if that panics, this one came first.
        let (panic, _) = self.panic.insert((panic, called));
        let now = Instant::now();
        self.desk
            .step_without_date(|desk, out| desk.strategy_panicked(fetch, panic, called, now, out));
    }

    fn gives_up(&self, fetch: u64) -> Goes {
        let why = if self.words.failed_tries == 0 {
            WhyNoToken::Refused
        } else {
            WhyNoToken::GivenUp
        };
        self.desk
            .step(|desk, look, out| desk.strategy_gives_up(fetch, why, look, out))
    }

    /// The strategy has said no.
    async fn holds(&mut self, fetch: u64) -> Goes {
        let goes = self
            .desk
            .step(|desk, look, out| desk.try_may_not_go(fetch, look, out));
        if goes == Goes::Over || self.tells_the_strategy(fetch) == Goes::Over {
            return Goes::Over;
        }
        self.waits(fetch, Instant::now(), PAUSE_AFTER_NO).await
    }

    /// Makes the call of `ended` that is owed.
    fn tells_the_strategy(&mut self, fetch: u64) -> Goes {
        let called = Instant::now();
        let told = self
            .owed
            .take()
            .map_or(Ok(()), |owed| may_block(|| owed.tell()));
        match told {
            Ok(()) => Goes::On,
            Err(panic) => {
                self.strategy_panicked(fetch, SharedPanic::of(panic), called);
                Goes::Over
            }
        }
    }

    /// Waits so long, or until nobody waits for the fetch any more.
    async fn waits(&mut self, fetch: u64, since: Instant, length: Duration) -> Goes {
        loop {
            let (goes, left) = self.desk.step(|desk, look, out| {
                let goes = desk.limits_are_over(fetch, look, out);
                (goes, desk.time(fetch, look).and_then(|time| time.left))
            });
            if goes == Goes::Over || since.elapsed() >= length {
                return goes;
            }
            self.something_happens(Some((since, length)), left).await;
        }
    }

    /// Comes back at the end of that time, or when the last limit is over, or when who waits has changed.
    async fn something_happens(
        &mut self,
        timer: Option<(Instant, Duration)>,
        left: Option<Duration>,
    ) {
        let timer = async {
            match timer {
                Some((since, length)) => passes(since, length).await,
                None => std::future::pending().await,
            }
        };
        let limit = async {
            match left {
                Some(left) => time::sleep(left).await,
                None => std::future::pending().await,
            }
        };
        tokio::select! {
            biased;
            () = timer => {}
            () = limit => {}
            // The desk has the other end, and this run has a share of that. A change from before the last look wakes this too, and only costs a look.
            _ = self.changes.changed() => {}
        }
    }

    async fn calls_the_credential(&mut self, fetch: u64) -> Goes {
        let (goes, called) = self
            .desk
            .step(|desk, look, out| (desk.try_begins(fetch, look, out), look.now));
        if goes == Goes::Over {
            return Goes::Over;
        }
        let credential = self.credential.clone();
        let (desk, hub) = (Arc::clone(&self.desk), Arc::clone(&self.hub));
        // The machine's clock is not asked for that: what becomes of the answer doesn't count.
        let is_received = move |came: &Came| {
            desk.step_without_date(|desk, _| desk.answer_is_received(fetch, came, &hub));
        };
        let mut asked =
            AskedCredential::asking_for(self.wanted, &Handle::current(), credential, is_received);
        let (look, came) = self.looks_at_the_try(fetch, called, &mut asked).await;
        match (look, came) {
            (TryLook::TokenCame, Some(came)) => self.stores(fetch, came),
            (TryLook::Failed, _) => {
                self.words.failed_tries = self.words.failed_tries.saturating_add(1);
                self.words.last_failure = Some(RetryFailure::NoToken);
                self.tells_the_strategy(fetch)
            }
            _ => Goes::Over,
        }
    }

    /// Waits for the credential, for the end of its 30 seconds and for the limits together. Whatever comes, one step decides about it.
    async fn looks_at_the_try(
        &mut self,
        fetch: u64,
        called: Instant,
        asked: &mut AskedCredential,
    ) -> (TryLook, Option<Came>) {
        let mut came: Option<Came> = None;
        loop {
            let (look, left, mark_counts) = self.desk.step(|desk, look, out| {
                let came = came.as_ref();
                let said = desk.looks_at_the_try(fetch, called, came, &self.hub, look, out);
                // Before the answers go out: from now on, the strategy hears this, whatever happens.
                if let (Some(owed), Some(result)) = (&mut self.owed, result_of(said)) {
                    owed.came_to(result);
                }
                let left = desk.time(fetch, look).and_then(|time| time.left);
                (said, left, desk.waits_for_the_mark(fetch))
            });
            if look != TryLook::GoesOn {
                return (look, came);
            }
            // A clock that is asked here once more could be past the mark, although that look was not. Then nothing would ever look again.
            let mark = mark_counts.then_some((called, LONGEST_ATTEMPT));
            tokio::select! {
                biased;
                next = &mut asked.came => {
                    came = Some(next.unwrap_or_else(|_| nothing_came()));
                }
                () = self.something_happens(mark, left) => {}
            }
        }
    }

    /// The strategy hears of the token first (decision 0126, point 2).
    fn stores(&mut self, fetch: u64, came: Came) -> Goes {
        if self.tells_the_strategy(fetch) == Goes::On
            && let Outcome::Token(token) = came.what
        {
            self.desk
                .step(|desk, look, out| desk.token_is_stored(fetch, &token, look, out));
        }
        Goes::Over
    }
}

/// What the strategy is told of a try. `None` as long as nothing is known.
fn result_of(look: TryLook) -> Option<TryResult> {
    match look {
        TryLook::GoesOn => None,
        TryLook::TokenCame => Some(TryResult::Answered),
        TryLook::Failed | TryLook::EndedFailed => Some(TryResult::Failed),
        TryLook::EndedAbandoned => Some(TryResult::Abandoned),
    }
}

/// The credential's task says something in any case. If it has not, the mistake is Spruit's.
fn nothing_came() -> Came {
    Came {
        at: Instant::now(),
        what: Outcome::SpruitIsAtFault,
    }
}
