//! The one place that asks the program's credential for a token (decision 0118, point 1).

use std::future::{self, Future};
use std::pin::pin;
use std::sync::Arc;
use std::task::Poll;

use azure_core::credentials::TokenCredential;
use tokio::task::JoinSet;

use super::token::Token;
use crate::retry::RetryFailure;
use crate::retry::clock::TimeLimit;
use crate::retry::run::{NotReady, PanicPayload, Sender, caught};
use crate::retry::silence::Hearing;
use crate::retry::steps::TryFailure;

/// What the token is for: storage, in every account.
const SCOPE: &str = "https://storage.azure.com/.default";

/// Each try is one call of the credential.
pub(super) struct TokenSender {
    pub(super) credential: Arc<dyn TokenCredential>,
}

impl Sender for TokenSender {
    type Answer = Token;

    fn prepare(&mut self, _limit: TimeLimit) -> impl Future<Output = Result<(), NotReady>> + Send {
        future::ready(Ok(()))
    }

    fn renew(&mut self, _limit: TimeLimit) -> impl Future<Output = Result<(), NotReady>> + Send {
        future::ready(Ok(()))
    }

    async fn send(&mut self, _hearing: Hearing) -> Result<Token, TryFailure> {
        let credential = Arc::clone(&self.credential);
        // A task of its own: the credential is the program's code, and it can block its thread. If this try is given up, the set asks the
        // task to stop, and nobody gets what still comes of it.
        let mut asked = JoinSet::new();
        asked.spawn(async move {
            let mut call = pin!(async {
                // Its error ends here. The text can hold a secret (decision 0072, point 11).
                let token = credential.get_token(&[SCOPE], None).await.ok()?;
                Token::of(&token)
            });
            // What it panics with ends here too: to drop that can block or panic again. The program's own panic hook has seen it before.
            let or_none = |panic| {
                drop::<PanicPayload>(panic);
                Poll::Ready(None)
            };
            future::poll_fn(|context| {
                caught(|| call.as_mut().poll(context)).unwrap_or_else(or_none)
            })
            .await
        });
        // There is none if the credential gave none or failed, or if the task is gone because the runtime ends.
        let token = asked.join_next().await.and_then(Result::ok).flatten();
        token.ok_or(TryFailure {
            why: RetryFailure::NoToken,
            http_status: None,
            requested_wait: None,
        })
    }
}
