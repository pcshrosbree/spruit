//! Sends a request through the task that runs each of them, as the reader will.

use std::fmt::Debug;
use std::sync::{Arc, Mutex, mpsc};
use std::time::Duration;

use azure_core::credentials::TokenCredential;
use azure_core::http::Url;
use tokio::runtime::Handle;
use tokio::task::{self, JoinHandle};

use super::token_keeper_tests::keeper_with_the_secret;
use crate::date_clock::since_1970;
use crate::retry::programs_own::Shared;
use crate::retry::run::{Request, RequestError, RunningRequest, Sender, start};
use crate::retry::steps::EndReason;
use crate::retry::strategy::RetryStrategy;
use crate::retry::{RequestKind, RetryContext, RetryFailure, StorageMemory, TryResult};
use crate::storage::Unusable;
use crate::storage::answer_error::AnswerError;
use crate::storage::container::{Container, PageSender};
use crate::storage::list_page::{Entry, ListPage, WhichPage};
use crate::storage::lookup::Lookup;
use crate::storage::token_desk::Came;
use crate::storage::token_sender::{AskedCredential, FOR_STORAGE};

/// No test needs that long.
pub(super) const REAL_MINUTE: Duration = Duration::from_secs(60);

pub(super) type Answer = Result<ListPage, AnswerError>;

/// Allows so many tries, without a wait, and writes down what it hears.
#[derive(Debug)]
pub(super) struct Tries {
    most: u64,
    heard: Mutex<Vec<(TryResult, Option<RetryFailure>)>>,
    holds_the_clock: bool,
    still: Mutex<Option<StillClock>>,
}

impl Tries {
    pub(super) fn at_most(most: u64) -> Arc<Self> {
        Self::with(most, false)
    }

    /// The same, and a paused clock stands still from the moment when the first request goes out. Until then it goes on by itself, for example
    /// to the end of a credential's wait. Without this, it can reach the limit of a try while the answer is on its way.
    pub(super) fn at_most_on_a_still_clock(most: u64) -> Arc<Self> {
        Self::with(most, true)
    }

    fn with(most: u64, holds_the_clock: bool) -> Arc<Self> {
        Arc::new(Self {
            most,
            heard: Mutex::default(),
            holds_the_clock,
            still: Mutex::default(),
        })
    }

    /// The failure before each try. `None` for the first one.
    pub(super) fn failures_before(&self) -> Vec<Option<RetryFailure>> {
        self.heard
            .lock()
            .unwrap()
            .iter()
            .map(|heard| heard.1)
            .collect()
    }

    /// The outcome of each try.
    pub(super) fn heard(&self) -> Vec<TryResult> {
        self.heard
            .lock()
            .unwrap()
            .iter()
            .map(|heard| heard.0)
            .collect()
    }
}

impl RetryStrategy for Tries {
    fn wait_before(&self, next: &RetryContext) -> Option<Duration> {
        (next.failed_tries < self.most).then_some(Duration::ZERO)
    }

    fn may_send(&self, _next: &RetryContext) -> bool {
        if self.holds_the_clock {
            let mut still = self.still.lock().unwrap();
            still.get_or_insert_with(StillClock::new);
        }
        true
    }

    fn ended(&self, what: &RetryContext, result: TryResult) {
        self.heard.lock().unwrap().push((result, what.last_failure));
    }
}

pub(super) fn sender(address: Url, which: WhichPage) -> PageSender {
    PageSender::asking(container_of(address, Arc::default()), which)
}

/// A container at a server of the test, without encryption. Its requests carry the secret as their token.
pub(super) fn container_of(address: Url, hub: Arc<StorageMemory>) -> Container {
    let keeper = keeper_with_the_secret(Arc::clone(&hub));
    let lookup = Lookup::of_the_system(hub);
    Container::with(address, keeper, lookup, since_1970).unwrap()
}

/// Starts a request that goes on until the strategy gives up.
pub(super) fn request<S: Sender>(sender: S, strategy: &Arc<Tries>) -> RunningRequest<S::Answer> {
    request_of(&Arc::default(), sender, strategy)
}

/// The same for a hub that remembers.
pub(super) fn request_of<S: Sender>(
    hub: &Arc<StorageMemory>,
    sender: S,
    strategy: &Arc<Tries>,
) -> RunningRequest<S::Answer> {
    request_with(None, hub, sender, strategy)
}

pub(super) fn request_with<S: Sender>(
    limit: Option<Duration>,
    hub: &Arc<StorageMemory>,
    sender: S,
    strategy: &Arc<Tries>,
) -> RunningRequest<S::Answer> {
    started(RequestKind::ListFiles, limit, hub, sender, strategy)
}

/// The same for a question about one entry, which counts as one for a part of the file (decision 0122, point 2).
pub(super) fn question<S: Sender>(sender: S, strategy: &Arc<Tries>) -> RunningRequest<S::Answer> {
    started(
        RequestKind::ReadFile,
        None,
        &Arc::default(),
        sender,
        strategy,
    )
}

pub(super) fn started<S: Sender>(
    kind: RequestKind,
    limit: Option<Duration>,
    hub: &Arc<StorageMemory>,
    sender: S,
    strategy: &Arc<Tries>,
) -> RunningRequest<S::Answer> {
    let request = Request {
        number: 1,
        kind,
        limit,
    };
    let strategy: Arc<dyn RetryStrategy> = Arc::<Tries>::clone(strategy);
    start(request, Shared::of(strategy), Arc::clone(hub), sender).unwrap()
}

/// Asks for the first page with one try.
pub(super) async fn ask(address: Url) -> Result<Answer, RequestError> {
    let sender = sender(address, WhichPage::default());
    request(sender, &Tries::at_most(1)).outcome().await
}

/// Why storage's answer gave no page.
pub(super) fn why_not(outcome: Result<Answer, RequestError>) -> Unusable {
    outcome.unwrap().unwrap_err().why
}

/// The failure of the last try. The request must have ended because the strategy gave up.
pub(super) fn last_failure<T: Debug>(outcome: &Result<T, RequestError>) -> Option<RetryFailure> {
    let Err(RequestError::Ended { end, .. }) = outcome else {
        panic!("{outcome:?}");
    };
    assert_eq!(end.reason, EndReason::GivenUp);
    end.last_failure
}

/// The page that a server gives with `one_file`.
pub(super) fn page_with_one_file() -> ListPage {
    ListPage {
        entries: vec![Entry {
            name: "a/0.avro".to_owned(),
            length: Some(7),
            etag: Some("0x8D".to_owned()),
            is_archived: false,
        }],
        next: None,
    }
}

/// Keeps tokio's paused clock still while the test waits for the network. Without it, the clock jumps to the next timer as soon as
/// nothing runs.
///
/// After a real minute it goes by itself again. So a test in which something is missing fails and does not hang.
#[derive(Debug)]
pub(super) struct StillClock {
    _until_dropped: mpsc::SyncSender<()>,
    holds: JoinHandle<bool>,
}

impl StillClock {
    pub(super) fn new() -> Self {
        let (until_dropped, dropped) = mpsc::sync_channel::<()>(1);
        // Tokio does not move its clock while such a task runs.
        let holds = task::spawn_blocking(move || dropped.recv_timeout(REAL_MINUTE).is_err());
        Self {
            _until_dropped: until_dropped,
            holds,
        }
    }

    pub(super) fn is_still(&self) -> bool {
        !self.holds.is_finished()
    }
}

impl AskedCredential {
    /// Asks for a token for storage, in this runtime. `is_received` hears of the credential's answer at once, before anybody can take it.
    pub(super) fn asking(
        runtime: &Handle,
        credential: Shared<dyn TokenCredential>,
        is_received: impl FnMut(&Came) + Send + Unpin + 'static,
    ) -> Self {
        Self::asking_for(FOR_STORAGE, runtime, credential, is_received)
    }
}
