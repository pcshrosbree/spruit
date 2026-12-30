//! A layer around the program's credential that delays a call, refuses it, cuts it off or loses the reply (decision 0118, "tokens"). The
//! credential's own interface is enough for it. It is known there what the token is for, and the hub's memory hears of a token only behind
//! the layer.

use std::future::Future;
use std::pin::Pin;
use std::sync::{Arc, Mutex};
use std::time::Duration;

use azure_core::credentials::{AccessToken, TokenCredential, TokenRequestOptions};
use azure_core::error::ErrorKind;
use tokio::time::{self, Instant};

use super::server::Gate;
use super::token_keeper_tests::{Scripted, TenSeconds, Way, ask, keeper_asking};
use crate::retry::steps::{EndReason, WhyNoToken};

const DELAY: Duration = Duration::from_secs(20);

/// What happens to one call.
#[derive(Debug, Clone)]
enum Trouble {
    None,
    Delayed,
    /// The credential is not asked.
    Refused,
    /// It ends once the credential has begun, which opens the gate.
    CutOff(Arc<[Gate; 2]>),
    /// The credential gives a token, and nobody hears of it.
    ReplyLost,
    /// The call itself panics, before there is a future.
    Panics,
}

#[derive(Debug)]
struct Troubled {
    credential: Arc<Scripted>,
    /// For the next call. After it, there is none.
    next: Mutex<Trouble>,
    /// What each token was for.
    asked_for: Mutex<Vec<String>>,
}

impl Troubled {
    fn around(credential: &Arc<Scripted>) -> Arc<Self> {
        Arc::new(Self {
            credential: Arc::clone(credential),
            next: Mutex::new(Trouble::None),
            asked_for: Mutex::default(),
        })
    }

    fn has(&self, trouble: Trouble) {
        *self.next.lock().unwrap() = trouble;
    }
}

/// As the library's macro writes it.
impl TokenCredential for Troubled {
    fn get_token<'this, 'scopes, 'scope, 'options, 'answer>(
        &'this self,
        scopes: &'scopes [&'scope str],
        options: Option<TokenRequestOptions<'options>>,
    ) -> Pin<Box<dyn Future<Output = azure_core::Result<AccessToken>> + Send + 'answer>>
    where
        Self: 'answer,
        'this: 'answer,
        'scopes: 'answer,
        'scope: 'answer,
        'options: 'answer,
    {
        self.asked_for.lock().unwrap().push(scopes.concat());
        let trouble = std::mem::replace(&mut *self.next.lock().unwrap(), Trouble::None);
        assert!(!matches!(trouble, Trouble::Panics), "planned");
        let failed = || azure_core::Error::with_message(ErrorKind::Credential, "planned");
        Box::pin(async move {
            match trouble {
                Trouble::None => self.credential.get_token(scopes, options).await,
                Trouble::Delayed => {
                    time::sleep(DELAY).await;
                    self.credential.get_token(scopes, options).await
                }
                Trouble::Refused | Trouble::Panics => Err(failed()),
                Trouble::CutOff(gates) => tokio::select! {
                    token = self.credential.get_token(scopes, options) => token,
                    () = gates[0].is_open() => Err(failed()),
                },
                Trouble::ReplyLost => {
                    self.credential.get_token(scopes, options).await?;
                    Err(failed())
                }
            }
        })
    }
}

#[tokio::test(start_paused = true)]
async fn a_token_can_be_delayed() {
    let layer = Troubled::around(&Scripted::doing(&[Way::Gives("one", 60)]));
    let keeper = keeper_asking(&layer, Arc::<TenSeconds>::default());
    layer.has(Trouble::Delayed);
    let begun = Instant::now();
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer one");
    assert_eq!(begun.elapsed(), DELAY);
    let asked_for = layer.asked_for.lock().unwrap().clone();
    assert_eq!(asked_for, ["https://storage.azure.com/.default"]);
}

/// The hub has had no token yet then, also if the credential has given the one that was lost. So there is no other try.
#[tokio::test(start_paused = true)]
async fn a_token_can_be_refused_or_cut_off_or_lost_on_its_way() {
    let gates = Arc::<[Gate; 2]>::default();
    for (trouble, way, calls) in [
        (Trouble::Refused, Way::Gives("one", 60), 0),
        (
            Trouble::CutOff(Arc::clone(&gates)),
            Way::Waits(Arc::clone(&gates)),
            1,
        ),
        (Trouble::ReplyLost, Way::Gives("one", 60), 1),
    ] {
        let credential = Scripted::doing(&[way]);
        let layer = Troubled::around(&credential);
        let keeper = keeper_asking(&layer, Arc::<TenSeconds>::default());
        layer.has(trouble.clone());
        let failed = Err(EndReason::NoToken(WhyNoToken::Failed));
        let begun = Instant::now();
        assert_eq!(ask(&keeper, 30).await, failed, "{trouble:?}");
        // It is the layer that has ended the call. By itself, the credential would wait for a minute.
        assert_eq!(begun.elapsed(), Duration::ZERO, "{trouble:?}");
        assert_eq!(credential.calls(), calls, "{trouble:?}");
    }
}

/// It counts like an error of the credential, and the next request asks it again.
#[tokio::test(start_paused = true)]
async fn a_credential_that_panics_as_it_is_called_has_failed() {
    let credential = Scripted::doing(&[Way::Gives("one", 60)]);
    let layer = Troubled::around(&credential);
    let keeper = keeper_asking(&layer, Arc::<TenSeconds>::default());
    layer.has(Trouble::Panics);
    let failed = Err(EndReason::NoToken(WhyNoToken::Failed));
    let begun = Instant::now();
    assert_eq!(ask(&keeper, 30).await, failed);
    assert_eq!((begun.elapsed(), credential.calls()), (Duration::ZERO, 0));
    assert_eq!(ask(&keeper, 30).await.unwrap(), "Bearer one");
}

#[tokio::test(start_paused = true)]
async fn after_a_planned_failure_the_strategy_goes_on() {
    let ways = [
        Way::Gives("old", 0),
        Way::Gives("old", 0),
        Way::Gives("new", 60),
    ];
    let credential = Scripted::doing(&ways);
    let layer = Troubled::around(&credential);
    let keeper = keeper_asking(&layer, Arc::<TenSeconds>::default());
    ask(&keeper, 60).await.unwrap();
    layer.has(Trouble::Refused);
    let begun = Instant::now();
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer new");
    assert_eq!(begun.elapsed(), Duration::from_secs(10));
    assert_eq!(layer.asked_for.lock().unwrap().len(), 4);
}
