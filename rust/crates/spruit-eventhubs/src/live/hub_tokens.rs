//! The tokens for one hub: fetches them from the program's credential, and holds the one that is good.
//!
//! All receivers of the hub share it. One fetch is under way at a time. A credential that blocks its thread is still under way, also after nobody
//! waits for it any more, so it never blocks a second one.

use std::collections::VecDeque;
use std::sync::{Arc, Mutex, MutexGuard, PoisonError};
use std::time::Duration;

use azure_core::credentials::{AccessToken, TokenCredential};
use tokio::runtime::Handle;
use tokio::sync::Semaphore;

use super::hub::EndingKind;
use super::talk::token_exchange::HubToken;
use crate::credential_call::{AskedCredential, Came, Outcome, Wanted};
use crate::date_clock::DateClock;
use crate::retry::programs_own::Shared;

/// So many tokens can go out in one try to open (ITEM-25).
const MOST_IN_A_TRY: usize = 3;
/// So many refused tokens are remembered.
const MOST_REFUSED: usize = MOST_IN_A_TRY;

/// It is for Event Hubs, in every namespace.
const WANTED: Wanted<HubToken> = Wanted {
    scope: "https://eventhubs.azure.net/.default",
    of: |token| Some(hub_token(token)),
};

fn hub_token(token: &AccessToken) -> HubToken {
    // A time before 1970 has passed.
    let runs_out = u64::try_from(token.expires_on.unix_timestamp())
        .map(|seconds| Duration::new(seconds, token.expires_on.nanosecond()))
        .unwrap_or_default();
    HubToken {
        token: token.token.clone(),
        runs_out,
    }
}

/// A token for an opening.
pub(super) struct Given {
    pub(super) token: HubToken,
    /// Whether it was fetched for this opening. If the hub refuses such a one, no other would help.
    pub(super) is_fresh: bool,
}

/// What the receivers share.
#[derive(Default)]
struct Notes {
    /// It is never a refused one.
    held: Option<HubToken>,
    /// The last ones that a hub has refused, the newest at the end. Another receiver can have one of them in hand.
    refused: VecDeque<HubToken>,
}

/// See the module. A clone is the same.
#[derive(Clone)]
pub(crate) struct HubTokens(Arc<Shares>);

struct Shares {
    credential: Shared<dyn TokenCredential>,
    since_1970: DateClock,
    /// Has one place. The call of the credential holds it until that has let go of its thread.
    turn: Arc<Semaphore>,
    notes: Mutex<Notes>,
}

impl HubTokens {
    pub(crate) fn new(credential: Arc<dyn TokenCredential>, since_1970: DateClock) -> Self {
        Self(Arc::new(Shares {
            credential: Shared::of(credential),
            since_1970,
            turn: Arc::new(Semaphore::new(1)),
            notes: Mutex::default(),
        }))
    }

    /// The time by the clock that says when a token runs out.
    pub(super) fn since_1970(&self) -> Duration {
        (self.0.since_1970)()
    }

    fn has_run_out(&self, token: &HubToken) -> bool {
        token.runs_out <= self.since_1970()
    }

    /// For an opening: the one that is held, or a new one. One that has run out as it comes is fetched once more. If the next one has run out
    /// too, it goes to the hub all the same, since the clock here can be the one that is wrong (ITEM-25).
    ///
    /// `refused` are the ones that the hub has refused in this try. None of them comes again. The last one that a try can have is always a new one.
    ///
    /// It has no limit of its own.
    pub(super) async fn for_an_opening(&self, refused: &[HubToken]) -> Result<Given, EndingKind> {
        let may_be_held = refused.len().saturating_add(1) < MOST_IN_A_TRY;
        let is_new = |token: &HubToken| !refused.iter().any(|before| before.is(token));
        // The credential can have given a refused one again meanwhile, for another opening.
        let is_good = |held: &HubToken| may_be_held && is_new(held) && !self.has_run_out(held);
        let first = self.fetched(is_good, is_new, true).await?;
        if !self.has_run_out(&first.token) {
            return Ok(first);
        }
        self.fetched(is_good, is_new, true).await
    }

    /// For a renewal: one that runs out later than the last one that the hub has taken. If another receiver of the hub has got such a one, it is that.
    /// It is held only once the hub [has taken](Self::was_taken) it.
    pub(super) async fn later_than(&self, runs_out: Duration) -> Result<Given, EndingKind> {
        let later = |token: &HubToken| token.runs_out > runs_out;
        let is_good = |held: &HubToken| later(held) && !self.has_run_out(held);
        // A receiver that is open has one that is still good. So it waits for another than one that a hub has refused.
        let is_new = |token: &HubToken| !self.is_refused(token);
        let given = self.fetched(is_good, is_new, false).await?;
        if !later(&given.token) {
            return Err(EndingKind::NoToken);
        }
        Ok(given)
    }

    /// The one that is held, if it `is_enough`, or a new one. That is held from now on if it `is_to_be_held`. If the credential gives one that isn't
    /// `new`, that counts as refused once more, without a word to the hub.
    async fn fetched(
        &self,
        is_enough: impl Fn(&HubToken) -> bool,
        is_new: impl Fn(&HubToken) -> bool,
        is_to_be_held: bool,
    ) -> Result<Given, EndingKind> {
        let enough = || {
            let notes = self.notes();
            let held = notes.held.as_ref().filter(|held| is_enough(held)).cloned();
            held.map(|token| Given {
                token,
                is_fresh: false,
            })
        };
        // Without a turn: a call that is under way can take minutes.
        if let Some(held) = enough() {
            return Ok(held);
        }
        // Nobody closes it, so no test shows an error here. Both this and the call hold it: the next in turn looks only once the token is held, and once the call has let go.
        let turn = Arc::clone(&self.0.turn)
            .acquire_owned()
            .await
            .map_err(|_| EndingKind::SpruitIsAtFault)?;
        let turn = Arc::new(turn);
        // The call before this one can have brought it.
        if let Some(held) = enough() {
            return Ok(held);
        }
        let of_the_call = Arc::clone(&turn);
        let holds_the_turn = move |_: &Came<HubToken>| {
            let _ = &of_the_call;
        };
        let credential = self.0.credential.clone();
        let mut asked =
            AskedCredential::asking_for(&WANTED, &Handle::current(), credential, holds_the_turn);
        match (&mut asked.came).await.map(|came| came.what) {
            Ok(Outcome::Token(token)) if !is_new(&token) => Err(EndingKind::TokenRefused),
            Ok(Outcome::Token(token)) => {
                if is_to_be_held {
                    // The credential stands by it, so a hub may be asked once more.
                    self.notes().refused.retain(|refused| !refused.is(&token));
                    self.was_taken(&token);
                }
                Ok(Given {
                    token,
                    is_fresh: true,
                })
            }
            Ok(Outcome::None) => Err(EndingKind::NoToken),
            // The runtime ends.
            Ok(Outcome::Lost) => Err(EndingKind::ConnectionFailed),
            // No test shows it: nothing between the credential's answer and here can fail.
            Ok(Outcome::SpruitIsAtFault) | Err(_) => Err(EndingKind::SpruitIsAtFault),
        }
    }

    /// The next opening gets this one if it is still good by then, unless the one that is held runs out later, or a hub has refused this one.
    pub(super) fn was_taken(&self, token: &HubToken) {
        let mut notes = self.notes();
        let runs_out_later =
            (notes.held.as_ref()).is_none_or(|held| held.runs_out < token.runs_out);
        if runs_out_later && !notes.has_refused(token) {
            notes.held = Some(token.clone());
        }
    }

    /// The hub has refused this one. It goes out nowhere any more, unless the credential gives it again for another try.
    pub(super) fn was_refused(&self, token: &HubToken) {
        let mut notes = self.notes();
        if notes.held.as_ref().is_some_and(|held| held.is(token)) {
            notes.held = None;
        }
        if !notes.has_refused(token) {
            if notes.refused.len() >= MOST_REFUSED {
                notes.refused.pop_front();
            }
            notes.refused.push_back(token.clone());
        }
    }

    /// Whether a hub has refused it, perhaps to another receiver.
    pub(super) fn is_refused(&self, token: &HubToken) -> bool {
        self.notes().has_refused(token)
    }

    /// The credential is being asked, also if nobody waits for it any more.
    #[cfg(test)]
    pub(super) fn is_fetching(&self) -> bool {
        self.0.turn.available_permits() == 0
    }

    fn notes(&self) -> MutexGuard<'_, Notes> {
        self.0.notes.lock().unwrap_or_else(PoisonError::into_inner)
    }
}

impl Notes {
    fn has_refused(&self, token: &HubToken) -> bool {
        self.refused.iter().any(|refused| refused.is(token))
    }
}
