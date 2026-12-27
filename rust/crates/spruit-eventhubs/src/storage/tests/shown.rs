//! The real sender, with a view of what its try hears. So a test moves the clock only once the client has got what was sent.

use std::sync::{Arc, OnceLock};

use tokio::task;
use tokio::time::Instant;

use super::asking::{Answer, StillClock, Tries, request};
use crate::retry::run::{NoToken, RunningRequest, Sender};
use crate::retry::silence::Hearing;
use crate::retry::steps::TryFailure;
use crate::storage::list_page::PageSender;

/// The real sender, which also shows the test what its try has heard.
struct Shown {
    sender: PageSender,
    hearing: Arc<OnceLock<Hearing>>,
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
        self.hearing.get_or_init(|| hearing.clone());
        self.sender.send(hearing).await
    }
}

/// Comes back when a byte has come at the time that it is now.
pub(super) async fn hears_now(hearing: &OnceLock<Hearing>, still: &StillClock) {
    while hearing.get().and_then(Hearing::heard_at) != Some(Instant::now()) {
        assert!(still.is_still(), "nothing was heard for a real minute");
        task::yield_now().await;
    }
}

/// Asks for a page, and shows what the first try hears.
pub(super) fn shown(
    sender: PageSender,
    strategy: &Arc<Tries>,
) -> (RunningRequest<Answer>, Arc<OnceLock<Hearing>>) {
    let hearing = Arc::new(OnceLock::new());
    let shown = Shown {
        sender,
        hearing: Arc::clone(&hearing),
    };
    (request(shown, strategy), hearing)
}
