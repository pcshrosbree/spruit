//! The token on the requests themselves (decision 0124).

use std::panic;
use std::sync::{Arc, Mutex};
use std::time::Duration;

use super::asking::{
    Answer, StillClock, Tries, last_failure, page_with_one_file, question, request, request_with,
};
use super::entry_tests::properties;
use super::server::{Gate, SECRET, Server, Step, answer, answer_with, one_file};
use super::token_keeper_tests::{Odd, Scripted, Way, keeper, keeper_asking, token_from};
use crate::date_clock::since_1970;
use crate::retry::clock::TimeLimit;
use crate::retry::programs_own::Shared;
use crate::retry::run::{Request, RequestError, RunningRequest, Sender, start};
use crate::retry::silence::Silence;
use crate::retry::steps::{EndReason, WhyNoToken};
use crate::retry::strategy::RetryStrategy;
use crate::retry::{RequestKind, RetryContext, RetryFailure, TryResult};
use crate::storage::Unusable;
use crate::storage::answer_head::StorageCode;
use crate::storage::container::{Container, KindSender, PageSender};
use crate::storage::entry_address::EntryAddress;
use crate::storage::entry_kind::EntryKind;
use crate::storage::list_page::WhichPage;
use crate::storage::lookup::Lookup;
use crate::storage::token::Token;
use crate::storage::wire::{Fault, Watch, Wire};
use azure_core::http::policies::Policy;
use azure_core::http::{Context, Method, Request as HttpRequest, Url};
use tokio::task::yield_now;
use tokio::time;

fn container(server: &Server, credential: &Arc<Scripted>) -> Container {
    let lookup = Lookup::of_the_system(Arc::default());
    let (keeper, _) = keeper(credential);
    Container::with(server.container(), keeper, lookup, since_1970).unwrap()
}

/// Asks for a page, with up to five tries.
async fn page(container: &Container) -> (Result<Answer, RequestError>, Vec<TryResult>) {
    let strategy = Tries::at_most(5);
    let sender = PageSender::asking(container.clone(), WhichPage::default());
    let outcome = request(sender, &strategy).outcome().await;
    (outcome, strategy.heard())
}

/// The tokens that the server got, one for each request.
pub(super) fn tokens(server: &Server) -> Vec<String> {
    let requests = server.requests();
    let of = |head: &String| {
        let all: Vec<_> = head
            .lines()
            .filter_map(|line| line.split_once(": "))
            .filter(|(name, _)| name.eq_ignore_ascii_case("authorization"))
            .map(|(_, value)| value.to_owned())
            .collect();
        assert_eq!(all.len(), 1, "{all:?}");
        all.into_iter().next().unwrap()
    };
    requests.iter().map(of).collect()
}

#[tokio::test]
async fn each_kind_of_request_carries_the_one_token() {
    let server = Server::with(|number| {
        let step = match number {
            0 | 1 => answer("200 OK", &one_file()),
            _ => properties("200 OK", ""),
        };
        vec![Step::Send(step)]
    })
    .await;
    let credential = Scripted::doing(&[Way::Gives("one", 60), Way::Fails]);
    let container = container(&server, &credential);
    for _ in 0..2 {
        assert_eq!(page(&container).await.0.unwrap(), Ok(page_with_one_file()));
    }
    let address = EntryAddress::of("a/b").unwrap();
    let sender = KindSender::asking(container, address);
    let kind = question(sender, &Tries::at_most(1)).outcome().await;
    assert!(matches!(kind.unwrap(), Ok(EntryKind::File(_))));
    assert_eq!(tokens(&server), ["Bearer one"; 3]);
    assert_eq!(credential.calls(), 1);
}

#[tokio::test]
async fn after_a_401_there_is_no_second_request_and_the_token_is_dropped() {
    let demand = format!(
        "WWW-Authenticate: Bearer authorization_uri=https://login.example/{SECRET}/oauth2/authorize resource_id=https://storage.example\r\n"
    );
    for headers in ["", demand.as_str()] {
        let refusal = answer_with(headers, "401 Unauthorized", b"");
        let refusal = String::from_utf8(refusal).unwrap();
        // The code of a real answer in the place of the secret.
        let refusal = refusal.replacen(SECRET, "InvalidAuthenticationInfo", 1);
        let server = Server::always(refusal.into_bytes()).await;
        let credential = Scripted::doing(&[Way::Gives("one", 60), Way::Gives("two", 60)]);
        let container = container(&server, &credential);
        for (requests, sent) in [(1, &["Bearer one"][..]), (2, &["Bearer one", "Bearer two"])] {
            let (outcome, heard) = page(&container).await;
            assert!(!format!("{outcome:?}").contains(SECRET), "{outcome:?}");
            let error = outcome.unwrap().unwrap_err();
            assert_eq!(error.why, Unusable::Refused);
            let head = error.head.unwrap();
            assert_eq!(head.status, 401);
            assert_eq!(head.code, Some(StorageCode::InvalidAuthenticationInfo));
            assert_eq!(heard, [TryResult::Answered]);
            assert_eq!(tokens(&server), sent);
            assert_eq!(credential.calls(), requests);
        }
    }
}

/// Nobody has seen such a 401.
#[tokio::test]
async fn after_a_401_with_an_invalid_length_the_token_stays() {
    let refusal = "HTTP/1.1 401 Unauthorized\r\nContent-Length: 00000000000000000000\r\nConnection: close\r\n\r\n";
    let server =
        Server::with(move |_| vec![Step::Send(refusal.as_bytes().to_vec()), Step::Close]).await;
    let credential = Scripted::doing(&[Way::Gives("one", 60), Way::Gives("two", 60)]);
    let container = container(&server, &credential);
    let sender = PageSender::asking(container.clone(), WhichPage::default());
    let outcome = request(sender, &Tries::at_most(2)).outcome().await;
    assert_eq!(last_failure(&outcome), Some(RetryFailure::BrokenOff));
    assert_eq!(tokens(&server), ["Bearer one"; 2]);
    assert_eq!(credential.calls(), 1);
}

/// A server can close a connection at any moment. A try that is on its way there has failed like any other, and says nothing of the token.
///
/// The client may also open a new connection for its second try. That is right too, and then this goes round once more.
#[tokio::test]
async fn a_try_on_a_connection_that_the_server_closes_has_failed_and_the_token_stays() {
    for _ in 0..100 {
        let server = Server::with(|number| match number {
            0 => vec![Step::Send(answer("503 Busy", b"")), Step::CloseOnTheNext],
            _ => vec![Step::Send(answer("200 OK", &one_file()))],
        })
        .await;
        let credential = Scripted::doing(&[Way::Gives("one", 60), Way::Gives("two", 60)]);
        let container = container(&server, &credential);
        let strategy = Tries::at_most(3);
        let sender = PageSender::asking(container, WhichPage::default());
        let outcome = request(sender, &strategy).outcome().await;
        assert_eq!(outcome.unwrap(), Ok(page_with_one_file()));
        // The server has not read the try that broke off. The one before it and the one after it have the same token.
        assert_eq!(server.connections(), [0, 1]);
        assert_eq!(tokens(&server), ["Bearer one"; 2]);
        assert_eq!(credential.calls(), 1);
        let busy = Some(RetryFailure::Busy);
        let failures = strategy.failures_before();
        if failures == [None, busy] {
            continue;
        }
        assert_eq!(failures, [None, busy, Some(RetryFailure::BrokenOff)]);
        let failed = TryResult::Failed;
        assert_eq!(strategy.heard(), [failed, failed, TryResult::Answered]);
        return;
    }
    panic!("the client never kept the connection");
}

/// It is about rights, which a new token seldom changes.
#[tokio::test]
async fn after_a_403_the_token_stays() {
    let server = Server::always(answer("403 Forbidden", b"")).await;
    let credential = Scripted::doing(&[Way::Gives("one", 60), Way::Gives("two", 60)]);
    let container = container(&server, &credential);
    for _ in 0..2 {
        let (outcome, _) = page(&container).await;
        assert_eq!(outcome.unwrap().unwrap_err().why, Unusable::Refused);
    }
    assert_eq!(tokens(&server), ["Bearer one"; 2]);
    assert_eq!(credential.calls(), 1);
}

/// If only the machine's clock is fast, storage takes the token. So Spruit fetches once more, and then storage decides.
#[tokio::test]
async fn a_token_that_has_run_out_twice_goes_out_once() {
    let server = Server::always(answer("200 OK", &one_file())).await;
    let ways = [Way::Gives("old", -1), Way::Gives("older", -2), Way::Fails];
    let credential = Scripted::doing(&ways);
    let (outcome, heard) = page(&container(&server, &credential)).await;
    assert_eq!(outcome.unwrap(), Ok(page_with_one_file()));
    assert_eq!(heard, [TryResult::Answered]);
    assert_eq!(tokens(&server), ["Bearer older"]);
    assert_eq!(credential.calls(), 2);
}

/// A good token runs out during the wait, or is refused. If the next one has run out already when it comes, there is one more, and that
/// one goes out as it is.
#[tokio::test]
async fn a_token_that_comes_too_old_after_a_wait_is_fetched_once_more() {
    let good = Way::Gives("three", 60);
    let too_old = Way::Gives("three", -3);
    for last in [good, too_old] {
        let server = Server::always(answer("200 OK", &one_file())).await;
        let ways = [
            Way::Gives("one", 60),
            Way::Gives("two", -2),
            last,
            Way::Fails,
        ];
        let credential = Scripted::doing(&ways);
        let (keeper, _) = keeper(&credential);
        let lookup = Lookup::of_the_system(Arc::default());
        let container =
            Container::with(server.container(), Arc::clone(&keeper), lookup, since_1970).unwrap();
        let limit = TimeLimit::starting_now(None);
        let mut sender = PageSender::asking(container, WhichPage::default());
        sender.prepare(limit).await.unwrap();
        token_from(&keeper, limit).await.unwrap().was_refused();
        sender.renew(limit).await.unwrap();
        let hearing = Silence::of(RequestKind::ListFiles).hearing();
        let page = sender.send(hearing).await.unwrap();
        assert_eq!(page, Ok(page_with_one_file()));
        assert_eq!(tokens(&server), ["Bearer three"]);
        assert_eq!(credential.calls(), 3);
    }
}

/// The strategy is asked twice: how long to wait, and after the wait whether the try may go. Another request can hear of a 401 in between.
#[tokio::test]
async fn a_refused_token_counts_before_each_question_and_not_after_the_last_one() {
    let server = Server::always(answer("200 OK", &one_file())).await;
    let ways = ["one", "two", "three"].map(|text| Way::Gives(text, 60));
    let credential = Scripted::doing(&ways);
    let (keeper, _) = keeper(&credential);
    let lookup = Lookup::of_the_system(Arc::default());
    let container =
        Container::with(server.container(), Arc::clone(&keeper), lookup, since_1970).unwrap();
    let limit = TimeLimit::starting_now(None);
    let mut sender = PageSender::asking(container, WhichPage::default());
    let refuse = async || token_from(&keeper, limit).await.unwrap().was_refused();
    sender.prepare(limit).await.unwrap();
    refuse().await;
    sender.renew(limit).await.unwrap();
    assert_eq!(credential.calls(), 2);
    // From here on, the try has leave.
    refuse().await;
    let hearing = Silence::of(RequestKind::ListFiles).hearing();
    let page = sender.send(hearing).await.unwrap();
    assert_eq!(page, Ok(page_with_one_file()));
    assert_eq!(tokens(&server), ["Bearer two"]);
    assert_eq!(credential.calls(), 2);
}

/// The hub has had a token, so the strategy grants a wait of ten seconds after the credential has failed.
#[tokio::test(start_paused = true)]
async fn a_request_whose_token_comes_too_late_ends_at_once_as_at_its_limit() {
    let server = Server::always(answer("200 OK", &one_file())).await;
    let ways = [Way::Gives("old", 0), Way::Fails, Way::Gives("new", 60)];
    let credential = Scripted::doing(&ways);
    let container = container(&server, &credential);
    let limit = Duration::from_secs(5);
    let sender = PageSender::asking(container, WhichPage::default());
    let strategy = Tries::at_most(5);
    let begun = time::Instant::now();
    let mut running = request_with(Some(limit), &Arc::default(), sender, &strategy);
    let outcome = running.outcome().await;
    let Err(RequestError::Ended { end, .. }) = outcome else {
        panic!("{outcome:?}");
    };
    assert_eq!((end.reason, end.tries), (EndReason::TimeIsUp, 0));
    assert_eq!(begun.elapsed(), Duration::ZERO);
    // The strategy has not been asked about this request: its token was not there yet.
    assert_eq!(strategy.heard(), []);
    assert!(server.requests().is_empty());
}

/// What the strategy does when it hears that storage has answered.
#[derive(Debug)]
enum AtTheEnd {
    Panics,
    /// As a program that gives its request up at this moment.
    Cancels(Mutex<Option<RunningRequest<Answer>>>, Gate),
}

impl RetryStrategy for AtTheEnd {
    fn wait_before(&self, _next: &RetryContext) -> Option<Duration> {
        Some(Duration::ZERO)
    }

    fn ended(&self, _what: &RetryContext, result: TryResult) {
        assert_eq!(result, TryResult::Answered);
        match self {
            Self::Panics => panic::resume_unwind(Box::new("of the strategy")),
            Self::Cancels(running, gate) => {
                drop(running.lock().unwrap().take());
                gate.opens();
            }
        }
    }
}

/// The 401 has come, and then the request ends for another reason. The end of its limit is none of them here: an answer that has come
/// goes before it.
#[tokio::test]
async fn a_refused_token_is_dropped_whatever_ends_the_request() {
    let cancels = AtTheEnd::Cancels(Mutex::default(), Gate::default());
    for strategy in [AtTheEnd::Panics, cancels].map(Arc::new) {
        let server = Server::always(answer("401 Unauthorized", b"")).await;
        let credential = Scripted::doing(&[Way::Gives("one", 60), Way::Gives("two", 60)]);
        let container = container(&server, &credential);
        let sender = PageSender::asking(container.clone(), WhichPage::default());
        let request = Request {
            number: 1,
            kind: RequestKind::ListFiles,
            limit: None,
        };
        let mut running = start(
            request,
            Shared::of(Arc::clone(&strategy) as _),
            Arc::default(),
            sender,
        )
        .unwrap();
        match &*strategy {
            AtTheEnd::Panics => {
                let outcome = running.outcome().await;
                let is_the_panic = matches!(outcome, Err(RequestError::StrategyPanicked(_)));
                assert!(is_the_panic, "{outcome:?}");
            }
            AtTheEnd::Cancels(place, gate) => {
                *place.lock().unwrap() = Some(running);
                gate.is_open().await;
            }
        }
        page(&container).await.0.unwrap().unwrap_err();
        assert_eq!(tokens(&server), ["Bearer one", "Bearer two"]);
    }
}

/// A cancellation ends the try too. So nobody sees the 401 that comes after it, and the token still counts as good.
#[tokio::test]
async fn a_401_that_nobody_waits_for_drops_no_token() {
    let gate = Arc::new(Gate::default());
    let stops = Arc::clone(&gate);
    let server = Server::with(move |number| match number {
        0 => vec![
            Step::StopAt(Arc::clone(&stops)),
            Step::Send(answer("401 Unauthorized", b"")),
        ],
        _ => vec![Step::Send(answer("200 OK", &one_file()))],
    })
    .await;
    let credential = Scripted::doing(&[Way::Gives("one", 60), Way::Gives("two", 60)]);
    let container = container(&server, &credential);
    let strategy = Tries::at_most(1);
    let sender = PageSender::asking(container.clone(), WhichPage::default());
    let running = request(sender, &strategy);
    gate.is_reached().await;
    drop(running);
    while strategy.heard().is_empty() {
        yield_now().await;
    }
    assert_eq!(strategy.heard(), [TryResult::Abandoned]);
    gate.opens();
    assert_eq!(page(&container).await.0.unwrap(), Ok(page_with_one_file()));
    assert_eq!(tokens(&server), ["Bearer one"; 2]);
    assert_eq!(credential.calls(), 1);
}

/// The try has failed for its silence, and its answer counts for nothing. The next one can succeed with the same token.
#[tokio::test(start_paused = true)]
async fn a_401_that_comes_too_late_drops_no_token() {
    let _still = StillClock::new();
    let server = Server::always(answer("401 Unauthorized", b"")).await;
    let credential = Scripted::doing(&[Way::Gives("one", 3_600), Way::Gives("two", 60)]);
    let (keeper, _) = keeper(&credential);
    let lookup = Lookup::of_the_system(Arc::default());
    let container =
        Container::with(server.container(), Arc::clone(&keeper), lookup, since_1970).unwrap();
    let limit = TimeLimit::starting_now(None);
    let mut sender = PageSender::asking(container, WhichPage::default());
    sender.prepare(limit).await.unwrap();
    let silence = Silence::of(RequestKind::ListFiles);
    time::advance(Duration::from_secs(30)).await;
    let answer = sender.send(silence.hearing()).await.unwrap();
    // The 401 has come. It is only that the driver throws this answer away.
    assert_eq!(answer.unwrap_err().why, Unusable::Refused);
    assert_eq!(tokens(&server), ["Bearer one"]);
    assert!(silence.was_too_long());
    assert_eq!(sender.head(), None);
    let next = token_from(&keeper, limit).await.unwrap();
    assert_eq!(next.header().to_str().unwrap(), "Bearer one");
}

#[tokio::test(start_paused = true)]
async fn without_a_token_nothing_goes_out() {
    let server = Server::always(answer("200 OK", &one_file())).await;
    // None at first. And none after one that had run out: then the hub has had a token, and the strategy goes on for three tries.
    let had_one = [Way::Gives("old", 0), Way::Fails];
    for (ways, why) in [
        (&[Way::Fails][..], WhyNoToken::Failed),
        (&had_one, WhyNoToken::GivenUp),
    ] {
        let credential = Scripted::doing(ways);
        let (outcome, _) = page(&container(&server, &credential)).await;
        let Err(RequestError::Ended { end, head }) = outcome else {
            panic!("{outcome:?}");
        };
        let reason = EndReason::NoToken(why);
        assert_eq!((end.reason, end.tries), (reason, 0));
        assert!(head.is_none());
    }
    assert!(server.requests().is_empty());
}

/// The strategy is asked about the token on behalf of both requests. One of the two programs' streams passes its panic on.
#[tokio::test]
async fn a_panic_about_a_shared_token_reaches_one_of_the_requests() {
    let server = Server::always(answer("200 OK", &one_file())).await;
    let lookup = Lookup::of_the_system(Arc::default());
    let credential = Scripted::doing(&[Way::Gives("one", 60)]);
    let keeper = keeper_asking(&credential, Arc::new(Odd::Panics));
    let container = Container::with(server.container(), keeper, lookup, since_1970).unwrap();
    let ((first, _), (second, _)) = tokio::join!(page(&container), page(&container));
    // Either of them can be the one that passes it on.
    let (panic, end) = match (first, second) {
        (Err(RequestError::StrategyPanicked(panic)), Err(RequestError::Ended { end, .. }))
        | (Err(RequestError::Ended { end, .. }), Err(RequestError::StrategyPanicked(panic))) => {
            (panic, end)
        }
        other => panic!("{other:?}"),
    };
    let text = panic.into_inner().unwrap().downcast::<&str>().unwrap();
    assert_eq!(*text, "of the strategy");
    let reason = EndReason::NoToken(WhyNoToken::StrategyPanicked);
    assert_eq!((end.reason, end.tries), (reason, 0));
    assert_eq!((credential.calls(), server.requests().len()), (0, 0));
}

#[test]
fn nothing_prints_more_of_an_address_than_its_origin() {
    let container: Url = format!("https://account.example:8443/{SECRET}?sig={SECRET}#{SECRET}")
        .parse()
        .unwrap();
    let lookup = Lookup::of_the_system(Arc::default());
    let shown = format!("{:?}", Wire::new(&container, lookup, since_1970).unwrap());
    assert!(shown.contains("https://account.example:8443"), "{shown}");
    assert!(!shown.contains(SECRET), "{shown}");
}

/// The library makes each address from the container's. If it ever made another one, the token would not go there.
#[tokio::test]
async fn a_token_goes_to_the_containers_own_host_and_port_alone() {
    let server = Server::always(answer("200 OK", &one_file())).await;
    let port = server.port();
    let other = Server::always(answer("200 OK", &one_file())).await;
    let sent_to = async |container: &str, address: &str| {
        let container: Url = container.parse().unwrap();
        let lookup = Lookup::of_the_system(Arc::default());
        let wire = Wire::new(&container, lookup, since_1970).unwrap();
        let watch = Watch::telling(Silence::of(RequestKind::ListFiles).hearing());
        let credential = Scripted::doing(&[Way::Gives("one", 60)]);
        let limit = TimeLimit::starting_now(None);
        let token: Token = token_from(&keeper(&credential).0, limit).await.unwrap();
        let context = Context::new().with_value(watch.clone()).with_value(token);
        let mut request = HttpRequest::new(address.parse().unwrap(), Method::Get);
        drop(wire.send(&context, &mut request, &[]).await);
        watch.fault()
    };
    let own = format!("http://127.0.0.1:{port}/files");
    assert_eq!(sent_to(&own, &format!("{own}/a?b=c")).await, None);
    for address in [
        format!("http://127.0.0.1:{}/files", other.port()),
        format!("https://127.0.0.1:{port}/files"),
        format!("http://127.0.0.1.example:{port}/files"),
        format!("http://localhost:{port}/files"),
        format!("http://127.0.0.10:{port}/files"),
    ] {
        let fault = sent_to(&own, &address).await;
        assert_eq!(fault, Some(Fault::Final(Unusable::NoRequest)), "{address}");
    }
    // Without a port, the container's own address is the beginning of these.
    for address in [
        format!("http://127.0.0.1:{port}/files"),
        format!("http://127.0.0.1.example:{port}/files"),
        "http://127.0.0.1.example/files".to_owned(),
    ] {
        let fault = sent_to("http://127.0.0.1/files", &address).await;
        assert_eq!(fault, Some(Fault::Final(Unusable::NoRequest)), "{address}");
    }
    assert_eq!((server.requests().len(), other.requests().len()), (1, 0));
}
