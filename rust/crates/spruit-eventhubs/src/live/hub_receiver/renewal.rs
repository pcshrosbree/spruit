//! When a receiver that is open needs its next token (decision 0110, point 14, and ITEM-25).

use std::time::Duration;

use tokio::time::Instant;

use crate::live::talk::token_exchange::HubToken;

/// So long before a token runs out, the next one is fetched.
const TIME_TO_RENEW: Duration = Duration::from_secs(5 * 60);
/// So long an attempt has to fetch a token and hand it to the hub.
const LONGEST_ATTEMPT: Duration = Duration::from_secs(30);
/// So long after an attempt that brought nothing, the next one begins. So it does behind a new token with little time left.
const PAUSE: Duration = Duration::from_secs(30);

/// What is due.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum Due {
    Nothing,
    /// The next token is to be fetched.
    Fetch,
    /// The time of the attempt is over.
    GiveUp,
}

/// One attempt.
struct Attempt {
    ends_at: Instant,
    /// Once it has come. The hub has it then.
    token: Option<HubToken>,
}

/// See the module. It begins once the hub has taken the first token.
pub(super) struct Renewal {
    /// When the token runs out that the hub has taken last, since 1970.
    runs_out: Duration,
    /// No attempt begins before that.
    pause_ends_at: Instant,
    attempt: Option<Attempt>,
}

impl Renewal {
    /// The first attempt waits for no pause.
    pub(super) const fn new(runs_out: Duration, now: Instant) -> Self {
        Self {
            runs_out,
            pause_ends_at: now,
            attempt: None,
        }
    }

    /// Of the token that the hub has taken last.
    pub(super) const fn runs_out(&self) -> Duration {
        self.runs_out
    }

    pub(super) fn looks(&mut self, now: Instant, since_1970: Duration) -> Due {
        if let Some(attempt) = &self.attempt {
            if attempt.ends_at > now {
                return Due::Nothing;
            }
            self.has_failed(now);
            return Due::GiveUp;
        }
        if self.next_attempt(now, since_1970) > now {
            return Due::Nothing;
        }
        self.attempt = Some(Attempt {
            ends_at: after(now, LONGEST_ATTEMPT),
            token: None,
        });
        Due::Fetch
    }

    /// When to look again.
    pub(super) fn wakes_at(&self, now: Instant, since_1970: Duration) -> Instant {
        self.attempt.as_ref().map_or_else(
            || self.next_attempt(now, since_1970),
            |attempt| attempt.ends_at,
        )
    }

    fn next_attempt(&self, now: Instant, since_1970: Duration) -> Instant {
        let left = self.runs_out.saturating_sub(since_1970);
        after(now, left.saturating_sub(TIME_TO_RENEW)).max(self.pause_ends_at)
    }

    /// The hub gets this one now.
    pub(super) fn goes_to_the_hub(&mut self, token: HubToken) {
        if let Some(attempt) = &mut self.attempt {
            attempt.token = Some(token);
        }
    }

    /// The attempt is over. Its token is given back, if this has handed one over.
    pub(super) fn has_failed(&mut self, now: Instant) -> Option<HubToken> {
        self.pause_ends_at = after(now, PAUSE);
        self.attempt.take().and_then(|attempt| attempt.token)
    }

    /// The hub has taken a token that runs out then. It is given back, if this has handed it over.
    pub(super) fn is_taken(
        &mut self,
        runs_out: Duration,
        now: Instant,
        since_1970: Duration,
    ) -> Option<HubToken> {
        self.runs_out = runs_out;
        let has_little_time = runs_out.saturating_sub(since_1970) < TIME_TO_RENEW;
        self.pause_ends_at = if has_little_time {
            after(now, PAUSE)
        } else {
            now
        };
        self.attempt.take().and_then(|attempt| attempt.token)
    }
}

/// A token can be good for longer than a clock can say. Whoever looks again a day later loses nothing.
fn after(now: Instant, time: Duration) -> Instant {
    const DAY: Duration = Duration::from_secs(24 * 60 * 60);
    now.checked_add(time.min(DAY)).unwrap_or(now)
}
