//! Many requests at once, on several threads and with the real clock. How they interleave differs from run to run. What is checked holds
//! for every order.

use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, OnceLock};
use std::time::Duration;

use tokio::task::{JoinSet, yield_now};
use tokio::time::timeout;

use super::asking::{Answer, REAL_MINUTE, container_of, page_with_one_file};
use super::server::{Gate, Server, Step, answer, one_file};
use super::shown::{FirstTry, Shown};
use crate::retry::programs_own::Shared;
use crate::retry::run::{Request, RunningRequest, start};
use crate::retry::strategy::RetryStrategy;
use crate::retry::{RequestKind, RetryContext, TryResult};
use crate::storage::container::{Container, PageSender};
use crate::storage::list_page::WhichPage;

/// So many at once. Each can need two sockets here, and some systems allow only 256.
const AT_ONCE: u64 = 50;
const ROUNDS: u64 = 4;

/// Allows every try at once, and counts. Each request has its own.
#[derive(Debug, Default)]
struct Counting {
    granted: AtomicU64,
    answered: AtomicU64,
    failed: AtomicU64,
    abandoned: AtomicU64,
}

impl Counting {
    /// How many waits were granted, and how many ended as answered, failed and abandoned.
    fn counts(&self) -> [u64; 4] {
        [&self.granted, &self.answered, &self.failed, &self.abandoned]
            .map(|count| count.load(Ordering::SeqCst))
    }
}

impl RetryStrategy for Counting {
    fn wait_before(&self, _next: &RetryContext) -> Option<Duration> {
        self.granted.fetch_add(1, Ordering::SeqCst);
        Some(Duration::ZERO)
    }

    fn ended(&self, _what: &RetryContext, result: TryResult) {
        let count = match result {
            TryResult::Answered => &self.answered,
            TryResult::Failed => &self.failed,
            TryResult::Abandoned => &self.abandoned,
        };
        count.fetch_add(1, Ordering::SeqCst);
    }
}

type Heard = Arc<OnceLock<FirstTry>>;

fn ask(number: u64, container: &Container) -> (RunningRequest<Answer>, Arc<Counting>, Heard) {
    let counting = Arc::new(Counting::default());
    let request = Request {
        number,
        kind: RequestKind::ListFiles,
        limit: None,
    };
    let hearing = Heard::default();
    let sender = Shown {
        sender: PageSender::asking(container.clone(), WhichPage::default()),
        first: Arc::clone(&hearing),
    };
    let strategy: Arc<dyn RetryStrategy> = Arc::<Counting>::clone(&counting);
    let running = start(request, Shared::of(strategy), Arc::default(), sender).unwrap();
    (running, counting, hearing)
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn each_try_of_many_requests_ends_once() {
    // Of four requests that come, one gets no answer and one gets half of it.
    let server = Server::with(|number| {
        let whole = answer("200 OK", &one_file());
        match number % 4 {
            0 => vec![Step::Close],
            1 => vec![Step::Send(whole[..whole.len() / 2].to_vec()), Step::Close],
            _ => vec![Step::Send(whole)],
        }
    })
    .await;
    let container = container_of(server.container(), Arc::default());
    let mut failed_in_all = 0;
    for round in 0..ROUNDS {
        let mut waiting = JoinSet::new();
        for number in 0..AT_ONCE {
            let (mut running, counting, _) = ask(round * AT_ONCE + number, &container);
            waiting.spawn(async move { (running.outcome().await.unwrap(), counting) });
        }
        let ended = timeout(REAL_MINUTE, waiting.join_all()).await.unwrap();
        for (answer, counting) in ended {
            assert_eq!(answer, Ok(page_with_one_file()));
            let [granted, answered, failed, abandoned] = counting.counts();
            assert_eq!([answered, abandoned], [1, 0]);
            assert_eq!(granted, answered + failed);
            failed_in_all += failed;
        }
    }
    // The server saw each try once, and each one that it let fail was told as failed.
    let came = server.requests().len();
    let let_fail = (0..came).filter(|number| number % 4 < 2).count();
    assert_eq!(failed_in_all, let_fail as u64);
    assert_eq!(came as u64, ROUNDS * AT_ONCE + failed_in_all);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn each_of_many_requests_that_are_dropped_in_the_middle_is_abandoned_once() {
    // Each one gets half of its answer, and waits for the rest.
    let server = Server::with(|_| {
        let whole = answer("200 OK", &one_file());
        vec![
            Step::Send(whole[..whole.len() / 2].to_vec()),
            Step::UntilClosed(Arc::new(Gate::default())),
        ]
    })
    .await;
    let container = container_of(server.container(), Arc::default());
    let mut running = Vec::new();
    let mut counting = Vec::new();
    let mut heard = Vec::new();
    for number in 0..AT_ONCE {
        let (request, counts, hearing) = ask(number, &container);
        running.push(request);
        counting.push(counts);
        heard.push(hearing);
    }
    // The first bytes of each answer have come.
    let has_heard = |first: &Heard| first.get().is_some_and(FirstTry::has_heard);
    let all_come = async {
        while !heard.iter().all(has_heard) {
            yield_now().await;
        }
    };
    timeout(REAL_MINUTE, all_come).await.unwrap();
    drop(running);
    let all_gone = async {
        while counting.iter().any(|one| Arc::strong_count(one) > 1) {
            yield_now().await;
        }
    };
    timeout(REAL_MINUTE, all_gone).await.unwrap();
    for one in counting {
        assert_eq!(one.counts(), [1, 0, 0, 1]);
    }
}
