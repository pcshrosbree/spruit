//! The token that all requests of a hub to storage share: what a request does to get it.

use std::future;
use std::sync::Arc;
use std::time::Duration;

use azure_core::credentials::TokenCredential;
use tokio::runtime::Handle;
use tokio::task::yield_now;
use tokio::time::Instant;

use super::held_place::{AskedHere, HeldPlace};
use super::shared_desk::SharedDesk;
use super::token::{Mark, Token};
use super::token_desk::{Answer, GoesOut, Need, Own, Taken};
use super::token_run::{RunPromise, SharedRun, TokenRun};
use super::token_sender::{FOR_A_HUB, FOR_STORAGE};
use crate::credential_call::Wanted;
use crate::date_clock::DateClock;
use crate::retry::StorageMemory;
use crate::retry::clock::TimeLimit;
use crate::retry::outermost::Promised;
use crate::retry::programs_own::Shared;
use crate::retry::run::NotReady;
use crate::retry::steps::WhyNoToken;
use crate::retry::strategy::RetryStrategy;

/// Each open hub has one for storage, and one for the questions that go to the hub over HTTPS.
///
/// The program has to make its credential for the storage account's tenant. If storage names another one, nothing here can ask for a token
/// of that tenant: Azure's interface for a credential has no place for it in Rust (decision 0124, points 1 and 3).
pub(crate) struct TokenKeeper {
    credential: Shared<dyn TokenCredential>,
    wanted: &'static Wanted<Token>,
    strategy: Shared<dyn RetryStrategy>,
    hub: Arc<StorageMemory>,
    desk: Arc<SharedDesk>,
}

/// What a request does with the answer to its wait.
#[derive(Debug)]
pub(super) enum Then {
    /// A good one is held.
    Has(Mark),
    /// A token had come, and this is what the desk says of the one that is held.
    Takes(Taken),
    /// The runtime that fetched has ended.
    WasLost,
    AsksAgain,
    Ends(NotReady),
}

impl TokenKeeper {
    pub(crate) fn new(
        credential: Arc<dyn TokenCredential>,
        strategy: Arc<dyn RetryStrategy>,
        hub: Arc<StorageMemory>,
        since_1970: DateClock,
    ) -> Self {
        Self::wanting(FOR_STORAGE, credential, strategy, hub, since_1970)
    }

    /// For questions to a hub. `memory` is of these questions alone: what storage has had says nothing about the hub.
    pub(crate) fn for_a_hub(
        credential: Arc<dyn TokenCredential>,
        strategy: Arc<dyn RetryStrategy>,
        memory: Arc<StorageMemory>,
        since_1970: DateClock,
    ) -> Self {
        Self::wanting(FOR_A_HUB, credential, strategy, memory, since_1970)
    }

    fn wanting(
        wanted: &'static Wanted<Token>,
        credential: Arc<dyn TokenCredential>,
        strategy: Arc<dyn RetryStrategy>,
        hub: Arc<StorageMemory>,
        since_1970: DateClock,
    ) -> Self {
        Self {
            credential: Shared::of(credential),
            wanted,
            strategy: Shared::of(strategy),
            hub,
            desk: Arc::new(SharedDesk::new(since_1970)),
        }
    }

    #[cfg(test)]
    pub(super) fn desk(&self) -> &SharedDesk {
        &self.desk
    }

    /// The memory of the hub that this belongs to.
    pub(super) fn hub(&self) -> &Arc<StorageMemory> {
        &self.hub
    }

    /// Sees to it that a token is held with which the present try can go on, and fetches one if need be. `own` is what the try remembers of its last look. It is
    /// set anew here.
    ///
    /// A token that has already run out when it comes is fetched once more, and the next one is taken as it is (decision 0124, point 4). Once the
    /// strategy has said no to the try, that happens only if it hasn't yet (decision 0133, point 7). A fetch that is lost with its runtime is made
    /// once more too (decision 0132, point 3).
    pub(super) async fn token(
        &self,
        need: Need,
        own: &mut Option<Own>,
        limit: TimeLimit,
        place: &HeldPlace,
    ) -> Result<(), NotReady> {
        let before = own.as_ref();
        let heard_a_no = before.is_some_and(|own| own.heard_a_no);
        let had_fetched_anew = before.is_some_and(|own| own.has_fetched_anew);
        let mut has_fetched_anew = heard_a_no && had_fetched_anew;
        let mut has_lost_one = false;
        let (mark, had_run_out) = loop {
            let answer = match self.asks(need, own.as_ref(), limit, place).await {
                Asked::Has { mark, had_run_out } => break (mark, had_run_out),
                Asked::TimeIsUp => return Err(NotReady::TimeIsUp),
                Asked::Waited(answer) => answer,
            };
            match self.takes(answer, limit, heard_a_no, has_fetched_anew) {
                Then::Has(mark) => break (mark, false),
                Then::Takes(Taken::Has { mark, had_run_out }) => break (mark, had_run_out),
                Then::Takes(Taken::NeedsAnother(now)) => {
                    has_fetched_anew = true;
                    *own = Some(now);
                }
                Then::Takes(Taken::AsksAgain) => {}
                Then::WasLost if has_lost_one => {
                    return Err(NotReady::NoToken(WhyNoToken::Failed));
                }
                Then::WasLost => {
                    has_lost_one = true;
                    // It fetches anew, whatever its last look was about.
                    *own = None;
                }
                Then::AsksAgain => {}
                Then::Ends(why) => return Err(why),
            }
            // Whoever polls this sees now that the request is over, if it is. Then nobody hears of another fetch (decision 0126, point 3).
            yield_now().await;
        };
        *own = Some(Own {
            mark,
            had_run_out,
            heard_a_no,
            has_fetched_anew: had_fetched_anew || has_fetched_anew,
            needs_a_newer_one: false,
        });
        Ok(())
    }

    /// The token for a question to a hub, which has one try.
    ///
    /// A good one that is held is used as it is, also in its last five minutes: a question has less time than the 30 seconds with which a request may wait for
    /// the next one (decision 0107, point 4). So a token is fetched only if there is no good one. It has no limit of its own: whoever asks drops it.
    pub(crate) async fn for_a_question(&self) -> Result<Token, NotReady> {
        let limit = TimeLimit::starting_now(None);
        let place = HeldPlace::default();
        self.token(Need::Good, &mut None, limit, &place).await?;
        let goes_out = self.try_goes_out();
        goes_out
            .map(|goes_out| goes_out.token)
            .ok_or(NotReady::NoToken(WhyNoToken::SpruitIsAtFault))
    }

    /// The same, and the token that is held then. That is no look.
    #[cfg(test)]
    pub(super) async fn gets(
        &self,
        need: Need,
        own: &mut Option<Own>,
        limit: TimeLimit,
        place: &HeldPlace,
    ) -> Result<Token, NotReady> {
        self.token(need, own, limit, place).await?;
        let held = self.desk.step_without_date(|desk, _| desk.held_token());
        Ok(held.unwrap())
    }

    /// What a try goes out with, right before it does. `None` only if nobody has looked for a token before.
    pub(super) fn try_goes_out(&self) -> Option<GoesOut> {
        self.desk.step(|desk, look, _| desk.try_goes_out(look))
    }

    async fn asks(
        &self,
        need: Need,
        own: Option<&Own>,
        limit: TimeLimit,
        place: &HeldPlace,
    ) -> Asked {
        let run = SharedRun::new(TokenRun::new(
            Arc::clone(&self.desk),
            Arc::clone(&self.hub),
            self.strategy.clone(),
            self.credential.clone(),
            self.wanted,
        ));
        // The promise is there before the fetch is. If no task gets it, those who wait hear that Spruit is at fault.
        let promise = RunPromise::new(Arc::clone(&self.desk), Arc::clone(&run));
        let promised = Promised::new(promise);
        let (answer, begins, keeping) = match place.asks(&self.desk, need, own, limit, &run) {
            // The program has dropped the request. Its task hears of it at its next step.
            None => return future::pending().await,
            Some(AskedHere::Has { mark, had_run_out }) => {
                return Asked::Has { mark, had_run_out };
            }
            Some(AskedHere::TimeIsUp) => return Asked::TimeIsUp,
            Some(AskedHere::Waits {
                answer,
                begins,
                keeping,
            }) => (answer, begins, keeping),
        };
        if begins {
            // Whoever asks for a token runs in a runtime with timers already.
            if let Ok(runtime) = Handle::try_current() {
                runtime.spawn(promised.around(run.is_carried_out()));
            } else {
                drop(promised);
            }
        }
        let answer = answer.await;
        drop(keeping);
        match answer {
            Ok(answer) => Asked::Waited(answer),
            // The place was given back: the program has dropped the request.
            Err(_) => future::pending().await,
        }
    }

    /// First of all, a request looks at its own limit. Only two answers go before that: a panic of the strategy that nobody else can take, and that no
    /// token has come and none will, if no good one is held (decision 0133, point 3).
    ///
    /// Then a good token that is held now is used, however the fetch has ended, and also if only the strategy's wait was too long for this request (decision
    /// 0144, point 1). Only a panic of the strategy goes before that. And one that joined after the end of a try has waited for nothing: it asks like every
    /// other one.
    pub(super) fn takes(
        &self,
        answer: Answer,
        limit: TimeLimit,
        heard_a_no: bool,
        has_fetched_anew: bool,
    ) -> Then {
        if limit.left_at(Instant::now()) == Some(Duration::ZERO) {
            return Then::Ends(match answer {
                Answer::StrategyPanicked {
                    panic,
                    also_after_the_limit: true,
                } => NotReady::StrategyPanicked(panic),
                Answer::NoToken(why) if self.good_one().is_none() => NotReady::NoToken(why),
                Answer::NoToken(_)
                | Answer::StrategyPanicked { .. }
                | Answer::TimeIsUp
                | Answer::LookAtTheDesk
                | Answer::Came(_)
                | Answer::AskAgain
                | Answer::Lost
                | Answer::SpruitIsAtFault => NotReady::TimeIsUp,
            });
        }
        let without_a_good_one = match answer {
            Answer::StrategyPanicked { panic, .. } => {
                return Then::Ends(NotReady::StrategyPanicked(panic));
            }
            Answer::Came(came) => {
                return Then::Takes(self.desk.step(|desk, look, _| {
                    desk.token_is_taken(came, heard_a_no, has_fetched_anew, look)
                }));
            }
            Answer::AskAgain => return Then::AsksAgain,
            Answer::TimeIsUp => Then::Ends(NotReady::TimeIsUp),
            Answer::NoToken(why) => Then::Ends(NotReady::NoToken(why)),
            Answer::LookAtTheDesk => Then::AsksAgain,
            Answer::Lost => Then::WasLost,
            Answer::SpruitIsAtFault => Then::Ends(NotReady::NoToken(WhyNoToken::SpruitIsAtFault)),
        };
        self.good_one().map_or(without_a_good_one, Then::Has)
    }

    /// The clock is asked only if there is something to ask it for: after a mistake, it can be what is broken.
    fn good_one(&self) -> Option<Mark> {
        let holds_one = self.desk.step_without_date(|desk, _| desk.holds_one());
        if holds_one {
            self.desk.step(|desk, look, _| desk.good_one(look))
        } else {
            None
        }
    }
}

enum Asked {
    Has { mark: Mark, had_run_out: bool },
    TimeIsUp,
    Waited(Answer),
}
