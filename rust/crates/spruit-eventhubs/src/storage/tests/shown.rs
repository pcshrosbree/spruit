//! The real sender, with a view of what its try hears. So a test moves the clock only once the client has got what was sent.

use std::sync::{Arc, OnceLock};

use tokio::task;
use tokio::time::Instant;

use super::asking::{Answer, StillClock, Tries, request};
use crate::retry::run::{NoToken, RunningRequest, Sender};
use crate::retry::silence::Hearing;
use crate::retry::steps::TryFailure;
use crate::storage::answer_head::AnswerHead;
use crate::storage::list_page::PageSender;

/// The real sender, which also shows the test what its try has heard.
pub(super) struct Shown {
    pub(super) sender: PageSender,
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

impl Sender for Shown {
    type Answer = Answer;

    async fn prepare(&mut self) -> Result<(), NoToken> {
        self.sender.prepare().await
    }

    async fn renew(&mut self) -> Result<(), NoToken> {
        self.sender.renew().await
    }

    async fn send(&mut self, hearing: Hearing) -> Result<Answer, TryFailure> {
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

/// Asks for a page, and shows what the first try hears.
pub(super) fn shown(
    sender: PageSender,
    strategy: &Arc<Tries>,
) -> (RunningRequest<Answer>, Arc<OnceLock<FirstTry>>) {
    let first = Arc::new(OnceLock::new());
    let shown = Shown {
        sender,
        first: Arc::clone(&first),
    };
    (request(shown, strategy), first)
}
