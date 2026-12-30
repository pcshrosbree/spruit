//! A token for storage, as it goes on a request.

use std::fmt;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::Duration;

use azure_core::credentials::AccessToken;
use reqwest::header::HeaderValue;

/// With less than that left, a new token is fetched before the next try (decision 0107, point 1).
const TIME_TO_RENEW: Duration = Duration::from_secs(5 * 60);

/// The value of the header `Authorization`, and until when it is good. Nothing prints either.
#[derive(Clone)]
pub(crate) struct Token {
    header: HeaderValue,
    /// Since 1970.
    runs_out: Duration,
    /// All copies share it. The same text can come again, and is another token then.
    known: Arc<Known>,
}

/// Which token it is, and what is known of it. It has nothing of the token itself, so a request can keep it.
#[derive(Clone)]
pub(super) struct Mark(Arc<Known>);

/// What becomes known of a token after it has come. Each only ever becomes true.
#[derive(Default)]
struct Known {
    is_refused: AtomicBool,
    /// A look has found it good.
    was_good: AtomicBool,
}

impl Token {
    /// `None` if the credential gave a text that no header can hold.
    pub(super) fn of(token: &AccessToken) -> Option<Self> {
        let mut header = HeaderValue::from_str(&format!("Bearer {}", token.token.secret())).ok()?;
        // The HTTP client leaves such a value out of what it prints.
        header.set_sensitive(true);
        // A time before 1970 has passed.
        let runs_out = u64::try_from(token.expires_on.unix_timestamp())
            .map(|seconds| Duration::new(seconds, token.expires_on.nanosecond()))
            .unwrap_or_default();
        Some(Self {
            header,
            runs_out,
            known: Arc::default(),
        })
    }

    pub(super) fn header(&self) -> &HeaderValue {
        &self.header
    }

    /// Storage has answered 401 to a request with this token. Every try that holds it sees that from now on.
    pub(super) fn was_refused(&self) {
        self.known.is_refused.store(true, Ordering::Relaxed);
    }

    pub(super) fn is_refused(&self) -> bool {
        self.known.is_refused.load(Ordering::Relaxed)
    }

    /// A look that counts has found it good. That is known from now on.
    pub(super) fn was_found_good(&self) {
        self.known.was_good.store(true, Ordering::Relaxed);
    }

    /// Whether it was found good once. If not, it had run out when it came.
    pub(super) fn was_good(&self) -> bool {
        self.known.was_good.load(Ordering::Relaxed)
    }

    pub(super) fn mark(&self) -> Mark {
        Mark(Arc::clone(&self.known))
    }

    /// Whether the mark is that of this token. Another one with the same text has another.
    pub(super) fn is(&self, mark: &Mark) -> bool {
        Arc::ptr_eq(&self.known, &mark.0)
    }

    /// By the clock of the machine. Storage has a clock of its own, and what it says counts (decision 0124).
    pub(super) fn has_run_out(&self, since_1970: Duration) -> bool {
        self.runs_out <= since_1970
    }

    pub(super) fn ends_no_later_than(&self, other: &Self) -> bool {
        self.runs_out <= other.runs_out
    }

    /// Whether less than five minutes are left, or none.
    pub(super) fn has_little_time(&self, since_1970: Duration) -> bool {
        self.runs_out.saturating_sub(since_1970) < TIME_TO_RENEW
    }

    /// Whether a try may still ask for leave with it.
    pub(super) fn is_good(&self, since_1970: Duration) -> bool {
        !self.is_refused() && !self.has_run_out(since_1970)
    }
}

impl Mark {
    pub(super) fn is_refused(&self) -> bool {
        self.0.is_refused.load(Ordering::Relaxed)
    }
}

impl fmt::Debug for Mark {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        formatter.write_str("Mark")
    }
}

impl fmt::Debug for Token {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        formatter.write_str("Token")
    }
}
