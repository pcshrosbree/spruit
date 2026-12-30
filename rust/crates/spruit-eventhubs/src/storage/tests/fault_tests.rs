//! A layer around the real sender that delays a request, refuses it, cuts its answer off or loses the reply. It needs nothing of the
//! code that it stands around but [`Sender`], so faults can be brought in there later (decision 0118).

use std::collections::VecDeque;
use std::fmt::Debug;
use std::sync::{Arc, Mutex};
use std::time::Duration;

use tokio::task::yield_now;
use tokio::time::{self, Instant};

use super::asking::{
    StillClock, Tries, last_failure, page_with_one_file, question, request, request_with, sender,
};
use super::entry_tests::{asking_for, properties};
use super::server::{Gate, RefusingPort, Server, Step, answer, container_at, one_file, page};
use crate::retry::clock::TimeLimit;
use crate::retry::run::{NotReady, RequestError, Sender};
use crate::retry::silence::Hearing;
use crate::retry::steps::{EndReason, TryFailure};
use crate::retry::{RetryFailure, TryResult};
use crate::storage::Unusable;
use crate::storage::answer_error::AnswerError;
use crate::storage::answer_head::AnswerHead;
use crate::storage::container::PageSender;
use crate::storage::entry_kind::EntryKind;
use crate::storage::list_page::WhichPage;

const DELAY: Duration = Duration::from_secs(10);
/// The least that tokio's clock tells apart.
const A_MOMENT: Duration = Duration::from_millis(1);

/// What happens to one try.
#[derive(Debug, Clone)]
enum Trouble {
    None,
    /// It goes out later. The gate says that it waits.
    Delayed(Arc<Gate>, Duration),
    /// It does not go out.
    Refused,
    /// It ends once a byte of its answer has come.
    CutOff,
    /// It goes out and succeeds, and nobody hears of the answer.
    ReplyLost,
}

/// Decides about each try. It gets no answer to see. What it does not know, it lets through.
#[derive(Debug, Default)]
struct Source {
    /// One for each of the first tries.
    planned: Mutex<VecDeque<Trouble>>,
    /// The accounts that are down.
    down: Mutex<Vec<u16>>,
}

impl Source {
    fn planning(trouble: Trouble) -> Arc<Self> {
        Arc::new(Self {
            planned: Mutex::new(VecDeque::from([trouble])),
            ..Self::default()
        })
    }

    fn decides(&self, account: u16) -> Trouble {
        if self.down.lock().unwrap().contains(&account) {
            return Trouble::Refused;
        }
        let next = self.planned.lock().unwrap().pop_front();
        next.unwrap_or(Trouble::None)
    }
}

/// The layer. A real failure goes before a planned one.
struct Troubled<S> {
    sender: S,
    /// Whoever makes the layer knows which account the request is for.
    account: u16,
    source: Arc<Source>,
    /// When each try has gone on to the real sender.
    went_on: Arc<Mutex<Vec<Instant>>>,
    /// What the real sender has seen belongs to the try under way, and the layer has not thrown it away.
    has_a_head: bool,
}

const fn failed(why: RetryFailure) -> TryFailure {
    TryFailure {
        why,
        http_status: None,
        requested_wait: None,
    }
}

impl<S: Sender> Troubled<S> {
    async fn goes_on(&mut self, hearing: Hearing) -> Result<S::Answer, TryFailure> {
        self.went_on.lock().unwrap().push(Instant::now());
        self.has_a_head = true;
        self.sender.send(hearing).await
    }
}

impl<S, T> Sender for Troubled<S>
where
    S: Sender<Answer = Result<T, AnswerError>>,
    T: Send + 'static,
{
    type Answer = S::Answer;

    async fn prepare(&mut self, limit: TimeLimit) -> Result<(), NotReady> {
        self.sender.prepare(limit).await
    }

    async fn renew(&mut self, limit: TimeLimit) -> Result<(), NotReady> {
        self.sender.renew(limit).await
    }

    async fn send(&mut self, hearing: Hearing) -> Result<S::Answer, TryFailure> {
        self.has_a_head = false;
        match self.source.decides(self.account) {
            Trouble::None => self.goes_on(hearing).await,
            Trouble::Delayed(gate, delay) => {
                let over = time::sleep(delay);
                gate.opens();
                over.await;
                // If the time of the try is over at the same moment, this lets the task see it first. Then nothing goes out.
                yield_now().await;
                self.goes_on(hearing).await
            }
            Trouble::Refused => Err(failed(RetryFailure::NoConnection)),
            Trouble::CutOff => {
                let began = hearing.heard_at();
                let heard = hearing.clone();
                let a_byte_came = async {
                    while heard.heard_at() == began {
                        yield_now().await;
                    }
                };
                tokio::select! {
                    biased;
                    answer = self.goes_on(hearing) => answer,
                    () = a_byte_came => Err(failed(RetryFailure::BrokenOff)),
                }
            }
            Trouble::ReplyLost => match self.goes_on(hearing).await? {
                Ok(_answer) => {
                    self.has_a_head = false;
                    Err(failed(RetryFailure::BrokenOff))
                }
                refused => Ok(refused),
            },
        }
    }

    fn head(&self) -> Option<AnswerHead> {
        self.sender.head().filter(|_| self.has_a_head)
    }
}

fn troubled(server: &Server, source: &Arc<Source>) -> Troubled<PageSender> {
    around(
        sender(server.container(), WhichPage::default()),
        server,
        source,
    )
}

fn around<S>(sender: S, server: &Server, source: &Arc<Source>) -> Troubled<S> {
    Troubled {
        sender,
        account: server.port(),
        source: Arc::clone(source),
        went_on: Arc::default(),
        has_a_head: false,
    }
}

/// Gives another page to each request, with its number as the marker of the next one.
async fn numbering() -> Server {
    Server::with(|number| {
        let page = page("", &number.to_string());
        vec![Step::Send(answer("200 OK", &page))]
    })
    .await
}

/// Asks once with this trouble, and once more after it. Gives why the first try failed, and which of the server's pages came out.
async fn why_and_which(trouble: Trouble, server: &Server) -> (Option<RetryFailure>, String) {
    let strategy = Tries::at_most(2);
    let sender = troubled(server, &Source::planning(trouble));
    let page = request(sender, &strategy).outcome().await.unwrap().unwrap();
    assert_eq!(strategy.heard(), [TryResult::Failed, TryResult::Answered]);
    let which = page.next.unwrap().text().to_owned();
    (strategy.failures_before()[1], which)
}

#[tokio::test(start_paused = true)]
async fn a_request_can_be_delayed() {
    let still = StillClock::new();
    let server = Server::always(answer("200 OK", &one_file())).await;
    let gate = Arc::new(Gate::default());
    let source = Source::planning(Trouble::Delayed(Arc::clone(&gate), DELAY));
    let sender = troubled(&server, &source);
    let went_on = Arc::clone(&sender.went_on);
    let begun = Instant::now();
    let strategy = Tries::at_most(1);
    let mut running = request(sender, &strategy);
    gate.is_open().await;
    time::advance(DELAY.checked_sub(A_MOMENT).unwrap()).await;
    // Whatever could go out by now has the time for it.
    for _ in 0..100 {
        yield_now().await;
    }
    assert_eq!(*went_on.lock().unwrap(), []);
    time::advance(A_MOMENT).await;
    let outcome = running.outcome().await;
    assert_eq!(outcome.unwrap(), Ok(page_with_one_file()));
    assert_eq!(*went_on.lock().unwrap(), [begun + DELAY]);
    assert_eq!(strategy.heard(), [TryResult::Answered]);
    assert!(still.is_still());
}

#[tokio::test]
async fn a_request_can_be_refused() {
    let server = numbering().await;
    let (why, page) = why_and_which(Trouble::Refused, &server).await;
    assert_eq!(why, Some(RetryFailure::NoConnection));
    // The first one that the server got.
    assert_eq!(page, "0");
}

#[tokio::test]
async fn an_answer_can_be_cut_off() {
    let gate = Arc::new(Gate::default());
    let server = Server::with(move |number| {
        let whole = answer("200 OK", &page("", &number.to_string()));
        match number {
            // Nothing opens the gate.
            0 => vec![
                Step::Send(whole[..whole.len() - 9].to_vec()),
                Step::StopAt(Arc::clone(&gate)),
            ],
            _ => vec![Step::Send(whole)],
        }
    })
    .await;
    let (why, page) = why_and_which(Trouble::CutOff, &server).await;
    assert_eq!(why, Some(RetryFailure::BrokenOff));
    assert_eq!(page, "1");
}

#[tokio::test]
async fn a_reply_can_be_lost() {
    let server = numbering().await;
    let (why, page) = why_and_which(Trouble::ReplyLost, &server).await;
    assert_eq!(why, Some(RetryFailure::BrokenOff));
    // The server has answered the first one too.
    assert_eq!(page, "1");

    // Nobody hears of its status either.
    let sender = troubled(&server, &Source::planning(Trouble::ReplyLost));
    let outcome = request(sender, &Tries::at_most(1)).outcome().await;
    assert_eq!(last_failure(&outcome), Some(RetryFailure::BrokenOff));
    assert_eq!(status_of(&outcome), None);
}

#[tokio::test]
async fn a_real_failure_goes_before_a_planned_one() {
    for trouble in [Trouble::CutOff, Trouble::ReplyLost, Trouble::None] {
        // An answer that ends the request.
        let server = Server::always(answer("403 Forbidden", b"")).await;
        let strategy = Tries::at_most(5);
        let sender = troubled(&server, &Source::planning(trouble.clone()));
        let error = request(sender, &strategy).outcome().await.unwrap();
        let error = error.unwrap_err();
        assert_eq!(error.why, Unusable::Refused, "{trouble:?}");
        assert_eq!(error.head.unwrap().status, 403);
        assert_eq!(strategy.heard(), [TryResult::Answered]);

        // One after which there can be another try, with its status.
        let server = Server::always(answer("503 Busy", b"")).await;
        let sender = troubled(&server, &Source::planning(trouble.clone()));
        let outcome = request(sender, &Tries::at_most(1)).outcome().await;
        assert_eq!(last_failure(&outcome), Some(RetryFailure::Busy));
        assert_eq!(status_of(&outcome), Some(503), "{trouble:?}");

        // And no answer at all.
        let refusing = RefusingPort::new().await;
        let mut sender = troubled(&server, &Source::planning(trouble));
        sender.sender = super::asking::sender(container_at(refusing.port), WhichPage::default());
        let outcome = request(sender, &Tries::at_most(1)).outcome().await;
        assert_eq!(last_failure(&outcome), Some(RetryFailure::NoConnection));
    }
}

fn status_of<T: Debug>(outcome: &Result<T, RequestError>) -> Option<u16> {
    let Err(RequestError::Ended { head, .. }) = outcome else {
        panic!("{outcome:?}");
    };
    head.map(|head| head.status)
}

/// The one source decides for all requests of a test, before each of their tries.
#[tokio::test]
async fn one_account_can_be_down_and_another_not() {
    let source = Arc::<Source>::default();
    let servers = [
        Server::always(answer("503 Busy", b"")).await,
        Server::always(answer("200 OK", &one_file())).await,
    ];
    let ask = async |server: &Server| {
        let mut running = request(troubled(server, &source), &Tries::at_most(2));
        running.outcome().await
    };
    let came = || servers.each_ref().map(|server| server.requests().len());
    source.down.lock().unwrap().push(servers[0].port());
    let outcome = ask(&servers[0]).await;
    assert_eq!(last_failure(&outcome), Some(RetryFailure::NoConnection));
    assert_eq!(status_of(&outcome), None);
    let outcome = ask(&servers[1]).await;
    assert_eq!(outcome.unwrap(), Ok(page_with_one_file()));
    assert_eq!(came(), [0, 1]);
    // And up again: its own answers come.
    source.down.lock().unwrap().clear();
    let outcome = ask(&servers[0]).await;
    assert_eq!(last_failure(&outcome), Some(RetryFailure::Busy));
    assert_eq!(status_of(&outcome), Some(503));
    assert_eq!(came(), [2, 1]);
}

/// The first try gets an answer with a status, and the second one is refused by the layer. So the error has none.
#[tokio::test]
async fn a_planned_refusal_has_no_head_of_an_earlier_try() {
    let server = Server::always(answer("503 Busy", b"")).await;
    let source = Arc::new(Source {
        planned: Mutex::new(VecDeque::from([Trouble::None, Trouble::Refused])),
        ..Source::default()
    });
    let outcome = request(troubled(&server, &source), &Tries::at_most(2))
        .outcome()
        .await;
    assert_eq!(last_failure(&outcome), Some(RetryFailure::NoConnection));
    assert_eq!(status_of(&outcome), None);
}

/// No delay stands in the way of a program that gives its request up, also if the time of the delay has passed when the task runs again.
#[tokio::test(start_paused = true)]
async fn a_cancellation_gets_through_a_delay() {
    for passed in [Duration::ZERO, DELAY] {
        let still = StillClock::new();
        let server = Server::always(answer("200 OK", &one_file())).await;
        let gate = Arc::new(Gate::default());
        let strategy = Tries::at_most(2);
        let source = Source::planning(Trouble::Delayed(Arc::clone(&gate), DELAY));
        let sender = troubled(&server, &source);
        let went_on = Arc::clone(&sender.went_on);
        let running = request(sender, &strategy);
        gate.is_open().await;
        let begun = Instant::now();
        drop(running);
        time::advance(passed).await;
        while strategy.heard().is_empty() {
            assert!(still.is_still());
            yield_now().await;
        }
        assert_eq!(strategy.heard(), [TryResult::Abandoned]);
        assert_eq!(begun.elapsed(), passed);
        assert_eq!(*went_on.lock().unwrap(), []);
    }
}

#[tokio::test(start_paused = true)]
async fn a_delay_that_ends_with_a_cancellation_sends_nothing() {
    let server = Server::always(answer("200 OK", &one_file())).await;
    let gate = Arc::new(Gate::default());
    let strategy = Tries::at_most(2);
    let source = Source::planning(Trouble::Delayed(Arc::clone(&gate), DELAY));
    let sender = troubled(&server, &source);
    let went_on = Arc::clone(&sender.went_on);
    let running = request(sender, &strategy);
    gate.is_open().await;
    // Both timers fire in one turn. The runtime then polls the test before any task, so the task sees the end of the delay and the
    // cancellation at once.
    time::sleep(DELAY).await;
    drop(running);
    time::sleep(A_MOMENT).await;
    assert_eq!(strategy.heard(), [TryResult::Abandoned]);
    assert_eq!(*went_on.lock().unwrap(), []);
}

/// A delay that ends together with the 30 silent seconds, or with the limit, lets no request out: nobody would wait for its answer.
#[tokio::test(start_paused = true)]
async fn a_delay_that_ends_with_the_time_of_the_try_sends_nothing() {
    let silence = Duration::from_secs(30);
    for (delay, limit, reason, why) in [
        (
            silence,
            None,
            EndReason::GivenUp,
            Some(RetryFailure::NoAnswer),
        ),
        (DELAY, Some(DELAY), EndReason::TimeIsUp, None),
    ] {
        let still = StillClock::new();
        let server = Server::always(answer("200 OK", &one_file())).await;
        let gate = Arc::new(Gate::default());
        let source = Source::planning(Trouble::Delayed(Arc::clone(&gate), delay));
        let sender = troubled(&server, &source);
        let went_on = Arc::clone(&sender.went_on);
        let mut running = request_with(limit, &Arc::default(), sender, &Tries::at_most(1));
        gate.is_open().await;
        time::advance(delay).await;
        let outcome = running.outcome().await;
        let Err(RequestError::Ended { end, .. }) = outcome else {
            panic!("{outcome:?}");
        };
        assert_eq!((end.reason, end.last_failure), (reason, why));
        assert_eq!(*went_on.lock().unwrap(), []);
        assert!(still.is_still());
    }
}

/// The other kind of request goes through the same layer.
#[tokio::test]
async fn the_question_for_a_kind_meets_the_same_faults() {
    for (trouble, why, came) in [
        (Trouble::Refused, RetryFailure::NoConnection, 1),
        (Trouble::ReplyLost, RetryFailure::BrokenOff, 2),
    ] {
        let folder = properties("200 OK", "x-ms-resource-type: directory\r\n");
        let server = Server::always(folder).await;
        let source = Source::planning(trouble);
        let strategy = Tries::at_most(2);
        let sender = around(asking_for("a/b", &server), &server, &source);
        let outcome = question(sender, &strategy).outcome().await;
        assert_eq!(outcome.unwrap(), Ok(EntryKind::Folder));
        assert_eq!(strategy.failures_before(), [None, Some(why)]);
        assert_eq!(server.requests().len(), came);
    }
}
