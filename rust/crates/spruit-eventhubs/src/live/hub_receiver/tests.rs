//! What the real receiver does beside the promises of every receiver, which `live/tests/hub_tests.rs` holds it to.
//!
//! The hub is one in memory that speaks AMQP. The clock stands still until a test moves it.

use std::io;
use std::num::NonZeroUsize;
use std::pin::{Pin, pin};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::{Mutex, PoisonError};
use std::task::{Context, Poll, Waker};
use std::time::Duration;

use azure_core::credentials::Secret;
use tokio::io::{AsyncRead, AsyncWrite, DuplexStream, ReadBuf, duplex};
use tokio::time::Instant;

use super::*;
use crate::live::hub::{Condition, ConnectionNumber, MOST_BYTES_OF_A_MESSAGE, Step};
use crate::live::talk::token_exchange::HubToken;
use crate::live::tests::bytes::{NULL, TRUE};
use crate::live::tests::frames::{SECRET, command, error, uint};
use crate::live::tests::speaking_hub::{
    Credential, NAMESPACE, Peer, Same, SpeakingHub, Way, date, good_tokens, looks, passes, settles,
};
use crate::live::tests::stand_in::{HandsOver, StandIn};

mod part_tests;

const HOUR: Duration = Duration::from_secs(3_600);
const MINUTE: Duration = Duration::from_secs(60);

const fn seconds(count: u64) -> Duration {
    Duration::from_secs(count)
}

fn room(messages: usize) -> Room {
    Room {
        messages: NonZeroUsize::new(messages).unwrap(),
        bytes: usize::MAX,
    }
}

fn hub() -> SpeakingHub {
    // The first look at the date sets its clock.
    date();
    SpeakingHub::new(StandIn::new(HandsOver::One, 1))
}

/// The numbers that a call gives, or `None` if it waits. It is dropped then.
async fn call(receiver: &mut RealReceiver) -> Option<Result<Vec<u8>, Ending>> {
    let mut messages = VecDeque::new();
    let outcome = looks(pin!(receiver.receive(&mut messages))).await;
    let numbers = messages.iter().map(|message| message.bytes()[0]).collect();
    outcome.map(|outcome| outcome.map(|()| numbers))
}

/// Opens with these tokens, without a move of the clock.
async fn opens(hub: &SpeakingHub, tokens: &HubTokens) -> Result<RealReceiver, Ending> {
    let partition = hub.partition(tokens.clone(), room(3));
    let opening = pin!(partition.open(Place::Beginning));
    looks(opening).await.expect("it still opens")
}

fn ending(kind: EndingKind, step: Step, condition: Option<Condition>) -> Ending {
    Ending {
        kind,
        step,
        condition,
        connection: Some(ConnectionNumber(1)),
    }
}

/// Ten minutes are longer than any time in which a hub or Spruit gives a silent connection up.
#[tokio::test(start_paused = true)]
async fn the_connection_lives_while_the_program_is_away() {
    let hub = hub();
    let mut receiver = opens(&hub, &good_tokens()).await.unwrap();
    assert_eq!(call(&mut receiver).await, None);
    passes(10 * MINUTE).await;
    hub.stand_in.gets(0, vec![0]);
    passes(10 * MINUTE).await;
    // One look finds what has come meanwhile.
    let mut messages = VecDeque::new();
    let mut receiving = pin!(receiver.receive(&mut messages));
    let look = receiving
        .as_mut()
        .poll(&mut Context::from_waker(Waker::noop()));
    assert_eq!(look, Poll::Ready(Ok(())));
    assert!(hub.seen().signs_of_life >= 19);
    assert_eq!(hub.seen().accepted, 0);
}

#[tokio::test(start_paused = true)]
async fn an_opening_that_was_done_in_time_counts_later() {
    let hub = hub();
    hub.stand_in.answers_no_opening();
    let partition = hub.partition(good_tokens(), room(3));
    let mut opening = pin!(partition.open(Place::Beginning));
    assert!(looks(opening.as_mut()).await.is_none());
    passes(seconds(29)).await;
    hub.stand_in.answers_openings();
    passes(10 * MINUTE).await;
    let look = opening
        .as_mut()
        .poll(&mut Context::from_waker(Waker::noop()));
    assert!(matches!(look, Poll::Ready(Ok(_))));
}

/// All the steps come through if each byte is a step of its own, for both sides.
#[tokio::test(start_paused = true)]
async fn every_byte_can_come_alone() {
    let hub = hub();
    hub.manner().on_the_way = 1;
    for number in 0..5 {
        hub.stand_in
            .gets(number, vec![u8::try_from(number).unwrap()]);
    }
    let partition = hub.partition(good_tokens(), room(3));
    let mut opening = pin!(partition.open(Place::Beginning));
    let mut receiver = loop {
        if let Some(opened) = looks(opening.as_mut()).await {
            break opened.unwrap();
        }
    };
    let mut numbers = Vec::new();
    while numbers.len() < 5 {
        if let Some(more) = call(&mut receiver).await {
            numbers.extend(more.unwrap());
        }
    }
    assert_eq!(numbers, [0, 1, 2, 3, 4]);
}

/// Calls that are given up and made again ask for nothing twice.
#[tokio::test(start_paused = true)]
async fn the_hub_may_never_send_more_than_there_is_room_for() {
    never_sends_too_much(true).await;
    never_sends_too_much(false).await;
}

async fn never_sends_too_much(settles_events: bool) {
    let hub = hub();
    hub.manner().settles_events = settles_events;
    let mut receiver = opens(&hub, &good_tokens()).await.unwrap();
    let mut taken = 0_u32;
    for number in 0..40_u8 {
        for _ in 0..usize::from(number % 3) {
            let mut messages = VecDeque::new();
            let polled =
                pin!(receiver.receive(&mut messages)).poll(&mut Context::from_waker(Waker::noop()));
            assert!(polled.is_pending() || !messages.is_empty());
            taken += u32::try_from(messages.len()).unwrap();
        }
        settles().await;
        let most = hub.seen().allowed.iter().copied().max().unwrap_or(0);
        assert!(most <= taken + 3, "{most} for {taken}");
        hub.stand_in.gets(number.into(), vec![number]);
    }
    while let Some(more) = call(&mut receiver).await {
        taken += u32::try_from(more.unwrap().len()).unwrap();
    }
    assert_eq!(taken, 40);
    // Only what the hub hasn't settled itself needs our word.
    assert_eq!(hub.seen().accepted, if settles_events { 0 } else { 40 });
}

/// Of more frames than the receiver's window has at once.
#[tokio::test(start_paused = true)]
async fn the_largest_message_comes_in_small_frames() {
    let hub = hub();
    hub.manner().piece = 100;
    let message: Vec<u8> = (0..=250).cycle().take(MOST_BYTES_OF_A_MESSAGE).collect();
    hub.stand_in.gets(0, message.clone());
    let mut receiver = opens(&hub, &good_tokens()).await.unwrap();
    let mut messages = VecDeque::new();
    loop {
        settles().await;
        let polled =
            pin!(receiver.receive(&mut messages)).poll(&mut Context::from_waker(Waker::noop()));
        if polled.is_ready() {
            break;
        }
    }
    assert!(messages[0].bytes() == message);
}

/// So many connections are there, and so many were closed with a last word.
fn open_and_closed(hub: &SpeakingHub) -> (usize, usize) {
    let seen = hub.seen();
    (seen.are_there, seen.closes)
}

/// Whoever drops a receiver drops its connection, and the hub hears of it.
#[tokio::test(start_paused = true)]
async fn a_receiver_says_goodbye() {
    let hub = hub();
    let receiver = opens(&hub, &good_tokens()).await.unwrap();
    assert_eq!(open_and_closed(&hub), (1, 0));
    drop(receiver);
    settles().await;
    assert_eq!(open_and_closed(&hub), (0, 1));
    // The same if the hub has ended the receiver, and the program hasn't heard of it yet.
    let mut receiver = opens(&hub, &good_tokens()).await.unwrap();
    assert_eq!(call(&mut receiver).await, None);
    hub.stand_in
        .ends(EndingKind::TakenOver, Some(Condition::LinkStolen));
    settles().await;
    assert_eq!(open_and_closed(&hub), (0, 2));
    drop(receiver);
}

/// A connection that a test speaks for itself. Each dial takes the next stream.
#[derive(Clone, Default)]
struct Scripted(Arc<Mutex<VecDeque<DuplexStream>>>);

impl Scripted {
    /// The hub's side of the next connection. So many bytes can be on their way.
    fn peer(&self, on_the_way: usize) -> Peer<DuplexStream> {
        let (ours, theirs) = duplex(on_the_way);
        let mut streams = self.0.lock().unwrap_or_else(PoisonError::into_inner);
        streams.push_back(ours);
        Peer::new(theirs)
    }

    fn partition(&self) -> RealPartition<Self> {
        let names = HubNames::of(NAMESPACE, None, "readings", "$Default", "3").unwrap();
        RealPartition::new(self.clone(), names, good_tokens(), room(3))
    }
}

impl Dial for Scripted {
    type Bytes = DuplexStream;

    async fn dial(&self, progress: &Progress) -> Result<DuplexStream, Ending> {
        progress.is_at(Step::Connecting);
        let stream = {
            let mut streams = self.0.lock().unwrap_or_else(PoisonError::into_inner);
            streams.pop_front()
        };
        let Some(stream) = stream else {
            // The other side never answers.
            std::future::pending().await
        };
        progress.has_connected(ConnectionNumber(1));
        Ok(stream)
    }
}

/// It takes 20 seconds to connect.
#[derive(Clone)]
struct Late(Scripted);

impl Dial for Late {
    type Bytes = DuplexStream;

    async fn dial(&self, progress: &Progress) -> Result<DuplexStream, Ending> {
        tokio::time::sleep(seconds(20)).await;
        self.0.dial(progress).await
    }
}

/// So long each step before the open receiver waits at the most, and what the program hears then.
#[tokio::test(start_paused = true)]
async fn an_opening_has_thirty_seconds() {
    let time_is_over = |step, connection| {
        Some(Ending {
            kind: EndingKind::OpeningTookTooLong,
            step,
            condition: None,
            connection,
        })
    };
    let number = Some(ConnectionNumber(1));
    // Nobody at all, then one that never says a word, and one that never answers about the receiver.
    let nobody = Scripted::default();
    let silent = Scripted::default();
    let _peer = silent.peer(1 << 16);
    for (scripted, expected) in [
        (&nobody, time_is_over(Step::Connecting, None)),
        (&silent, time_is_over(Step::SigningIn, number)),
    ] {
        date();
        let mut opening = pin!(scripted.partition().open(Place::Beginning));
        assert!(looks(opening.as_mut()).await.is_none());
        passes(seconds(29)).await;
        assert!(looks(opening.as_mut()).await.is_none());
        passes(seconds(1)).await;
        assert_eq!(looks(opening.as_mut()).await.unwrap().err(), expected);
    }
    // The time of the login is what the connection has left.
    let names = HubNames::of(NAMESPACE, None, "readings", "$Default", "3").unwrap();
    let late = Late(Scripted::default());
    let _peer = late.0.peer(1 << 16);
    let partition = RealPartition::new(late, names, good_tokens(), room(3));
    let mut opening = pin!(partition.open(Place::Beginning));
    assert!(looks(opening.as_mut()).await.is_none());
    passes(seconds(30)).await;
    assert_eq!(
        looks(opening.as_mut()).await.unwrap().err(),
        time_is_over(Step::SigningIn, number)
    );

    let hub = hub();
    hub.stand_in.answers_no_opening();
    let partition = hub.partition(good_tokens(), room(3));
    let mut opening = pin!(partition.open(Place::Beginning));
    assert!(looks(opening.as_mut()).await.is_none());
    // The hub's signs of life don't make it longer.
    passes(seconds(30)).await;
    let expected = time_is_over(Step::OpeningTheReceiver, number);
    assert_eq!(looks(opening.as_mut()).await.unwrap().err(), expected);
    assert_eq!(hub.seen().are_there, 0);
}

#[tokio::test(start_paused = true)]
async fn nothing_opens_without_a_token() {
    let no_token = Some(Ending {
        kind: EndingKind::NoToken,
        step: Step::SigningIn,
        condition: None,
        connection: None,
    });
    let hub = hub();
    let credential = Credential::doing(&[Way::Fails]);
    let partition = hub.partition(tokens_from(&credential), room(3));
    let mut opening = pin!(partition.open(Place::Beginning));
    assert_eq!(looks(opening.as_mut()).await.unwrap().err(), no_token);
    let scope = "https://eventhubs.azure.net/.default".to_owned();
    assert_eq!(credential.calls(), [(scope, 0)]);

    // It may take longer than a try. Only whoever has the limit for all tries ends this, by dropping it.
    let credential = Credential::doing(&[Way::IsSilent]);
    let partition = hub.partition(HubTokens::new(credential, date), room(3));
    let mut opening = pin!(partition.open(Place::Beginning));
    assert!(looks(opening.as_mut()).await.is_none());
    passes(20 * MINUTE).await;
    assert!(looks(opening.as_mut()).await.is_none());
    assert_eq!(hub.seen().connections, 0);

    let credential = Credential::doing(&[Way::GivesAfter(4 * MINUTE, 3_600)]);
    let partition = hub.partition(HubTokens::new(credential, date), room(3));
    let mut opening = pin!(partition.open(Place::Beginning));
    assert!(looks(opening.as_mut()).await.is_none());
    passes(4 * MINUTE).await;
    assert!(looks(opening.as_mut()).await.unwrap().is_ok());
}

#[tokio::test(start_paused = true)]
async fn an_opening_that_is_dropped_goes_no_further() {
    let hub = hub();
    let credential = Credential::doing(&[Way::GivesAfter(seconds(10), 3_600)]);
    let partition = hub.partition(tokens_from(&credential), room(3));
    let mut opening = Box::pin(partition.open(Place::Beginning));
    assert!(looks(opening.as_mut()).await.is_none());
    drop(opening);
    passes(MINUTE).await;
    assert_eq!(credential.calls().len(), 1);
    assert_eq!(hub.seen().connections, 0);
}

fn tokens_from(credential: &Arc<Credential>) -> HubTokens {
    HubTokens::new(Arc::<Credential>::clone(credential), date)
}

fn tokens_of(hub: &SpeakingHub) -> Vec<String> {
    let seen = hub.seen();
    seen.tokens.iter().map(|(text, _)| text.clone()).collect()
}

fn call_times(credential: &Credential) -> Vec<u64> {
    credential.calls().into_iter().map(|(_, at)| at).collect()
}

#[tokio::test(start_paused = true)]
async fn a_token_that_has_run_out_as_it_comes_is_fetched_once_more() {
    for (ways, expected) in [
        (
            vec![Way::GivesFor(-1), Way::GivesFor(3_600)],
            "made-up-token-2",
        ),
        // The clock here can be the one that is wrong, so the hub decides.
        (vec![Way::GivesFor(-1)], "made-up-token-2"),
    ] {
        let hub = hub();
        let tokens = HubTokens::new(Credential::doing(&ways), date);
        let _receiver = opens(&hub, &tokens).await.unwrap();
        assert_eq!(tokens_of(&hub)[0], expected);
    }
}

#[tokio::test(start_paused = true)]
async fn a_good_token_is_used_again() {
    let hub = hub();
    let credential = Credential::doing(&[Way::GivesFor(3_600)]);
    let tokens = tokens_from(&credential);
    let _first = opens(&hub, &tokens).await.unwrap();
    let _second = opens(&hub, &tokens).await.unwrap();
    assert_eq!(tokens_of(&hub), ["made-up-token-1", "made-up-token-1"]);
}

/// A token that no credential of these tests has given.
fn held(tokens: &HubTokens, text: &'static str, good_for: Duration) {
    tokens.was_taken(&HubToken {
        token: Secret::new(text),
        runs_out: date() + good_for,
    });
}

/// Polls the opening, with all that goes on beside it, until this holds.
async fn opens_until(
    mut opening: Pin<&mut impl Future<Output = Result<RealReceiver, Ending>>>,
    holds: impl Fn() -> bool,
) {
    for _ in 0..3_000 {
        if holds() {
            return;
        }
        let polled = opening
            .as_mut()
            .poll(&mut Context::from_waker(Waker::noop()));
        assert!(polled.is_pending());
        tokio::task::yield_now().await;
    }
    panic!("it never came to that");
}

/// The opening goes on to its end, however many steps that takes.
async fn ends(
    mut opening: Pin<&mut impl Future<Output = Result<RealReceiver, Ending>>>,
) -> Result<RealReceiver, Ending> {
    for _ in 0..100 {
        if let Some(end) = looks(opening.as_mut()).await {
            return end;
        }
    }
    panic!("it never ends");
}

/// It has been withdrawn, perhaps. A new one goes out on the same connection.
#[tokio::test(start_paused = true)]
async fn a_held_token_that_the_hub_refuses_is_followed_by_a_new_one() {
    let hub = hub();
    hub.manner().statuses = VecDeque::from([401, 200]);
    let credential = Credential::doing(&[Way::GivesFor(1_800)]);
    let tokens = tokens_from(&credential);
    held(&tokens, "held", HOUR);
    let mut receiver = opens(&hub, &tokens).await.unwrap();
    assert_eq!(tokens_of(&hub), ["held", "made-up-token-1"]);
    assert_eq!(hub.seen().connections, 1);
    hub.stand_in.gets(0, vec![0]);
    assert_eq!(call(&mut receiver).await, Some(Ok(vec![0])));
    // The next receiver gets the new one, although the old one would have lasted longer.
    let _second = opens(&hub, &tokens).await.unwrap();
    assert_eq!(tokens_of(&hub)[2..], ["made-up-token-1"]);
    assert_eq!(credential.calls().len(), 1);
}

/// Another receiver has brought a second one meanwhile. After the third, it is over.
#[tokio::test(start_paused = true)]
async fn a_hub_that_refuses_everything_hears_three_tokens() {
    let hub = hub();
    // Each byte is a step of its own, so the test can come between the token and its answer.
    hub.manner().on_the_way = 1;
    hub.manner().statuses = VecDeque::from([401]);
    let credential = Credential::doing(&[Way::GivesFor(3_600)]);
    let tokens = tokens_from(&credential);
    held(&tokens, "first", HOUR);
    let partition = hub.partition(tokens.clone(), room(3));
    let mut opening = pin!(partition.open(Place::Beginning));
    opens_until(opening.as_mut(), || hub.seen().tokens.len() == 1).await;
    held(&tokens, "second", 2 * HOUR);
    let refused = ends(opening).await.err();
    let expected = ending(EndingKind::TokenRefused, Step::SigningIn, None);
    assert_eq!(refused, Some(expected));
    assert_eq!(tokens_of(&hub), ["first", "second", "made-up-token-1"]);
    assert_eq!(credential.calls().len(), 1);
}

/// The second one lasts longest. The next receiver doesn't get it all the same.
#[tokio::test(start_paused = true)]
async fn each_token_that_a_try_has_used_up_is_let_go_of() {
    let hub = hub();
    hub.manner().on_the_way = 1;
    hub.manner().statuses = VecDeque::from([401, 401, 200]);
    let credential = Credential::doing(&[Way::GivesFor(1_800)]);
    let tokens = tokens_from(&credential);
    held(&tokens, "first", HOUR);
    let partition = hub.partition(tokens.clone(), room(3));
    let mut opening = pin!(partition.open(Place::Beginning));
    opens_until(opening.as_mut(), || hub.seen().tokens.len() == 1).await;
    held(&tokens, "second", 2 * HOUR);
    let _receiver = ends(opening).await.unwrap();
    assert_eq!(tokens_of(&hub), ["first", "second", "made-up-token-1"]);
    let next = tokens.for_an_opening(&[]).await.unwrap();
    assert_eq!(next.token.token.secret(), "made-up-token-1");
}

/// Another token wouldn't help.
#[tokio::test(start_paused = true)]
async fn another_no_than_a_refused_token_ends_the_try() {
    let hub = hub();
    hub.manner().statuses = VecDeque::from([404, 200]);
    let tokens = good_tokens();
    held(&tokens, "held", HOUR);
    let refused = opens(&hub, &tokens).await.err();
    let expected = ending(EndingKind::NotFound, Step::SigningIn, None);
    assert_eq!(refused, Some(expected));
    assert_eq!(tokens_of(&hub), ["held"]);
    // It says nothing about the token.
    let _receiver = opens(&hub, &tokens).await.unwrap();
    assert_eq!(tokens_of(&hub), ["held", "held"]);
}

/// The other one's hub has refused it, after this one got it and before it went out.
#[tokio::test(start_paused = true)]
async fn a_token_that_another_receiver_shares_does_not_go_out_once_it_is_refused() {
    let hub = hub();
    hub.manner().on_the_way = 1;
    let credential = Credential::doing(&[Way::GivesFor(3_600)]);
    let tokens = tokens_from(&credential);
    held(&tokens, "held", HOUR);
    let shared = tokens.for_an_opening(&[]).await.unwrap().token;
    let partition = hub.partition(tokens.clone(), room(3));
    let mut opening = pin!(partition.open(Place::Beginning));
    opens_until(opening.as_mut(), || hub.seen().connections == 1).await;
    assert_eq!(tokens_of(&hub), [""; 0]);
    tokens.was_refused(&shared);
    assert!(ends(opening).await.is_ok());
    assert_eq!(tokens_of(&hub), ["made-up-token-1"]);
}

/// The credential has a memory of its own, and gives the same one again.
#[tokio::test(start_paused = true)]
async fn the_same_token_once_more_ends_the_try() {
    let hub = hub();
    hub.manner().statuses = VecDeque::from([401, 200]);
    let credential = Credential::doing(&[Way::GivesFor(3_600)]);
    let tokens = tokens_from(&credential);
    // The credential's first one.
    held(&tokens, "made-up-token-1", HOUR);
    let refused = opens(&hub, &tokens).await.err();
    let expected = ending(EndingKind::TokenRefused, Step::SigningIn, None);
    assert_eq!(refused, Some(expected));
    assert_eq!(tokens_of(&hub), ["made-up-token-1"]);
    let _receiver = opens(&hub, &tokens).await.unwrap();
    assert_eq!(tokens_of(&hub)[1..], ["made-up-token-2"]);
}

/// The hub refuses it for a while alone. A later opening may go out with it, since the credential gives it again.
#[tokio::test(start_paused = true)]
async fn a_later_opening_may_use_a_refused_token_that_the_credential_gives_again() {
    let hub = hub();
    hub.manner().statuses = VecDeque::from([200, 401, 200]);
    let tokens = HubTokens::new(Arc::new(Same), date);
    let _first = opens(&hub, &tokens).await.unwrap();
    // It is held now. In the same try, the credential has no other one.
    let refused = opens(&hub, &tokens).await.err();
    assert_eq!(refused.map(|it| it.kind), Some(EndingKind::TokenRefused));
    assert_eq!(tokens_of(&hub), ["same", "same"]);
    let _third = opens(&hub, &tokens).await.unwrap();
    assert_eq!(tokens_of(&hub), ["same", "same", "same"]);
}

/// Another receiver's hub refuses it before it goes out. The next attempt fetches a new one.
#[tokio::test(start_paused = true)]
async fn a_renewal_does_not_send_a_token_that_was_refused_meanwhile() {
    let hub = hub();
    hub.manner().on_the_way = 1;
    let credential = Credential::doing(&[Way::GivesFor(3_600)]);
    let tokens = tokens_from(&credential);
    let partition = hub.partition(tokens.clone(), room(3));
    let _receiver = ends(pin!(partition.open(Place::Beginning))).await.unwrap();
    held(&tokens, "newer", 2 * HOUR);
    let newer = tokens.for_an_opening(&[]).await.unwrap().token;
    let last_step = Duration::from_secs(5);
    passes(55 * MINUTE - last_step).await;
    tokio::time::advance(last_step).await;
    // The receiver has it after one turn, and its links aren't there yet. The time of the next fetch below shows that this attempt has failed.
    tokio::task::yield_now().await;
    tokens.was_refused(&newer);
    passes(MINUTE).await;
    assert_eq!(tokens_of(&hub), ["made-up-token-1", "made-up-token-2"]);
    assert_eq!(call_times(&credential), [0, 3_330]);
}

/// The 30 seconds stand still while the credential is asked, and go on behind it.
#[tokio::test(start_paused = true)]
async fn a_try_waits_for_its_second_token() {
    let four = Way::GivesAfter(4 * MINUTE, 3_600);
    let kind = |kind| Some(ending(kind, Step::SigningIn, None));
    for (way, status, waits, expected) in [
        (four, 200, 4 * MINUTE, None),
        // The hub never answers the second one.
        (
            four,
            0,
            4 * MINUTE + seconds(30),
            kind(EndingKind::OpeningTookTooLong),
        ),
        (Way::Fails, 200, Duration::ZERO, kind(EndingKind::NoToken)),
    ] {
        let hub = hub();
        hub.manner().statuses = VecDeque::from([401, status]);
        let tokens = HubTokens::new(Credential::doing(&[way]), date);
        held(&tokens, "held", 10 * HOUR);
        let partition = hub.partition(tokens, room(3));
        let mut opening = pin!(partition.open(Place::Beginning));
        if !waits.is_zero() {
            assert!(looks(opening.as_mut()).await.is_none());
            passes(waits - seconds(1)).await;
            assert!(looks(opening.as_mut()).await.is_none());
            passes(seconds(1)).await;
        }
        assert_eq!(looks(opening).await.unwrap().err(), expected);
    }
}

/// Whoever opens the receiver has a limit, and drops the opening then.
#[tokio::test(start_paused = true)]
async fn a_try_has_no_limit_while_the_credential_is_silent() {
    let hub = hub();
    hub.manner().statuses = VecDeque::from([401, 200]);
    let tokens = HubTokens::new(Credential::doing(&[Way::IsSilent]), date);
    held(&tokens, "held", 10 * HOUR);
    let partition = hub.partition(tokens, room(3));
    let mut opening = Box::pin(partition.open(Place::Beginning));
    assert!(looks(opening.as_mut()).await.is_none());
    passes(20 * MINUTE).await;
    assert!(looks(opening.as_mut()).await.is_none());
    drop(opening);
    settles().await;
    assert_eq!(hub.seen().are_there, 0);
}

/// Ten seconds have gone by as the hub refuses the first token, so the second one has twenty.
#[tokio::test(start_paused = true)]
async fn the_time_before_a_refusal_counts() {
    let hub = hub();
    // Each byte is a step of its own, so the test can come between the token and its answer.
    hub.manner().on_the_way = 1;
    hub.manner().statuses = VecDeque::from([401, 0]);
    let tokens = good_tokens();
    held(&tokens, "held", HOUR);
    let partition = hub.partition(tokens, room(3));
    let mut opening = pin!(partition.open(Place::Beginning));
    opens_until(opening.as_mut(), || hub.seen().tokens.len() == 1).await;
    tokio::time::advance(seconds(10)).await;
    opens_until(opening.as_mut(), || hub.seen().tokens.len() == 2).await;
    passes(seconds(19)).await;
    assert!(looks(opening.as_mut()).await.is_none());
    passes(seconds(1)).await;
    let end = looks(opening).await.unwrap().err();
    let expected = ending(EndingKind::OpeningTookTooLong, Step::SigningIn, None);
    assert_eq!(end, Some(expected));
}

/// That says nothing of the token, which never went out.
#[tokio::test(start_paused = true)]
async fn a_hub_without_a_link_for_tokens_refuses_none() {
    let hub = hub();
    hub.manner().refuses_token_links = true;
    let credential = Credential::doing(&[Way::GivesFor(3_600)]);
    let tokens = tokens_from(&credential);
    held(&tokens, "held", 2 * HOUR);
    let refused = opens(&hub, &tokens).await.err();
    let kinds = refused.map(|ending| (ending.kind, ending.step));
    assert_eq!(kinds, Some((EndingKind::TokenRefused, Step::SigningIn)));
    hub.manner().refuses_token_links = false;
    hub.manner().ends_token_sessions = true;
    let _receiver = opens(&hub, &tokens).await.unwrap();
    assert_eq!(tokens_of(&hub), ["held"]);
    // Nor at a renewal.
    hub.manner().refuses_token_links = true;
    held(&tokens, "newer", 4 * HOUR);
    passes(2 * HOUR).await;
    assert_eq!(tokens_of(&hub), ["held"]);
    hub.manner().refuses_token_links = false;
    passes(MINUTE).await;
    assert_eq!(tokens_of(&hub), ["held", "newer"]);
    assert_eq!(credential.calls(), []);
}

/// The hub ends the receiver in the same bytes in which it opens it. That is an open receiver with an ending, as if the two had come apart.
#[tokio::test(start_paused = true)]
async fn an_opening_counts_although_its_end_came_with_it() {
    let hub = hub();
    let stolen = error("amqp:link:stolen");
    hub.manner().behind_the_opening = command(0, 0x16, &[&uint(1), TRUE, &stolen]);
    let mut receiver = opens(&hub, &good_tokens()).await.unwrap();
    let expected = ending(
        EndingKind::TakenOver,
        Step::Receiving,
        Some(Condition::LinkStolen),
    );
    assert_eq!(call(&mut receiver).await, Some(Err(expected)));
}

#[tokio::test(start_paused = true)]
async fn a_message_counts_although_the_end_came_with_it() {
    let hub = hub();
    let mut receiver = opens(&hub, &good_tokens()).await.unwrap();
    assert_eq!(call(&mut receiver).await, None);
    let stolen = error("amqp:link:stolen");
    hub.manner().behind_a_message = command(0, 0x16, &[&uint(1), TRUE, &stolen]);
    hub.stand_in.gets(0, vec![0]);
    assert_eq!(call(&mut receiver).await, Some(Ok(vec![0])));
    let expected = ending(
        EndingKind::TakenOver,
        Step::Receiving,
        Some(Condition::LinkStolen),
    );
    assert_eq!(call(&mut receiver).await, Some(Err(expected)));
}

/// Another receiver has renewed it, and its hub took it. If ours refuses it, it isn't held any longer. After any other answer, it stays.
#[tokio::test(start_paused = true)]
async fn a_held_token_that_is_refused_at_a_renewal_goes_too() {
    for (status, third, calls) in [(401, "made-up-token-2", 2), (500, "made-up-other", 1)] {
        let hub = hub();
        hub.manner().statuses = VecDeque::from([200, status, 200]);
        let credential = Credential::doing(&[Way::GivesFor(3_600)]);
        let tokens = tokens_from(&credential);
        let _receiver = opens(&hub, &tokens).await.unwrap();
        held(&tokens, "made-up-other", 2 * HOUR);
        passes(HOUR).await;
        assert_eq!(tokens_of(&hub), ["made-up-token-1", "made-up-other", third]);
        assert_eq!(credential.calls().len(), calls);
    }
}

/// The hub closes the connection in the same bytes in which it refuses the token. The next opening must not try with that one again.
#[tokio::test(start_paused = true)]
async fn a_refused_token_goes_although_the_end_came_with_the_refusal() {
    let hub = hub();
    let credential = Credential::doing(&[Way::GivesFor(3_600)]);
    let tokens = tokens_from(&credential);
    {
        let mut manner = hub.manner();
        manner.statuses = VecDeque::from([401, 200]);
        manner.behind_an_answer = command(0, 0x18, &[NULL]);
    }
    let refused = opens(&hub, &tokens).await.err();
    let expected = ending(EndingKind::TokenRefused, Step::SigningIn, None);
    assert_eq!(refused, Some(expected));
    let _receiver = opens(&hub, &tokens).await.unwrap();
    assert_eq!(tokens_of(&hub), ["made-up-token-1", "made-up-token-2"]);
}

/// Two openings at once ask the credential once.
#[tokio::test(start_paused = true)]
async fn one_fetch_is_under_way_at_a_time() {
    let hub = hub();
    let credential = Credential::doing(&[Way::GivesAfter(seconds(10), 3_600)]);
    let tokens = tokens_from(&credential);
    let partition = hub.partition(tokens, room(3));
    let (mut first, mut second) = (
        pin!(partition.open(Place::Beginning)),
        pin!(partition.open(Place::Beginning)),
    );
    assert!(looks(first.as_mut()).await.is_none());
    assert!(looks(second.as_mut()).await.is_none());
    passes(seconds(10)).await;
    assert!(looks(first.as_mut()).await.unwrap().is_ok());
    assert!(looks(second.as_mut()).await.unwrap().is_ok());
    assert_eq!(call_times(&credential), [0]);
}

#[tokio::test(start_paused = true)]
async fn a_token_is_renewed_five_minutes_before_it_runs_out() {
    let hub = hub();
    let credential = Credential::doing(&[Way::GivesFor(3_600)]);
    let mut receiver = opens(&hub, &tokens_from(&credential)).await.unwrap();
    passes(3 * HOUR).await;
    assert_eq!(call_times(&credential), [0, 3_300, 6_600, 9_900]);
    let expected = [1, 2, 3, 4].map(|number| format!("made-up-token-{number}"));
    assert_eq!(tokens_of(&hub), expected);
    // All on one connection, and the events go on.
    hub.stand_in.gets(0, vec![0]);
    assert_eq!(call(&mut receiver).await, Some(Ok(vec![0])));
    assert_eq!(hub.seen().connections, 1);
}

/// An attempt has 30 seconds, and the next one comes 30 seconds after it.
#[tokio::test(start_paused = true)]
async fn a_renewal_that_brings_nothing_is_tried_again() {
    let hub = hub();
    let credential = Credential::doing(&[
        Way::GivesFor(3_600),
        // At 3,300 and 3,330.
        Way::Fails,
        // Runs out no later than the one that the hub has.
        Way::GivesFor(270),
        // At 3,360, until 3,390.
        Way::IsSilent,
        // At 3,420, 3,450 and 3,510.
        Way::GivesFor(3_600),
    ]);
    hub.manner().statuses = VecDeque::from([200, 401, 0, 200]);
    let mut receiver = opens(&hub, &tokens_from(&credential)).await.unwrap();
    passes(HOUR + 5 * MINUTE).await;
    assert_eq!(
        call_times(&credential),
        [0, 3_300, 3_330, 3_360, 3_420, 3_450, 3_510]
    );
    let expected = [1, 5, 6, 7].map(|number| format!("made-up-token-{number}"));
    assert_eq!(tokens_of(&hub), expected);
    hub.stand_in.gets(0, vec![0]);
    assert_eq!(call(&mut receiver).await, Some(Ok(vec![0])));
}

/// Its attempt was given up ten seconds before.
#[tokio::test(start_paused = true)]
async fn a_token_that_comes_too_late_is_not_used() {
    let hub = hub();
    let credential = Credential::doing(&[
        Way::GivesFor(3_600),
        Way::GivesAfter(seconds(40), 3_600),
        Way::GivesFor(3_600),
    ]);
    let _receiver = opens(&hub, &tokens_from(&credential)).await.unwrap();
    passes(HOUR).await;
    assert_eq!(call_times(&credential), [0, 3_300, 3_360]);
    assert_eq!(tokens_of(&hub), ["made-up-token-1", "made-up-token-3"]);
}

/// The first renewal is due at once. The next one comes 30 seconds after it, although it is due at once too.
#[tokio::test(start_paused = true)]
async fn a_token_with_little_time_is_followed_by_a_pause() {
    let hub = hub();
    let credential =
        Credential::doing(&[Way::GivesFor(100), Way::GivesFor(200), Way::GivesFor(3_600)]);
    let tokens = tokens_from(&credential);
    let _receiver = opens(&hub, &tokens).await.unwrap();
    settles().await;
    assert_eq!(tokens_of(&hub), ["made-up-token-1", "made-up-token-2"]);
    // The hub has taken the second one, so what follows is no pause after a failure.
    let shared = tokens.for_an_opening(&[]).await.unwrap().token;
    assert_eq!(shared.runs_out, date() + seconds(200));
    passes(2 * MINUTE).await;
    assert_eq!(call_times(&credential), [0, 0, 30]);
}

#[tokio::test(start_paused = true)]
async fn an_ending_behind_the_last_token_says_that_it_ran_out() {
    for (kind, condition, expected) in [
        (
            EndingKind::RightRefused,
            Condition::UnauthorizedAccess,
            EndingKind::TokenRanOut,
        ),
        (
            EndingKind::Other,
            Condition::DetachForced,
            EndingKind::TokenRanOut,
        ),
        (
            EndingKind::TakenOver,
            Condition::LinkStolen,
            EndingKind::TakenOver,
        ),
    ] {
        for (time, is_over) in [(HOUR - seconds(1), false), (HOUR, true)] {
            let hub = hub();
            let started = Instant::now();
            let credential = Credential::doing(&[Way::GivesFor(3_600), Way::Fails]);
            let mut receiver = opens(&hub, &HubTokens::new(credential, date))
                .await
                .unwrap();
            passes(time - started.elapsed()).await;
            // The read goes on without a good token, for as long as the hub lets it.
            assert_eq!(call(&mut receiver).await, None);
            hub.stand_in.ends(kind, Some(condition));
            let found = call(&mut receiver).await.unwrap().unwrap_err();
            let expected = if is_over { expected } else { kind };
            assert_eq!(found, ending(expected, Step::Receiving, Some(condition)));
        }
    }
}

/// On a quiet partition, only the hub's signs of life tell that the connection is still there.
#[tokio::test(start_paused = true)]
async fn a_hub_that_says_nothing_for_two_minutes_is_gone() {
    let hub = hub();
    let mut receiver = opens(&hub, &good_tokens()).await.unwrap();
    hub.manner().is_silent = true;
    // One more sign was under way.
    passes(seconds(30) + 2 * MINUTE - seconds(1)).await;
    assert_eq!(call(&mut receiver).await, None);
    passes(seconds(2)).await;
    let expected = ending(EndingKind::ConnectionFailed, Step::Receiving, None);
    assert_eq!(call(&mut receiver).await, Some(Err(expected)));
}

/// The hub takes no byte any more, although it goes on sending. A few signs of life of ours still find room on the way.
#[tokio::test(start_paused = true)]
async fn a_hub_that_takes_nothing_for_two_minutes_is_gone() {
    let hub = hub();
    hub.manner().on_the_way = 16;
    let mut receiver = opens(&hub, &good_tokens()).await.unwrap();
    assert_eq!(call(&mut receiver).await, None);
    hub.manner().is_deaf = true;
    // The first two signs fill the way, and the third finds no room.
    passes(5 * MINUTE - seconds(1)).await;
    assert_eq!(call(&mut receiver).await, None);
    passes(seconds(2)).await;
    let found = call(&mut receiver).await;
    let expected = ending(EndingKind::ConnectionFailed, Step::Receiving, None);
    assert_eq!(found, Some(Err(expected)));
}

/// A stream that counts how often somebody wants to read from it.
struct Counted {
    bytes: DuplexStream,
    reads: Arc<AtomicUsize>,
}

impl AsyncRead for Counted {
    fn poll_read(
        mut self: Pin<&mut Self>,
        context: &mut Context<'_>,
        room: &mut ReadBuf<'_>,
    ) -> Poll<io::Result<()>> {
        self.reads.fetch_add(1, Ordering::Relaxed);
        Pin::new(&mut self.bytes).poll_read(context, room)
    }
}

impl AsyncWrite for Counted {
    fn poll_write(
        mut self: Pin<&mut Self>,
        context: &mut Context<'_>,
        bytes: &[u8],
    ) -> Poll<io::Result<usize>> {
        Pin::new(&mut self.bytes).poll_write(context, bytes)
    }

    fn poll_flush(mut self: Pin<&mut Self>, context: &mut Context<'_>) -> Poll<io::Result<()>> {
        Pin::new(&mut self.bytes).poll_flush(context)
    }

    fn poll_shutdown(mut self: Pin<&mut Self>, context: &mut Context<'_>) -> Poll<io::Result<()>> {
        Pin::new(&mut self.bytes).poll_shutdown(context)
    }
}

#[derive(Clone)]
struct Counts {
    hub: SpeakingHub,
    reads: Arc<AtomicUsize>,
}

impl Dial for Counts {
    type Bytes = Counted;

    async fn dial(&self, progress: &Progress) -> Result<Counted, Ending> {
        let bytes = self.hub.dial(progress).await?;
        let reads = Arc::clone(&self.reads);
        Ok(Counted { bytes, reads })
    }
}

/// A sign of life is due and can't go out. The task has to wait until the hub takes something, or until its time is over.
#[tokio::test(start_paused = true)]
async fn a_task_that_cannot_write_waits() {
    let hub = hub();
    hub.manner().on_the_way = 16;
    let names = HubNames::of(NAMESPACE, None, "readings", "$Default", "3").unwrap();
    let reads = Arc::new(AtomicUsize::new(0));
    let dial = Counts {
        hub: hub.clone(),
        reads: Arc::clone(&reads),
    };
    let partition = RealPartition::new(dial, names, good_tokens(), room(3));
    let mut opening = pin!(partition.open(Place::Beginning));
    let mut receiver = looks(opening.as_mut()).await.unwrap().unwrap();
    hub.manner().is_deaf = true;
    // Two signs fill the way, the third waits in the line, and the fourth is due.
    passes(4 * MINUTE).await;
    let before = reads.load(Ordering::Relaxed);
    passes(seconds(50)).await;
    // The hub gives a sign each 30 seconds.
    let since = reads.load(Ordering::Relaxed) - before;
    assert!(since < 20, "it has looked {since} times");
    assert_eq!(call(&mut receiver).await, None);
}

/// Everything that a program can see of a receiver and its endings, with a hub that writes a secret wherever it can.
#[tokio::test(start_paused = true)]
async fn no_token_and_no_text_of_the_hubs_comes_out() {
    let mut shown = String::new();
    let hub = hub();
    let tokens = good_tokens();
    let partition = hub.partition(tokens.clone(), room(3));
    shown += &format!("{partition:?}");
    let mut receiver = opens(&hub, &tokens).await.unwrap();
    shown += &format!("{receiver:?}");
    hub.stand_in
        .ends(EndingKind::Other, Some(Condition::Unknown));
    let ending = call(&mut receiver).await.unwrap().unwrap_err();
    shown += &format!("{ending} {ending:?} {receiver:?}");
    hub.manner().statuses = VecDeque::from([401]);
    let ending = opens(&hub, &tokens).await.unwrap_err();
    shown += &format!("{ending} {ending:?}");
    for hidden in ["made-up", NAMESPACE, "readings", SECRET] {
        assert!(!shown.contains(hidden), "it shows {hidden}");
    }
}

#[tokio::test(start_paused = true)]
async fn each_connection_has_a_name_without_a_meaning() {
    let hub = hub();
    let tokens = good_tokens();
    for _ in 0..3 {
        drop(opens(&hub, &tokens).await.unwrap());
        settles().await;
    }
    let names = hub.seen().containers.clone();
    assert_eq!(names.len(), 3);
    for name in &names {
        assert!(name.len() == 32 && name.chars().all(|c| c.is_ascii_hexdigit()));
    }
    assert!(names[0] != names[1] && names[1] != names[2] && names[0] != names[2]);
}

#[test]
fn without_a_runtime_nothing_opens() {
    let opening = hub_without_a_clock().open(Place::Beginning);
    let Poll::Ready(Err(ending)) = pin!(opening).poll(&mut Context::from_waker(Waker::noop()))
    else {
        panic!("it opens");
    };
    assert_eq!(ending.kind, EndingKind::NoRuntime);
}

fn hub_without_a_clock() -> RealPartition<Scripted> {
    Scripted::default().partition()
}

/// Whoever waits hears of it, and never waits for a task that is gone.
#[test]
fn the_end_of_the_runtime_ends_the_receiver() {
    let runtime = || {
        tokio::runtime::Builder::new_current_thread()
            .enable_time()
            .start_paused(true)
            .build()
            .unwrap()
    };
    let first = runtime();
    let mut receiver = first.block_on(async { opens(&hub(), &good_tokens()).await.unwrap() });
    drop(first);
    let found = runtime().block_on(call(&mut receiver));
    let expected = ending(EndingKind::ConnectionFailed, Step::Receiving, None);
    assert_eq!(found, Some(Err(expected)));

    let first = runtime();
    let mut opening = Box::pin(hub_without_a_clock().open(Place::Beginning));
    first.block_on(async { assert!(looks(opening.as_mut()).await.is_none()) });
    drop(first);
    let found = runtime().block_on(looks(opening.as_mut()));
    assert_eq!(
        found.unwrap().unwrap_err().kind,
        EndingKind::ConnectionFailed
    );
}

/// A dial with a mistake in it.
#[derive(Clone)]
struct Panics;

impl Dial for Panics {
    type Bytes = DuplexStream;

    async fn dial(&self, _: &Progress) -> Result<DuplexStream, Ending> {
        std::panic::resume_unwind(Box::new(SECRET))
    }
}

#[tokio::test(start_paused = true)]
async fn a_mistake_of_spruits_says_so() {
    let names = HubNames::of(NAMESPACE, None, "readings", "$Default", "3").unwrap();
    let partition = RealPartition::new(Panics, names, good_tokens(), room(3));
    let mut opening = pin!(partition.open(Place::Beginning));
    let found = looks(opening.as_mut()).await.unwrap().unwrap_err();
    assert_eq!(found.kind, EndingKind::SpruitIsAtFault);
}
