//! Which token the receivers of a hub share. The real receiver's tests show the rest.

use std::pin::{Pin, pin};
use std::sync::mpsc::{Receiver, sync_channel};
use std::sync::{Arc, Mutex};
use std::task::{Context, Poll, Waker};
use std::time::Duration;

use azure_core::credentials::{AccessToken, Secret, TokenCredential, TokenRequestOptions};
use tokio::sync::Notify;

use super::speaking_hub::{Credential, START, Way, date};
use crate::live::hub::EndingKind;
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
    assert!(tokens.for_an_opening(&[]).await.unwrap().token.is(&long));
    // The hub has refused another one.
    tokens.was_refused(&short);
    assert!(tokens.for_an_opening(&[]).await.unwrap().token.is(&long));
    assert_eq!(credential.calls(), []);
}

#[tokio::test(start_paused = true)]
async fn a_token_is_good_until_the_moment_that_it_names() {
    let (credential, tokens) = nobody_is_asked();
    let one = token("one", 1);
    tokens.was_taken(&one);
    assert!(tokens.for_an_opening(&[]).await.unwrap().token.is(&one));
    tokio::time::advance(Duration::from_secs(1)).await;
    assert!(tokens.for_an_opening(&[]).await.is_err());
    assert_eq!(credential.calls().len(), 1);
}

#[tokio::test(start_paused = true)]
async fn a_time_before_1970_has_passed() {
    let long_ago = -i64::try_from(START).unwrap() - 1;
    let credential = Credential::doing(&[Way::GivesFor(long_ago), Way::GivesFor(1)]);
    let tokens = HubTokens::new(Arc::<Credential>::clone(&credential), date);
    assert!(tokens.for_an_opening(&[]).await.is_ok());
    assert_eq!(credential.calls().len(), 2);
}

/// The first token that the credential of these tests gives, if it is good for an hour.
fn first_of_the_credential() -> HubToken {
    token("made-up-token-1", 3_600)
}

/// Another receiver's hub has refused it. Its own can have taken it all the same.
#[tokio::test(start_paused = true)]
async fn a_refused_token_is_not_held_again() {
    let (credential, tokens) = nobody_is_asked();
    let refused = token("refused", 3_600);
    tokens.was_refused(&refused);
    tokens.was_taken(&refused);
    assert!(tokens.is_refused(&refused));
    assert!(tokens.for_an_opening(&[]).await.is_err());
    assert_eq!(credential.calls().len(), 1);
}

/// The hub can have refused it for a while alone. Otherwise nobody would get in until the credential has another one.
#[tokio::test(start_paused = true)]
async fn another_try_may_go_out_with_what_the_credential_gives_again() {
    let credential = Credential::doing(&[Way::GivesFor(3_600)]);
    let tokens = HubTokens::new(Arc::<Credential>::clone(&credential), date);
    let same = first_of_the_credential();
    tokens.was_refused(&same);
    let given = tokens.for_an_opening(&[]).await.unwrap();
    assert!(given.is_fresh && given.token.is(&same));
    assert!(!tokens.is_refused(&same));
    let given = tokens.for_an_opening(&[]).await.unwrap();
    assert!(!given.is_fresh && given.token.is(&same));
    assert_eq!(credential.calls().len(), 1);
}

#[tokio::test(start_paused = true)]
async fn the_same_try_and_a_renewal_want_another_one() {
    let new = || HubTokens::new(Credential::doing(&[Way::GivesFor(3_600)]), date);
    let same = first_of_the_credential();
    let tokens = new();
    tokens.was_refused(&same);
    let given = tokens.for_an_opening(std::slice::from_ref(&same)).await;
    assert_eq!(given.err(), Some(EndingKind::TokenRefused));
    assert!(tokens.is_refused(&same));
    let tokens = new();
    tokens.was_refused(&same);
    assert!(tokens.later_than(Duration::ZERO).await.is_err());
    assert!(tokens.is_refused(&same));
}

/// One try has three tokens at most.
#[tokio::test(start_paused = true)]
async fn the_last_token_of_a_try_is_a_new_one() {
    let credential = Credential::doing(&[Way::GivesFor(1_800)]);
    let tokens = HubTokens::new(Arc::<Credential>::clone(&credential), date);
    let refused = [token("one", 100), token("two", 200)];
    let held = token("held", 3_600);
    tokens.was_taken(&held);
    let second = tokens.for_an_opening(&refused[..1]).await.unwrap();
    assert!(!second.is_fresh && second.token.is(&held));
    let third = tokens.for_an_opening(&refused).await.unwrap();
    assert!(third.is_fresh && !third.token.is(&held));
    assert_eq!(credential.calls().len(), 1);
}

/// The credential has given a refused one again meanwhile, for another opening. This try doesn't take it.
#[tokio::test(start_paused = true)]
async fn a_try_takes_no_held_token_that_it_has_seen_refused() {
    let credential = Credential::doing(&[Way::GivesFor(1_800)]);
    let tokens = HubTokens::new(Arc::<Credential>::clone(&credential), date);
    let refused = token("again", 3_600);
    tokens.was_taken(&refused);
    let given = tokens.for_an_opening(std::slice::from_ref(&refused)).await;
    let given = given.unwrap();
    assert!(given.is_fresh && !given.token.is(&refused));
}

/// Some credentials work the time out anew at each call.
#[tokio::test(start_paused = true)]
async fn a_refused_token_with_another_time_is_the_same_one() {
    let (_, tokens) = nobody_is_asked();
    tokens.was_refused(&token("same", 3_600));
    assert!(tokens.is_refused(&token("same", 3_601)));
}

#[tokio::test(start_paused = true)]
async fn the_last_three_refusals_are_remembered() {
    let (_, tokens) = nobody_is_asked();
    let refused = ["one", "two", "three", "four"].map(|text| token(text, 3_600));
    for token in &refused {
        tokens.was_refused(token);
        // Once more says nothing new.
        tokens.was_refused(token);
    }
    let remembered = refused.each_ref().map(|token| tokens.is_refused(token));
    assert_eq!(remembered, [false, true, true, true]);
}

/// Another receiver has renewed it already.
#[tokio::test(start_paused = true)]
async fn a_renewal_takes_the_token_that_is_held() {
    let (credential, tokens) = nobody_is_asked();
    let (old, new) = (token("old", 300), token("new", 3_600));
    tokens.was_taken(&new);
    assert!(
        tokens
            .later_than(old.runs_out)
            .await
            .unwrap()
            .token
            .is(&new)
    );
    assert_eq!(credential.calls(), []);
    assert!(tokens.later_than(new.runs_out).await.is_err());
    assert_eq!(credential.calls().len(), 1);
}

/// Another receiver's token, which this one's hub never took, runs out later than its own. Then a new one is wanted all the same.
#[tokio::test(start_paused = true)]
async fn a_renewal_takes_no_held_token_that_has_run_out() {
    let (credential, tokens) = nobody_is_asked();
    let (old, new) = (token("old", 300), token("new", 600));
    tokens.was_taken(&new);
    tokio::time::advance(Duration::from_secs(600)).await;
    assert!(tokens.later_than(old.runs_out).await.is_err());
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

/// Whoever waits is outside. Inside, it would go with the runtime.
#[test]
fn the_end_of_the_runtime_ends_a_fetch() {
    let runtime = tokio::runtime::Runtime::new().unwrap();
    let tokens = HubTokens::new(Credential::doing(&[Way::IsSilent]), date);
    let mut fetch = Box::pin(async move { tokens.for_an_opening(&[]).await.err() });
    let mut context = Context::from_waker(Waker::noop());
    {
        let _inside = runtime.enter();
        assert!(fetch.as_mut().poll(&mut context).is_pending());
    }
    drop(runtime);
    let end = fetch.as_mut().poll(&mut context);
    assert_eq!(end, Poll::Ready(Some(EndingKind::ConnectionFailed)));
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
    let opening = tokio::spawn(async move { of_the_opening.for_an_opening(&[]).await.is_ok() });
    is_asked.notified().await;
    opening.abort();
    assert!(opening.await.unwrap_err().is_cancelled());
    assert!(tokens.is_fetching());
    // A good token that is held waits for nobody.
    let good = token("good", 3_600);
    tokens.was_taken(&good);
    let polled = pin!(tokens.for_an_opening(&[])).poll(&mut Context::from_waker(Waker::noop()));
    assert!(matches!(polled, Poll::Ready(Ok(found)) if found.token.is(&good)));
    tokens.was_refused(&good);
    // Both for this call and for the next one, which gets its turn now.
    goes.send(()).unwrap();
    goes.send(()).unwrap();
    assert!(tokens.for_an_opening(&[]).await.is_err());
}
