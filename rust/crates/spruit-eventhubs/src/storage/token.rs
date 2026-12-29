//! A token for storage, as it goes on a request.

use std::fmt;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::Duration;

use azure_core::credentials::AccessToken;
use reqwest::header::HeaderValue;

/// The value of the header `Authorization`, and until when it is good. Nothing prints either.
#[derive(Clone)]
pub(crate) struct Token {
    header: HeaderValue,
    /// Since 1970.
    runs_out: Duration,
    /// All copies share it.
    is_refused: Arc<AtomicBool>,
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
            is_refused: Arc::default(),
        })
    }

    pub(super) fn header(&self) -> &HeaderValue {
        &self.header
    }

    /// Storage has answered 401 to a request with this token. Every try that holds it sees that from now on.
    pub(super) fn was_refused(&self) {
        self.is_refused.store(true, Ordering::Relaxed);
    }

    pub(super) fn is_refused(&self) -> bool {
        self.is_refused.load(Ordering::Relaxed)
    }

    /// Whether the two are copies of one. Another one with the same text is not.
    pub(super) fn is(&self, other: &Self) -> bool {
        Arc::ptr_eq(&self.is_refused, &other.is_refused)
    }

    /// By the clock of the machine. Storage has a clock of its own, and what it says counts (decision 0124).
    pub(super) fn has_run_out(&self, since_1970: Duration) -> bool {
        self.runs_out <= since_1970
    }

    /// Whether a try may still ask for leave with it.
    pub(super) fn is_good(&self, since_1970: Duration) -> bool {
        !self.is_refused() && !self.has_run_out(since_1970)
    }
}

impl fmt::Debug for Token {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        formatter.write_str("Token")
    }
}
