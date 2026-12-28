//! The real sender, with a view of what its try hears. So a test moves the clock only once the client has got what was sent.

use std::sync::{Arc, OnceLock};

use tokio::task;
use tokio::time::Instant;

use super::asking::{StillClock, Tries, question, request};
use crate::retry::clock::TimeLimit;
use crate::retry::run::{NotReady, RunningRequest, Sender};
use crate::retry::silence::Hearing;
use crate::retry::steps::TryFailure;
use crate::storage::answer_head::AnswerHead;

/// The real sender, which also shows the test what its try has heard.
pub(super) struct Shown<S> {
    pub(super) sender: S,
    pub(super) first: Arc<OnceLock<FirstTry>>,
}

/// The first try, as the test sees it.
#[derive(Debug)]
pub(super) struct FirstTry {
    hearing: Hearing,
    began: Option<Instant>,
}

impl FirstTry {
    /// When the last byte came, or when it began. `None` once all has come.
    pub(super) fn heard_at(&self) -> Option<Instant> {
        self.hearing.heard_at()
    }

    /// A byte has come, at another time than the one at which it began.
    pub(super) fn has_heard(&self) -> bool {
        self.heard_at() != self.began
    }
}

impl<S: Sender> Sender for Shown<S> {
    type Answer = S::Answer;

    async fn prepare(&mut self, limit: TimeLimit) -> Result<(), NotReady> {
        self.sender.prepare(limit).await
    }

    async fn renew(&mut self, limit: TimeLimit) -> Result<(), NotReady> {
        self.sender.renew(limit).await
    }

    async fn send(&mut self, hearing: Hearing) -> Result<S::Answer, TryFailure> {
        self.first.get_or_init(|| FirstTry {
            hearing: hearing.clone(),
            began: hearing.heard_at(),
        });
        self.sender.send(hearing).await
    }

    fn head(&self) -> Option<AnswerHead> {
        self.sender.head()
    }
}

/// Comes back when a byte has come at the time that it is now. The test has to have moved the clock since the try began.
pub(super) async fn hears_now(first: &OnceLock<FirstTry>, still: &StillClock) {
    let hears = |first: &FirstTry| first.has_heard() && first.heard_at() == Some(Instant::now());
    while !first.get().is_some_and(hears) {
        assert!(still.is_still(), "nothing was heard for a real minute");
        task::yield_now().await;
    }
}

/// Starts the request, and shows what the first try hears.
pub(super) fn shown<S: Sender>(
    sender: S,
    strategy: &Arc<Tries>,
) -> (RunningRequest<S::Answer>, Arc<OnceLock<FirstTry>>) {
    let (shown, first) = view(sender);
    (request(shown, strategy), first)
}

/// The same for a question about one entry.
pub(super) fn shown_question<S: Sender>(
    sender: S,
    strategy: &Arc<Tries>,
) -> (RunningRequest<S::Answer>, Arc<OnceLock<FirstTry>>) {
    let (shown, first) = view(sender);
    (question(shown, strategy), first)
}

fn view<S>(sender: S) -> (Shown<S>, Arc<OnceLock<FirstTry>>) {
    let first = Arc::new(OnceLock::new());
    let shown = Shown {
        sender,
        first: Arc::clone(&first),
    };
    (shown, first)
}
