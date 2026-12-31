//! The one request with which Spruit asks a hub how far a partition goes. A server on this machine answers in the hub's place, without encryption.

use std::fs;
use std::net::{Ipv4Addr, SocketAddr};
use std::path::Path;
use std::sync::{Arc, Mutex};
use std::time::Duration;

use reqwest::header::HeaderValue;
use serde_json::Value;
use tokio::runtime::Runtime;
use tokio::time;

use super::speaking_hub::{Credential, Way as Gives, date};
use crate::http_client::tests::{keeps_the_log, the_log};
use crate::live::connect::lookup::Lookup;
use crate::live::connect::tests::{Root, Seen, serves, serves_behind, soon, was_refused};
use crate::live::hub_names::HubNames;
use crate::live::hub_question::{HubQuestion, NoRange};
use crate::live::hub_tokens::HubTokens;
use crate::live::question_over_https::{Heard, QuestionClient, QuestionOverHttps, Way};
use crate::question::{MOST_BYTES, PartitionQuestion, PartitionRange, read};
use crate::retry::RetryContext;
use crate::retry::backoff::Backoff;
use crate::retry::strategy::RetryStrategy;
use crate::storage::tests::server::{
    Gate, RefusingPort, SECRET, Server, Step, answer, answer_with,
};
use crate::storage::token_keeper::TokenKeeper;

/// No name server knows it. So whoever connects to the test's server has asked the test's own lookup.
const NAMESPACE: &str = "namespace.invalid";
const TOKEN: &str = "made-up-token";

fn names_of(hub: &str, group: &str, partition: &str) -> HubNames {
    HubNames::of(NAMESPACE, None, hub, group, partition).unwrap()
}

/// The names that the lookup was asked for.
type Asked = Arc<Mutex<Vec<String>>>;

/// Each name leads to this machine.
fn lookup() -> (Lookup, Asked) {
    let asked = Asked::default();
    let names = Arc::clone(&asked);
    let lookup = Lookup::asking(move |name, port| {
        names.lock().unwrap().push(name.to_owned());
        Ok(vec![SocketAddr::from((Ipv4Addr::LOCALHOST, port))])
    });
    (lookup, asked)
}

fn way_to(port: u16, names: HubNames) -> Way {
    let client = QuestionClient::with(&names, lookup().0);
    Way::with(client, names, &format!("http://{NAMESPACE}:{port}"))
}

async fn asks(way: &Way) -> Heard {
    let mut authorization = HeaderValue::from_str(&format!("Bearer {TOKEN}")).unwrap();
    authorization.set_sensitive(true);
    way.sends(authorization).await
}

/// Asks about `h/g/0`.
async fn asks_at(server: &Server) -> Heard {
    asks(&way_to(server.port(), names_of("h", "g", "0"))).await
}

/// What Spruit makes of this answer, and what it asked with.
async fn hears(steps: Vec<Step>) -> (Heard, Vec<String>) {
    let server = Server::with(move |_| steps.clone()).await;
    // Some servers never end their answer. No test waits so long for a question that works.
    let heard = time::timeout(Duration::from_secs(60), asks_at(&server)).await;
    (heard.expect("it waits for more"), server.requests())
}

/// A sound answer about `h/g/0`, with its events 3 to 7.
fn sound() -> Vec<u8> {
    concat!(
        r#"<entry xmlns="http://www.w3.org/2005/Atom"><id>https://n/h/consumergroups/g/partitions/0</id>"#,
        r#"<content><PartitionDescription xmlns="http://schemas.microsoft.com/netservices/2010/10/servicebus/connect">"#,
        "<BeginSequenceNumber>3</BeginSequenceNumber><EndSequenceNumber>7</EndSequenceNumber>",
        "<LastEnqueuedOffset>a</LastEnqueuedOffset><LastEnqueuedTimeUtc>1970-01-01T00:00:00Z</LastEnqueuedTimeUtc>",
        "</PartitionDescription></content></entry>"
    )
    .into()
}

fn is_sound(heard: &Heard) -> bool {
    matches!(heard, Heard::Said(Ok(PartitionRange::HadEvents { oldest: 3, newest: 7, offset, .. })) if offset == "a")
}

fn no(why: NoRange) -> Heard {
    Heard::Said(Err(why))
}

#[tokio::test]
async fn the_request_has_the_names_the_token_and_nothing_of_ours() {
    let server = Server::always(answer("200 OK", &sound())).await;
    let names = names_of("Hub-1.a_b", "$Default", "0");
    // The answer is about another hub.
    let way = way_to(server.port(), names);
    assert_eq!(asks(&way).await, no(NoRange::NotValid));
    let requests = server.requests();
    let (first, lines) = requests[0].trim_end().split_once("\r\n").unwrap();
    assert_eq!(
        first,
        "GET /Hub-1.a_b/consumergroups/%24Default/partitions/0?timeout=60&api-version=2015-01 HTTP/1.1"
    );
    let mut lines: Vec<_> = lines.split("\r\n").collect();
    lines.sort_unstable();
    let host = format!("host: {NAMESPACE}:{}", server.port());
    let token = format!("authorization: Bearer {TOKEN}");
    // The HTTP client adds the first one by itself.
    assert_eq!(lines, ["accept: */*", &token, &host]);
}

/// An address takes `.` and `..` for steps, and `%2e` too. So the request would ask for something else.
#[tokio::test]
async fn a_name_of_dots_alone_sends_nothing() {
    let server = Server::always(answer("200 OK", &sound())).await;
    for dots in [".", ".."] {
        for (hub, group, partition) in [(dots, "g", "0"), ("h", dots, "0"), ("h", "g", dots)] {
            let way = way_to(server.port(), names_of(hub, group, partition));
            assert_eq!(asks(&way).await, no(NoRange::Other));
        }
    }
    assert_eq!(server.requests(), [""; 0]);
    // The control: more than dots is a name like any other.
    let way = way_to(server.port(), names_of("h", "..g", "0"));
    assert_eq!(asks(&way).await, no(NoRange::NotValid));
    assert_eq!(server.requests().len(), 1);
}

/// An address takes numbers for another way to write an IP address, and the token would go there.
#[tokio::test]
async fn a_namespace_that_is_an_address_sends_nothing() {
    let server = Server::always(answer("200 OK", &sound())).await;
    let port = server.port();
    for (host, requests) in [("127.1", 0), ("2130706433", 0), ("127.0.0.1", 1)] {
        let names = HubNames::of(host, None, "h", "g", "0").unwrap();
        let client = QuestionClient::with(&names, lookup().0);
        let way = Way::with(client, names, &format!("http://{host}:{port}"));
        assert_eq!(is_sound(&asks(&way).await), requests > 0, "{host}");
        assert_eq!(server.requests().len(), requests, "{host}");
    }
}

/// The namespace's own name stays in the request, and is what a certificate has to be for.
#[tokio::test]
async fn another_host_to_connect_to_changes_the_connection_alone() {
    let server = Server::always(answer("200 OK", &sound())).await;
    let origin = format!("http://{NAMESPACE}:{}", server.port());
    for (gateway, expected) in [
        (None, NAMESPACE),
        (Some("gateway.invalid"), "gateway.invalid"),
    ] {
        let names = HubNames::of(NAMESPACE, gateway, "h", "g", "0").unwrap();
        let (lookup, asked) = lookup();
        let way = Way::with(QuestionClient::with(&names, lookup), names, &origin);
        assert!(is_sound(&asks(&way).await));
        assert_eq!(*asked.lock().unwrap(), [expected]);
    }
    let host = format!("\r\nhost: {NAMESPACE}:");
    assert!(server.requests().iter().all(|head| head.contains(&host)));
}

#[tokio::test]
async fn each_question_has_a_connection_of_its_own() {
    let server = Server::always(answer("200 OK", &sound())).await;
    let way = way_to(server.port(), names_of("h", "g", "0"));
    for _ in 0..3 {
        assert!(is_sound(&asks(&way).await));
    }
    assert_eq!(server.connections(), [0, 1, 2]);
}

/// A real answer has a status and headers. The shared cases have the bodies.
#[tokio::test]
async fn each_shared_answer_comes_over_the_connection_as_it_is() {
    let path =
        Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/hub-answers/range.json");
    let cases: Value = serde_json::from_slice(&fs::read(path).unwrap()).unwrap();
    let mut played = 0;
    for case in cases.as_array().unwrap() {
        let of = |key: &str| case["asked"][key].as_str().unwrap();
        let (hub, group, partition) = (of("hub"), of("group"), of("partition"));
        // Some cases ask with a name that no setting takes.
        let Ok(names) = HubNames::of(NAMESPACE, None, hub, group, partition) else {
            continue;
        };
        let body = case["body"].as_str().unwrap().as_bytes();
        let server = Server::always(answer("200 OK", body)).await;
        let heard = asks(&way_to(server.port(), names)).await;
        let question = PartitionQuestion {
            hub,
            group,
            partition,
        };
        let expected = read(body, &question).map_err(|_| NoRange::NotValid);
        assert_eq!(heard, Heard::Said(expected), "{}", case["name"]);
        played += 1;
    }
    assert!(played >= 100, "{played}");
}

/// The body never comes whole, and nobody waits for it.
#[tokio::test]
async fn each_status_has_its_meaning() {
    for (status, expected) in [
        (401, Heard::TokenRefused),
        (403, no(NoRange::RightRefused)),
        (404, no(NoRange::NotFound)),
        (429, no(NoRange::TooBusy)),
        (503, no(NoRange::TooBusy)),
        (500, no(NoRange::FaultOfTheHub)),
        (201, no(NoRange::Other)),
        (204, no(NoRange::Other)),
        (301, no(NoRange::Other)),
        (307, no(NoRange::Other)),
        (400, no(NoRange::Other)),
        (410, no(NoRange::Other)),
        (502, no(NoRange::Other)),
        (504, no(NoRange::Other)),
    ] {
        let whole = answer_with(
            "Location: /elsewhere\r\nRetry-After: 0\r\n",
            &format!("{status} {SECRET}"),
            &sound(),
        );
        let cut = whole.len() - 1;
        let steps = vec![
            Step::Send(whole[..cut].to_vec()),
            Step::StopAt(Arc::new(Gate::default())),
        ];
        let (heard, requests) = hears(steps).await;
        assert_eq!((heard, requests.len()), (expected, 1), "{status}");
    }
}

#[tokio::test]
async fn an_answer_that_is_not_whole_is_broken_off() {
    let whole = answer("200 OK", &sound());
    for cut in [0, 5, whole.len() - sound().len(), whole.len() - 1] {
        let (heard, requests) = hears(vec![Step::Send(whole[..cut].to_vec()), Step::Close]).await;
        assert_eq!(
            (heard, requests.len()),
            (no(NoRange::BrokenOff), 1),
            "{cut}"
        );
    }
    let no_http = Step::Send(format!("no HTTP {SECRET}\r\n\r\n").into_bytes());
    let (heard, requests) = hears(vec![no_http, Step::Close]).await;
    assert_eq!((heard, requests.len()), (no(NoRange::BrokenOff), 1));
}

#[tokio::test]
async fn an_answer_with_no_length_ends_with_its_connection() {
    let headers = b"HTTP/1.1 200 OK\r\n\r\n";
    let body = sound();
    for (cut, expected) in [
        (body.len(), None),
        (body.len() - 1, Some(NoRange::NotValid)),
    ] {
        let bytes = [headers, &body[..cut]].concat();
        let (heard, _) = hears(vec![Step::Send(bytes), Step::Close]).await;
        match expected {
            None => assert!(is_sound(&heard)),
            Some(why) => assert_eq!(heard, no(why)),
        }
    }
}

/// The length that the answer names decides nothing: the first piece above the bound ends the question, while the answer still goes on.
#[tokio::test]
async fn an_answer_can_have_64_kib_and_no_more() {
    let mut longest = sound();
    longest.resize(MOST_BYTES, b' ');
    let (heard, _) = hears(vec![Step::Send(answer("200 OK", &longest))]).await;
    assert!(is_sound(&heard));
    longest.push(b' ');
    for headers in ["", "Content-Length: 9000000000\r\n"] {
        let head = format!("HTTP/1.1 200 OK\r\n{headers}\r\n").into_bytes();
        let steps = vec![
            Step::Send([head, longest.clone()].concat()),
            Step::StopAt(Arc::new(Gate::default())),
        ];
        assert_eq!(hears(steps).await.0, no(NoRange::NotValid));
    }
}

/// The program can have switched that on for the HTTP client. The tests have it on.
#[tokio::test]
async fn nothing_is_unpacked() {
    let packed = miniz_oxide::deflate::compress_to_vec_zlib(&sound(), 6);
    let steps = answer_with("Content-Encoding: deflate\r\n", "200 OK", &packed);
    assert_eq!(
        hears(vec![Step::Send(steps)]).await.0,
        no(NoRange::NotValid)
    );
}

#[tokio::test]
async fn without_a_connection_there_is_no_answer() {
    let refusing = RefusingPort::new().await;
    let way = way_to(refusing.port, names_of("h", "g", "0"));
    assert_eq!(asks(&way).await, no(NoRange::NoConnection));
    let origin = format!("http://{NAMESPACE}:{}", refusing.port);
    let nowhere = Lookup::asking(|_, _| Ok(Vec::new()));
    let names = names_of("h", "g", "0");
    let way = Way::with(QuestionClient::with(&names, nowhere), names, &origin);
    assert_eq!(asks(&way).await, no(NoRange::NoConnection));
}

/// The question goes with its connection.
#[tokio::test]
async fn a_question_that_is_dropped_closes_its_connection() {
    let gates: [Arc<Gate>; 2] = Default::default();
    let steps = vec![
        Step::StopAt(Arc::clone(&gates[0])),
        Step::UntilClosed(Arc::clone(&gates[1])),
    ];
    let server = Server::with(move |_| steps.clone()).await;
    let way = way_to(server.port(), names_of("h", "g", "0"));
    let mut question = Box::pin(asks(&way));
    tokio::select! {
        biased;
        () = gates[0].is_reached() => {}
        _ = &mut question => panic!("the question ended by itself"),
    }
    drop(question);
    gates[0].opens();
    gates[1].is_open().await;
}

/// Asks about `h/g/0`, with tokens of this credential.
fn question_at(server: &Server, credential: Arc<Credential>) -> QuestionOverHttps {
    question_by(server, credential, Arc::<Backoff>::default())
}

fn question_by(
    server: &Server,
    credential: Arc<Credential>,
    strategy: Arc<dyn RetryStrategy>,
) -> QuestionOverHttps {
    let tokens = TokenKeeper::for_a_hub(credential, strategy, Arc::default(), date);
    let way = way_to(server.port(), names_of("h", "g", "0"));
    QuestionOverHttps::new(Arc::new(way), Arc::new(tokens))
}

/// The tokens that came, in order.
fn tokens_at(server: &Server) -> Vec<String> {
    let of = |head: &String| {
        let (_, token) = head.split_once("authorization: Bearer ").unwrap();
        token.split("\r\n").next().unwrap().to_owned()
    };
    server.requests().iter().map(of).collect()
}

/// One token serves all questions until it runs out, also in its last five minutes. Then the next question fetches one, and nobody does before.
#[tokio::test]
async fn a_token_is_fetched_only_if_a_question_has_no_good_one() {
    let server = Server::always(answer("200 OK", &sound())).await;
    let credential = Credential::doing(&[Gives::GivesFor(3_600)]);
    let question = question_at(&server, Arc::clone(&credential));
    assert!(credential.calls().is_empty());
    let clone = question.clone();
    for question in [&question, &clone] {
        assert!(question.asks().await.is_ok());
    }
    assert_eq!(tokens_at(&server), ["made-up-token-1"; 2]);
    let calls = credential.calls();
    assert_eq!(calls.len(), 1);
    assert_eq!(calls[0].0, "https://eventhubs.azure.net/.default");
    // With 200 seconds left, a request to storage would fetch the next one already.
    for (seconds, token, fetched) in [(3_400, "made-up-token-1", 1), (201, "made-up-token-2", 2)] {
        time::pause();
        time::advance(Duration::from_secs(seconds)).await;
        time::resume();
        assert_eq!(credential.calls().len(), 1);
        assert!(question.asks().await.is_ok());
        assert_eq!(tokens_at(&server).last().unwrap(), token);
        assert_eq!(credential.calls().len(), fetched);
    }
}

/// It has five seconds left, and the answer takes ten. The hub has taken it by then.
#[tokio::test]
async fn a_token_can_run_out_while_its_question_is_under_way() {
    let gate = Arc::new(Gate::default());
    let steps = vec![
        Step::StopAt(Arc::clone(&gate)),
        Step::Send(answer("200 OK", &sound())),
    ];
    let server = Server::with(move |_| steps.clone()).await;
    let credential = Credential::doing(&[Gives::GivesFor(5)]);
    let question = question_at(&server, Arc::clone(&credential));
    for calls in [1, 2] {
        let asked = question.asks();
        gate.is_reached().await;
        time::pause();
        time::advance(Duration::from_secs(10)).await;
        time::resume();
        gate.opens();
        assert!(asked.await.is_ok());
        assert_eq!(credential.calls().len(), calls);
    }
    assert_eq!(tokens_at(&server), ["made-up-token-1", "made-up-token-2"]);
}

/// Nothing is asked twice within one question. The next one goes out with another token.
#[tokio::test]
async fn a_refused_token_ends_the_question_and_goes_out_no_more() {
    let server = Server::with(|number| {
        let status = if number == 0 { "401 No" } else { "200 OK" };
        vec![Step::Send(answer(status, &sound()))]
    })
    .await;
    let credential = Credential::doing(&[Gives::GivesFor(3_600)]);
    let question = question_at(&server, Arc::clone(&credential));
    assert_eq!(question.asks().await, Err(NoRange::RightRefused));
    assert_eq!(server.requests().len(), 1);
    assert!(question.asks().await.is_ok());
    assert_eq!(tokens_at(&server), ["made-up-token-1", "made-up-token-2"]);
}

/// The two have the credential in common, and nothing else.
#[tokio::test]
async fn a_refused_question_leaves_the_token_of_the_receivers_as_it_is() {
    let server = Server::always(answer("401 No", b"")).await;
    let credential = Credential::doing(&[Gives::GivesFor(3_600)]);
    let receivers = HubTokens::new(Arc::<Credential>::clone(&credential), date);
    let before = receivers.for_an_opening(&[]).await.unwrap().token;
    let question = question_at(&server, Arc::clone(&credential));
    for _ in 0..2 {
        assert_eq!(question.asks().await, Err(NoRange::RightRefused));
    }
    assert_eq!(credential.calls().len(), 3);
    let after = receivers.for_an_opening(&[]).await.unwrap();
    assert!(!after.is_fresh && after.token.is(&before));
    assert_eq!(credential.calls().len(), 3);
}

#[tokio::test]
async fn without_a_token_no_request_goes_out() {
    let server = Server::always(answer("200 OK", &sound())).await;
    let question = question_at(&server, Credential::doing(&[Gives::Fails]));
    assert_eq!(question.asks().await, Err(NoRange::NoToken));
    assert_eq!(server.requests(), [""; 0]);
}

#[derive(Debug)]
struct Panics;

impl RetryStrategy for Panics {
    fn wait_before(&self, _: &RetryContext) -> Option<Duration> {
        panic!("{SECRET}")
    }
}

#[tokio::test]
async fn a_strategy_that_panics_ends_the_question() {
    let server = Server::always(answer("200 OK", &sound())).await;
    let credential = Credential::doing(&[Gives::GivesFor(3_600)]);
    let question = question_by(&server, Arc::clone(&credential), Arc::new(Panics));
    let Err(NoRange::StrategyPanicked(panic)) = question.asks().await else {
        panic!("another end");
    };
    let words = panic.take().unwrap().into_inner().unwrap();
    assert_eq!(words.downcast_ref::<String>().unwrap(), SECRET);
    assert!(credential.calls().is_empty());
    assert_eq!(server.requests(), [""; 0]);
}

/// It goes on by itself, and its answer waits.
#[tokio::test]
async fn a_question_begins_with_the_call() {
    let gate = Arc::new(Gate::default());
    let steps = vec![
        Step::Send(answer("200 OK", &sound())),
        Step::StopAt(Arc::clone(&gate)),
    ];
    let server = Server::with(move |_| steps.clone()).await;
    let question = question_at(&server, Credential::doing(&[Gives::GivesFor(3_600)]));
    let asked = question.asks();
    // Nobody has polled it, and the server has sent its answer.
    gate.is_reached().await;
    assert!(asked.await.is_ok());
}

/// Also where no runtime is running any more.
#[tokio::test]
async fn a_question_that_nobody_wants_any_more_closes_its_connection() {
    let gates: [Arc<Gate>; 2] = Default::default();
    let steps = vec![
        Step::StopAt(Arc::clone(&gates[0])),
        Step::UntilClosed(Arc::clone(&gates[1])),
    ];
    let server = Server::with(move |_| steps.clone()).await;
    let question = question_at(&server, Credential::doing(&[Gives::GivesFor(3_600)]));
    let asked = question.asks();
    gates[0].is_reached().await;
    std::thread::spawn(move || drop(asked)).join().unwrap();
    gates[0].opens();
    gates[1].is_open().await;
}

/// Whoever asks has a limit, and the wait for the token is in it.
#[tokio::test]
async fn a_question_that_waits_for_the_credential_leaves_nothing_behind() {
    let server = Server::always(answer("200 OK", &sound())).await;
    let credential = Credential::doing(&[Gives::IsSilent]);
    let question = question_at(&server, Arc::clone(&credential));
    let asked = question.asks();
    while credential.calls().is_empty() {
        tokio::task::yield_now().await;
    }
    drop((asked, question));
    // Whoever still asked would hold the credential.
    while Arc::strong_count(&credential) > 1 {
        tokio::task::yield_now().await;
    }
    assert_eq!(server.requests(), [""; 0]);
}

#[test]
fn the_end_of_the_runtime_ends_a_question() {
    let runtime = Runtime::new().unwrap();
    let question = runtime.block_on(async {
        let server = Server::always(answer("200 OK", &sound())).await;
        question_at(&server, Credential::doing(&[Gives::IsSilent]))
    });
    let asked = {
        let _inside = runtime.enter();
        question.asks()
    };
    drop(runtime);
    let elsewhere = Runtime::new().unwrap();
    assert_eq!(elsewhere.block_on(asked), Err(NoRange::Other));
}

/// Asks a server with a certificate for `name` that a root of the test has signed.
async fn asks_with_a_certificate_for(name: &str, gateway: Option<&str>) -> (Heard, Seen) {
    let root = Root::new();
    // A client that hears something before it has asked sends no request any more.
    let (address, seen) = serves_behind(root.server(name, -1, 48), b"\r\n\r\n").await;
    let heard = soon("an answer", asks_over_tls(address, gateway, Some(&root))).await;
    (heard, soon("the server", seen).await.unwrap())
}

async fn asks_over_tls(address: SocketAddr, gateway: Option<&str>, root: Option<&Root>) -> Heard {
    let names = HubNames::of(NAMESPACE, gateway, "h", "g", "0").unwrap();
    let client = QuestionClient::made(&names, lookup().0, |client| match root {
        None => client,
        Some(root) => {
            let root = reqwest::Certificate::from_der(root.certificate.der()).unwrap();
            client.tls_certs_merge([root])
        }
    });
    let origin = format!("https://{NAMESPACE}:{}", address.port());
    asks(&Way::with(client, names, &origin)).await
}

/// The control for the next test: the request comes, and the certificate is for the namespace's name wherever the connection goes.
#[tokio::test(flavor = "multi_thread")]
async fn the_request_goes_to_whoever_has_the_namespaces_certificate() {
    for gateway in [None, Some("gateway.invalid")] {
        let (heard, seen) = asks_with_a_certificate_for(NAMESPACE, gateway).await;
        // The server says something that is no HTTP.
        assert_eq!(heard, no(NoRange::BrokenOff));
        let Seen::Secured { asked_for, bytes } = seen else {
            panic!("the handshake failed, or there was none");
        };
        assert_eq!(asked_for, NAMESPACE);
        assert!(bytes.starts_with(b"GET /h/consumergroups/g/partitions/0?"));
        assert!(bytes.ends_with(b"\r\n\r\n"), "the request came in part");
    }
}

#[tokio::test(flavor = "multi_thread")]
async fn nothing_goes_to_a_server_with_a_false_certificate() {
    let (root, stranger) = (Root::new(), Root::new());
    for (case, acceptor, gateway) in [
        (
            "one that nobody trusts",
            stranger.server(NAMESPACE, -1, 48),
            None,
        ),
        (
            "one that has run out",
            root.server(NAMESPACE, -48, -1),
            None,
        ),
        (
            "one for the gateway's own name",
            root.server("gateway.invalid", -1, 48),
            Some("gateway.invalid"),
        ),
    ] {
        let (address, seen) = serves(acceptor).await;
        let heard = asks_over_tls(address, gateway, Some(&root)).await;
        assert_eq!(heard, no(NoRange::NoConnection), "{case}");
        was_refused(seen, case).await;
    }
}

/// The control switches on what makes the client write down all bytes of a connection. Spruit never does.
#[tokio::test]
async fn the_clients_log_has_no_token_and_no_text_of_the_hubs() {
    keeps_the_log();
    for (is_verbose, token, marker) in [
        (false, "made-up-token-quiet", "marker-of-the-quiet-hub"),
        (true, "made-up-token-loud", "marker-of-the-loud-hub"),
    ] {
        let mut body = sound();
        body.extend(format!("<!--{marker}-->").into_bytes());
        for status in ["200 OK", "500 No"] {
            let server = Server::always(answer(status, &body)).await;
            let names = names_of("h", "g", "0");
            let client = QuestionClient::made(&names, lookup().0, |client| {
                if is_verbose {
                    client.connection_verbose(true)
                } else {
                    client
                }
            });
            let way = Way::with(
                client,
                names,
                &format!("http://{NAMESPACE}:{}", server.port()),
            );
            way.sends(HeaderValue::from_str(token).unwrap()).await;
            assert!(server.requests()[0].contains(token));
        }
        let written = the_log();
        assert!(written.contains(NAMESPACE), "nothing was caught");
        assert_eq!(written.contains(token), is_verbose, "the token");
        assert_eq!(written.contains(marker), is_verbose, "the hub's text");
    }
}

/// It stands around a question, and every question goes through it (decision 0118).
struct Layer<Q> {
    below: Q,
    refuses: bool,
    loses_the_answer: bool,
}

impl<Q: HubQuestion> HubQuestion for Layer<Q> {
    fn asks(&self) -> impl Future<Output = Result<PartitionRange, NoRange>> + Send + 'static {
        let below = (!self.refuses).then(|| self.below.asks());
        let loses_the_answer = self.loses_the_answer;
        async move {
            let Some(below) = below else {
                return Err(NoRange::TooBusy);
            };
            let answer = below.await;
            if loses_the_answer {
                return Err(NoRange::BrokenOff);
            }
            answer
        }
    }
}

#[tokio::test]
async fn faults_can_stand_around_the_real_question() {
    for (refuses, loses_the_answer, expected, requests) in [
        (false, false, None, 1),
        (true, false, Some(NoRange::TooBusy), 0),
        (false, true, Some(NoRange::BrokenOff), 1),
    ] {
        let server = Server::always(answer("200 OK", &sound())).await;
        let below = question_at(&server, Credential::doing(&[Gives::GivesFor(3_600)]));
        let layer = Layer {
            below,
            refuses,
            loses_the_answer,
        };
        assert_eq!(layer.asks().await.err(), expected);
        assert_eq!(server.requests().len(), requests);
    }
}
