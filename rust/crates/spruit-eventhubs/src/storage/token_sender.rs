//! The one place that asks the program's credential for a token (decision 0118, point 1).

use std::future::{self, Future};
use std::pin::Pin;
use std::sync::{Arc, Mutex, PoisonError};
use std::task::{Context, Poll};

use azure_core::credentials::{AccessToken, TokenCredential};
use tokio::runtime::Handle;
use tokio::sync::oneshot;
use tokio::task::JoinHandle;
use tokio::time::Instant;

use super::token::Token;
use super::token_desk::{Came, Outcome};
use crate::retry::outermost::{Promise, Promised, may_block};
use crate::retry::programs_own::{ProgramsOwn, Shared};
use crate::retry::run::{PanicPayload, caught};

/// What the token is for: storage, in every account.
const SCOPE: &str = "https://storage.azure.com/.default";

/// One call of the credential, in a task of its own: it is the program's code, and it can block its thread. To drop this asks the task to stop,
/// and nobody gets what still comes of it.
#[derive(Debug)]
pub(super) struct AskedCredential {
    /// What comes of the call, with the time. It comes in any case, unless this is dropped.
    pub(super) came: oneshot::Receiver<Came>,
    task: JoinHandle<()>,
}

impl AskedCredential {
    /// Asks in this runtime. `is_received` hears of the credential's answer at once, before anybody can take it.
    pub(super) fn asking(
        runtime: &Handle,
        credential: Shared<dyn TokenCredential>,
        is_received: impl FnMut(&Came) + Send + Unpin + 'static,
    ) -> Self {
        let (tell, came) = oneshot::channel();
        let tell = Teller(Arc::new(Mutex::new(Some(tell))));
        let said = Said::default();
        let call = CredentialCall {
            asked: ProgramsOwn::new(Box::pin(asks(credential, Arc::clone(&said)))),
            said,
            teller: tell.clone(),
            is_received,
        };
        let task = runtime.spawn(Promised::new(tell).around(call));
        Self { came, task }
    }
}

impl Drop for AskedCredential {
    fn drop(&mut self) {
        self.task.abort();
    }
}

/// What the credential has said, until Spruit has looked at it: a token, or that there is none.
type Said = Arc<Mutex<Option<Option<AccessToken>>>>;

/// Calls the program's credential and puts its answer down. After that, this waits: whoever holds this whole future lets go of it elsewhere, with the
/// credential's own in it.
///
/// A panic of the credential ends right where it comes up. If it went through here, it would drop the credential's future on its way, in this task.
async fn asks(credential: Shared<dyn TokenCredential>, said: Said) {
    let puts_down = |answer: Result<azure_core::Result<AccessToken>, PanicPayload>| {
        let token = match answer {
            Ok(Ok(token)) => Some(token),
            // Its text can hold a secret, so nothing reads it (decision 0072, point 11). The program can have put something of its own into it.
            Ok(Err(error)) => {
                drop(ProgramsOwn::new(error));
                None
            }
            // The program's own panic hook has seen it before.
            Err(_) => None,
        };
        *said.lock().unwrap_or_else(PoisonError::into_inner) = Some(token);
    };
    let scopes = [SCOPE];
    match caught(|| may_block(|| credential.get_token(&scopes, None))) {
        Ok(mut asked) => {
            let answer = future::poll_fn(|context| {
                match caught(|| may_block(|| asked.as_mut().poll(context))) {
                    Ok(polled) => polled.map(Ok),
                    Err(panic) => Poll::Ready(Err(panic)),
                }
            });
            puts_down(answer.await);
            future::pending::<()>().await;
        }
        Err(panic) => {
            puts_down(Err(panic));
            future::pending::<()>().await;
        }
    }
}

/// The work of the credential's task.
struct CredentialCall<F> {
    asked: ProgramsOwn<Pin<Box<dyn Future<Output = ()> + Send>>>,
    said: Said,
    teller: Teller,
    is_received: F,
}

impl<F: FnMut(&Came) + Unpin> Future for CredentialCall<F> {
    type Output = ();

    fn poll(mut self: Pin<&mut Self>, context: &mut Context<'_>) -> Poll<()> {
        // It never ends by itself, and a panic of the credential doesn't come out of it. So any panic here is one of Spruit's own.
        let polled = self.asked.as_mut().poll(context);
        let said = self
            .said
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .take();
        let (Some(said), Poll::Pending) = (said, polled) else {
            return Poll::Pending;
        };
        // This is when the answer came.
        let at = Instant::now();
        let token = said.as_ref().and_then(Token::of);
        let what = token.map_or(Outcome::None, Outcome::Token);
        let came = Came { at, what };
        (self.is_received)(&came);
        self.teller.tells(came);
        Poll::Ready(())
    }
}

/// Hands over what comes of the call. The first word counts.
#[derive(Clone)]
struct Teller(Arc<Mutex<Option<oneshot::Sender<Came>>>>);

impl Teller {
    fn tells(&self, came: Came) {
        let tell = self.0.lock().unwrap_or_else(PoisonError::into_inner).take();
        if let Some(tell) = tell {
            // If nobody waits for it any more, it goes here.
            drop(tell.send(came));
        }
    }

    fn ends_as(&self, what: Outcome) {
        let at = Instant::now();
        self.tells(Came { at, what });
    }
}

impl Promise for Teller {
    /// The runtime ends, although the fetch may still go on in another thread. The credential has not failed.
    fn was_lost(&mut self) {
        self.ends_as(Outcome::Lost);
    }

    fn was_at_fault(&mut self) {
        self.ends_as(Outcome::SpruitIsAtFault);
    }
}
