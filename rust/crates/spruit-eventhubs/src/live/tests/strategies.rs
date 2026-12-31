//! Retry strategies for the tests of a live read.

use std::collections::VecDeque;
use std::panic;
use std::sync::{Arc, Mutex, PoisonError};
use std::time::Duration;

use crate::live::hub_tries::{HubAccess, USUAL_LIMIT};
use crate::live::silence::SilenceTime;
use crate::retry::backoff::Backoff;
use crate::retry::programs_own::Shared;
use crate::retry::strategy::RetryStrategy;
use crate::retry::{RequestKind, RetryContext, TryResult};

/// Spruit's own strategy and limit.
pub(crate) fn usual() -> HubAccess {
    asking(Arc::<Backoff>::default(), Some(USUAL_LIMIT))
}

/// It waits for nothing and tries for ever.
pub(crate) fn at_once() -> HubAccess {
    asking(Arc::<Noting>::default(), None)
}

pub(crate) fn asking(
    strategy: Arc<impl RetryStrategy + 'static>,
    limit: Option<Duration>,
) -> HubAccess {
    HubAccess {
        strategy: Shared::of(strategy),
        limit,
        memory: Arc::default(),
        silence: silence(Duration::MAX),
    }
}

/// The hub is asked after so long, to the moment.
pub(crate) fn silence(time: Duration) -> SilenceTime {
    SilenceTime { time, share: || 0 }
}

/// A call of the strategy.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Call {
    Wait,
    May,
    Ended,
}

/// It does what the test says, and writes down what it hears.
#[derive(Debug, Default)]
pub(crate) struct Noting(Mutex<Notes>);

#[derive(Debug, Default)]
struct Notes {
    /// Its next waits. After those, it waits for nothing.
    waits: VecDeque<Option<Duration>>,
    /// So often it says no when it is asked whether a try may go out.
    noes: usize,
    panics_in: Option<Call>,
    heard: Vec<String>,
    /// Of the last call.
    last: Option<RetryContext>,
}

impl Noting {
    pub(crate) fn waiting(waits: impl IntoIterator<Item = Option<Duration>>) -> Arc<Self> {
        let strategy = Arc::<Self>::default();
        strategy.0.lock().unwrap().waits = waits.into_iter().collect();
        strategy
    }

    /// It allows no other try once this one has failed.
    pub(crate) fn gives_up_next(&self) {
        self.0.lock().unwrap().waits.push_back(None);
    }

    pub(crate) fn says_no(&self, times: usize) {
        self.0.lock().unwrap().noes = times;
    }

    pub(crate) fn panics_in(&self, call: Call) {
        self.0.lock().unwrap().panics_in = Some(call);
    }

    /// What it has heard since the last time: `?` with the failed tries and the last failure for a question about a wait, and the result of each try.
    pub(crate) fn heard(&self) -> String {
        std::mem::take(&mut self.0.lock().unwrap().heard).join(" ")
    }

    pub(crate) fn last(&self) -> RetryContext {
        self.0.lock().unwrap().last.unwrap()
    }

    fn hears<T>(&self, call: Call, words: &RetryContext, says: impl FnOnce(&mut Notes) -> T) -> T {
        let mut notes = self.0.lock().unwrap_or_else(PoisonError::into_inner);
        assert_eq!(words.kind, RequestKind::OpenReceiver);
        assert_eq!((words.http_status, words.requested_wait), (None, None));
        notes.last = Some(*words);
        let says = says(&mut notes);
        let panics = notes.panics_in == Some(call);
        drop(notes);
        if panics {
            panic::resume_unwind(Box::new("of the strategy"));
        }
        says
    }
}

impl RetryStrategy for Noting {
    fn wait_before(&self, next: &RetryContext) -> Option<Duration> {
        self.hears(Call::Wait, next, |notes| {
            let failure = next
                .last_failure
                .map(|why| format!("{why:?}"))
                .unwrap_or_default();
            notes.heard.push(format!("?{}{failure}", next.failed_tries));
            notes.waits.pop_front().unwrap_or(Some(Duration::ZERO))
        })
    }

    fn may_send(&self, next: &RetryContext) -> bool {
        self.hears(Call::May, next, |notes| {
            let says_no = notes.noes > 0;
            notes.noes = notes.noes.saturating_sub(1);
            !says_no
        })
    }

    fn ended(&self, what: &RetryContext, result: TryResult) {
        self.hears(Call::Ended, what, |notes| {
            notes.heard.push(format!("{result:?}"))
        });
    }
}
