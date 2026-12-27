//! A layer around the real sender that delays a request, refuses it, cuts its answer off or loses the reply. It needs nothing of the
//! code that it stands around but [`Sender`], so faults can be brought in there later.

use std::collections::VecDeque;
use std::sync::{Arc, Mutex};
use std::time::Duration;

use tokio::time;

use super::asking::{StillClock, Tries, page_with_one_file, request, sender};
use super::server::{Gate, Server, Step, answer, one_file};
use crate::retry::run::{NoToken, Sender};
use crate::retry::silence::Hearing;
use crate::retry::steps::TryFailure;
use crate::retry::{RetryFailure, TryResult};
use crate::storage::list_page::WhichPage;

const DELAY: Duration = Duration::from_secs(10);

/// What happens to one try.
#[derive(Debug, Clone)]
enum Trouble {
    /// It goes out later. The gate says that it waits.
    Delayed(Arc<Gate>),
    /// It does not go out.
    Refused,
    /// It ends in the middle of its answer, at the gate.
    CutOff(Arc<Gate>),
    /// It goes out and is answered, and nobody hears of the answer.
    ReplyLost,
}

/// Brings one trouble after the other over the first tries. All others go through.
struct Troubled<S> {
    sender: S,
    troubles: VecDeque<Trouble>,
    /// When each try went on to the real sender.
    went_on: Arc<Mutex<Vec<time::Instant>>>,
}

const fn failed(why: RetryFailure) -> TryFailure {
    TryFailure {
        why,
        http_status: None,
        requested_wait: None,
    }
}

impl<S: Sender> Sender for Troubled<S> {
    type Answer = S::Answer;

    async fn prepare(&mut self) -> Result<(), NoToken> {
        self.sender.prepare().await
    }

    async fn renew(&mut self) -> Result<(), NoToken> {
        self.sender.renew().await
    }

    async fn send(&mut self, hearing: Hearing) -> Result<S::Answer, TryFailure> {
        match self.troubles.pop_front() {
            None => self.sender.send(hearing).await,
            Some(Trouble::Delayed(gate)) => {
                let over = time::sleep(DELAY);
                gate.opens();
                over.await;
                self.went_on.lock().unwrap().push(time::Instant::now());
                self.sender.send(hearing).await
            }
            Some(Trouble::Refused) => Err(failed(RetryFailure::NoConnection)),
            Some(Trouble::CutOff(gate)) => tokio::select! {
                answer = self.sender.send(hearing) => answer,
                () = gate.is_reached() => Err(failed(RetryFailure::BrokenOff)),
            },
            Some(Trouble::ReplyLost) => {
                self.sender.send(hearing).await?;
                Err(failed(RetryFailure::BrokenOff))
            }
        }
    }
}

/// Asks once with this trouble, and once more if it lets the try fail. Gives what the strategy heard, and how many requests came.
async fn with(trouble: Trouble, server: &Server) -> (Vec<TryResult>, usize) {
    noting(&Arc::default(), trouble, server).await
}

/// The same, and notes when a delayed try goes on.
async fn noting(
    went_on: &Arc<Mutex<Vec<time::Instant>>>,
    trouble: Trouble,
    server: &Server,
) -> (Vec<TryResult>, usize) {
    let strategy = Tries::at_most(2);
    let troubled = Troubled {
        sender: sender(server.container(), WhichPage::default()),
        troubles: VecDeque::from([trouble]),
        went_on: Arc::clone(went_on),
    };
    let outcome = request(troubled, &strategy).outcome().await;
    assert_eq!(outcome.unwrap(), Ok(page_with_one_file()));
    (strategy.heard(), server.requests().len())
}

#[tokio::test(start_paused = true)]
async fn a_request_can_be_delayed() {
    let _still = StillClock::new();
    let server = Server::always(answer("200 OK", &one_file())).await;
    let gate = Arc::new(Gate::default());
    let begun = time::Instant::now();
    let moved = async {
        gate.is_open().await;
        assert_eq!(server.requests().len(), 0);
        time::advance(DELAY).await;
    };
    let went_on = Arc::default();
    let delayed = noting(&went_on, Trouble::Delayed(Arc::clone(&gate)), &server);
    let (seen, ()) = tokio::join!(delayed, moved);
    assert_eq!(seen, (vec![TryResult::Answered], 1));
    assert_eq!(*went_on.lock().unwrap(), [begun + DELAY]);
}

#[tokio::test]
async fn a_request_can_be_refused() {
    let server = Server::always(answer("200 OK", &one_file())).await;
    let seen = with(Trouble::Refused, &server).await;
    assert_eq!(seen, (vec![TryResult::Failed, TryResult::Answered], 1));
}

#[tokio::test]
async fn an_answer_can_be_cut_off() {
    let gate = Arc::new(Gate::default());
    let at = Arc::clone(&gate);
    let server = Server::with(move |number| {
        let whole = answer("200 OK", &one_file());
        match number {
            0 => vec![
                Step::Send(whole[..whole.len() - 9].to_vec()),
                Step::StopAt(Arc::clone(&at)),
            ],
            _ => vec![Step::Send(whole)],
        }
    })
    .await;
    let seen = with(Trouble::CutOff(gate), &server).await;
    assert_eq!(seen, (vec![TryResult::Failed, TryResult::Answered], 2));
}

#[tokio::test]
async fn a_reply_can_be_lost() {
    let server = Server::always(answer("200 OK", &one_file())).await;
    let seen = with(Trouble::ReplyLost, &server).await;
    assert_eq!(seen, (vec![TryResult::Failed, TryResult::Answered], 2));
}
