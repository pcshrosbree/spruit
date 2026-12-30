//! Which token the receivers of a hub share. The real receiver's tests show the rest.

use std::pin::{Pin, pin};
use std::sync::mpsc::{Receiver, sync_channel};
use std::sync::{Arc, Mutex};
use std::task::{Context, Poll, Waker};
use std::time::Duration;

use azure_core::credentials::{AccessToken, Secret, TokenCredential, TokenRequestOptions};
use tokio::sync::Notify;

use super::speaking_hub::{Credential, START, Way, date};
use crate::live::hub_tokens::HubTokens;
use crate::live::talk::token_exchange::HubToken;

fn token(text: &'static str, good_for: u64) -> HubToken {
    HubToken {
        token: Secret::new(text),
        runs_out: date() + Duration::from_secs(good_for),
    }
}

/// None of these tests gets as far as a call.
fn nobody_is_asked() -> (Arc<Credential>, HubTokens) {
    let credential = Credential::doing(&[Way::Fails]);
    let tokens = HubTokens::new(Arc::<Credential>::clone(&credential), date);
    (credential, tokens)
}

#[tokio::test(start_paused = true)]
async fn the_token_that_runs_out_last_is_held() {
    let (credential, tokens) = nobody_is_asked();
    let (long, short) = (token("long", 3_600), token("short", 1_800));
    tokens.was_taken(&long);
    tokens.was_taken(&short);
    assert!(tokens.for_an_opening().await.unwrap().is(&long));
    // The hub has refused another one.
    tokens.was_refused(&short);
    assert!(tokens.for_an_opening().await.unwrap().is(&long));
    assert_eq!(credential.calls(), []);
}

#[tokio::test(start_paused = true)]
async fn a_token_is_good_until_the_moment_that_it_names() {
    let (credential, tokens) = nobody_is_asked();
    let one = token("one", 1);
    tokens.was_taken(&one);
    assert!(tokens.for_an_opening().await.unwrap().is(&one));
    tokio::time::advance(Duration::from_secs(1)).await;
    assert!(tokens.for_an_opening().await.is_err());
    assert_eq!(credential.calls().len(), 1);
}

#[tokio::test(start_paused = true)]
async fn a_time_before_1970_has_passed() {
    let long_ago = -i64::try_from(START).unwrap() - 1;
    let credential = Credential::doing(&[Way::GivesFor(long_ago), Way::GivesFor(1)]);
    let tokens = HubTokens::new(Arc::<Credential>::clone(&credential), date);
    assert!(tokens.for_an_opening().await.is_ok());
    assert_eq!(credential.calls().len(), 2);
}

/// Another receiver has renewed it already.
#[tokio::test(start_paused = true)]
async fn a_renewal_takes_the_token_that_is_held() {
    let (credential, tokens) = nobody_is_asked();
    let (old, new) = (token("old", 300), token("new", 3_600));
    tokens.was_taken(&new);
    assert!(tokens.later_than(old.runs_out).await.unwrap().is(&new));
    assert_eq!(credential.calls(), []);
    assert!(tokens.later_than(new.runs_out).await.is_none());
    assert_eq!(credential.calls().len(), 1);
}

/// Another receiver's token, which this one's hub never took, runs out later than its own. Then a new one is wanted all the same.
#[tokio::test(start_paused = true)]
async fn a_renewal_takes_no_held_token_that_has_run_out() {
    let (credential, tokens) = nobody_is_asked();
    let (old, new) = (token("old", 300), token("new", 600));
    tokens.was_taken(&new);
    tokio::time::advance(Duration::from_secs(600)).await;
    assert!(tokens.later_than(old.runs_out).await.is_none());
    assert_eq!(credential.calls().len(), 1);
}

/// It blocks its thread until it is let go.
#[derive(Debug)]
struct Blocks {
    is_asked: Arc<Notify>,
    may_go: Mutex<Receiver<()>>,
}

impl TokenCredential for Blocks {
    fn get_token<'this, 'scopes, 'scope, 'options, 'answer>(
        &'this self,
        _: &'scopes [&'scope str],
        _: Option<TokenRequestOptions<'options>>,
    ) -> Pin<Box<dyn Future<Output = azure_core::Result<AccessToken>> + Send + 'answer>>
    where
        Self: 'answer,
        'this: 'answer,
        'scopes: 'answer,
        'scope: 'answer,
        'options: 'answer,
    {
        self.is_asked.notify_one();
        self.may_go.lock().unwrap().recv().unwrap();
        Box::pin(async {
            let kind = azure_core::error::ErrorKind::Credential;
            Err(azure_core::Error::with_message(kind, "none"))
        })
    }
}

/// Otherwise each opening that is given up would leave one more thread behind.
#[tokio::test(flavor = "multi_thread")]
async fn a_call_that_blocks_is_under_way_until_it_lets_go() {
    let is_asked = Arc::new(Notify::new());
    let (goes, may_go) = sync_channel(2);
    let credential = Blocks {
        is_asked: Arc::clone(&is_asked),
        may_go: Mutex::new(may_go),
    };
    let tokens = HubTokens::new(Arc::new(credential), date);
    let of_the_opening = tokens.clone();
    let opening = tokio::spawn(async move { of_the_opening.for_an_opening().await.is_ok() });
    is_asked.notified().await;
    opening.abort();
    assert!(opening.await.unwrap_err().is_cancelled());
    assert!(tokens.is_fetching());
    // A good token that is held waits for nobody.
    let good = token("good", 3_600);
    tokens.was_taken(&good);
    let polled = pin!(tokens.for_an_opening()).poll(&mut Context::from_waker(Waker::noop()));
    assert!(matches!(polled, Poll::Ready(Ok(found)) if found.is(&good)));
    tokens.was_refused(&good);
    // Both for this call and for the next one, which gets its turn now.
    goes.send(()).unwrap();
    goes.send(()).unwrap();
    assert!(tokens.for_an_opening().await.is_err());
}
