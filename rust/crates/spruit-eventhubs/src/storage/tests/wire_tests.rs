//! What the HTTP client does and does not do. Each request is counted at the server, and not where it is sent.

use std::env;
use std::process::{Command, Stdio};
use std::sync::Arc;
use std::time::Duration;

use azure_core::credentials::AccessToken;
use azure_core::http::policies::Policy;
use azure_core::http::{Context, Method, Request};
use azure_core::time::OffsetDateTime;
use miniz_oxide::deflate::compress_to_vec_zlib;
use tokio::task::yield_now;
use tokio::time::advance;

use super::asking::{
    StillClock, Tries, ask, last_failure, page_with_one_file, request, sender, why_not,
};
use super::entry_tests::properties;
use super::server::{
    Gate, RefusingPort, SECRET, Server, Step, answer, answer_with, container_at, entry, one_file,
    page,
};
use super::shown::{hears_now, shown};
use super::token_keeper_tests::keeper_with_the_secret;
use crate::date_clock::since_1970;
use crate::retry::silence::Silence;
use crate::retry::{RequestKind, RetryFailure, TryResult};
use crate::setting::SettingFault;
use crate::storage::Unusable;
use crate::storage::container::{Container, NoContainer};
use crate::storage::list_page::WhichPage;
use crate::storage::lookup::Lookup;
use crate::storage::page_bounds::{MOST_BYTES, MOST_ENTRIES};
use crate::storage::token::Token;
use crate::storage::wire::{Fault, Watch, Wire, why};

#[tokio::test]
async fn a_kept_connection_that_closes_without_an_answer_brings_one_request() {
    // The first request opens the connection, the second one gets nothing on it.
    let server = Server::with(|number| match number {
        0 => vec![Step::Send(answer("200 OK", &one_file()))],
        _ => vec![Step::Close],
    })
    .await;
    let asking = sender(server.container(), WhichPage::default());
    let container = asking.container.clone();
    let first = request(asking, &Tries::at_most(1)).outcome().await;
    assert_eq!(first.unwrap(), Ok(page_with_one_file()));

    let mut asking = sender(server.container(), WhichPage::default());
    asking.container = container;
    let second = request(asking, &Tries::at_most(1)).outcome().await;
    assert_eq!(last_failure(&second), Some(RetryFailure::BrokenOff));
    // Both came on the same connection, and none came after them.
    assert_eq!(server.connections(), [0, 0]);
}

#[tokio::test(start_paused = true)]
async fn a_request_that_is_dropped_in_the_middle_of_its_answer_leaves_nothing_behind() {
    let still = StillClock::new();
    let gates: [Arc<Gate>; 2] = Default::default();
    let closed = Arc::new(Gate::default());
    let steps = {
        let whole = answer("200 OK", &one_file());
        let body = whole.len() - one_file().len();
        vec![
            Step::StopAt(Arc::clone(&gates[0])),
            Step::Send(whole[..body].to_vec()),
            Step::StopAt(Arc::clone(&gates[1])),
            Step::Send(whole[body..whole.len() - 9].to_vec()),
            Step::UntilClosed(Arc::clone(&closed)),
        ]
    };
    let server = Server::with(move |number| match number {
        0 => steps.clone(),
        _ => vec![Step::Send(answer("200 OK", &one_file()))],
    })
    .await;
    let asking = sender(server.container(), WhichPage::default());
    // The connection has to close although others still use the container.
    let container = asking.container.clone();
    let strategy = Tries::at_most(5);
    let (running, hearing) = shown(asking, &strategy);
    // The headers have come, and then some of the body.
    for gate in &gates {
        gate.is_reached().await;
        advance(Duration::from_secs(1)).await;
        gate.opens();
        hears_now(&hearing, &still).await;
    }
    drop(running);
    closed.is_open().await;
    // The task is gone when nobody else holds the strategy.
    while Arc::strong_count(&strategy) > 1 {
        assert!(still.is_still());
        yield_now().await;
    }
    assert_eq!(strategy.heard(), [TryResult::Abandoned]);

    let mut asking = sender(server.container(), WhichPage::default());
    asking.container = container;
    let next = request(asking, &Tries::at_most(1)).outcome().await;
    assert_eq!(next.unwrap(), Ok(page_with_one_file()));
    assert_eq!(server.connections(), [0, 1]);
}

#[tokio::test]
async fn spruits_strategy_alone_sends_a_request_again() {
    let server = Server::with(|_| vec![Step::Close]).await;
    let strategy = Tries::at_most(3);
    let sender = sender(server.container(), WhichPage::default());
    let outcome = request(sender, &strategy).outcome().await;
    assert_eq!(last_failure(&outcome), Some(RetryFailure::BrokenOff));
    assert_eq!(server.requests().len(), 3);
    assert_eq!(strategy.heard(), [TryResult::Failed; 3]);
}

#[tokio::test]
async fn an_answer_that_breaks_off_is_tried_again() {
    let whole = answer("200 OK", &one_file());
    let chunked = b"HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n5\r\n<a/>\n\r\n".to_vec();
    let page = one_file();
    let head = format!(
        "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n{:x}\r\n",
        page.len()
    );
    let headers_behind = |bytes| format!("\r\n0\r\nx-late: {}\r\n\r\n", "a".repeat(bytes));
    let too_many_headers_behind =
        [head.as_bytes(), &page, headers_behind(70 * 1024).as_bytes()].concat();
    for broken in [
        too_many_headers_behind,
        whole[..whole.len() - 1].to_vec(),
        whole[..20].to_vec(),
        chunked,
        b"no HTTP at all\r\n\r\n".to_vec(),
    ] {
        let server = Server::with(move |number| match number {
            0 => vec![Step::Send(broken.clone()), Step::Close],
            _ => vec![Step::Send(answer("200 OK", &one_file()))],
        })
        .await;
        let strategy = Tries::at_most(2);
        let sender = sender(server.container(), WhichPage::default());
        let outcome = request(sender, &strategy).outcome().await;
        assert_eq!(outcome.unwrap(), Ok(page_with_one_file()));
        assert_eq!(server.requests().len(), 2);
        assert_eq!(strategy.heard(), [TryResult::Failed, TryResult::Answered]);
        assert_eq!(
            strategy.failures_before(),
            [None, Some(RetryFailure::BrokenOff)]
        );
    }
}

#[tokio::test]
async fn a_refused_connection_is_tried_again() {
    let refusing = RefusingPort::new().await;
    let strategy = Tries::at_most(2);
    let sender = sender(container_at(refusing.port), WhichPage::default());
    let outcome = request(sender, &strategy).outcome().await;
    assert_eq!(last_failure(&outcome), Some(RetryFailure::NoConnection));
    assert_eq!(strategy.heard(), [TryResult::Failed; 2]);
}

#[tokio::test]
async fn any_other_status_ends_the_request_and_its_text_is_not_waited_for() {
    // The body never comes whole. 203 is a success too, but no listing of storage's.
    for (status, why) in [
        (203, Unusable::Unexpected),
        (206, Unusable::Unexpected),
        (403, Unusable::Refused),
        (404, Unusable::Refused),
        (501, Unusable::Refused),
    ] {
        let gate = Arc::new(Gate::default());
        let at = Arc::clone(&gate);
        let server = Server::with(move |_| {
            let head = format!(
                "HTTP/1.1 {status} {SECRET}\r\nx-ms-error-code: {SECRET}\r\nContent-Length: 100\r\n\r\n{SECRET}"
            );
            // Nothing opens the gate.
            vec![Step::Send(head.into_bytes()), Step::StopAt(Arc::clone(&at))]
        })
        .await;
        let outcome = ask(server.container()).await;
        assert_eq!(why_not(outcome), why, "{status}");
        assert_eq!(server.requests().len(), 1);
    }
}

#[tokio::test]
async fn a_redirect_is_not_followed() {
    let elsewhere = Server::always(answer("200 OK", &one_file())).await;
    let to = format!("Location: {}\r\n", elsewhere.container());
    let server = Server::always(answer_with(&to, "307 Temporary Redirect", b"")).await;
    let outcome = ask(server.container()).await;
    assert_eq!(why_not(outcome), Unusable::Refused);
    assert_eq!(server.requests().len(), 1);
    assert_eq!(elsewhere.requests().len(), 0);
}

/// The tests turn unpacking on for the HTTP client, as another dependency of the program could.
#[tokio::test]
async fn a_packed_answer_is_not_unpacked() {
    let packed = compress_to_vec_zlib(&one_file(), 6);
    let packed = answer_with("Content-Encoding: deflate\r\n", "200 OK", &packed);
    let server = Server::always(packed).await;
    let outcome = ask(server.container()).await;
    assert_eq!(why_not(outcome), Unusable::Unexpected);

    // A control: the HTTP client's own default unpacks it.
    let client = reqwest::Client::builder().no_proxy().build().unwrap();
    let answer = client.get(server.container()).send().await.unwrap();
    assert_eq!(answer.bytes().await.unwrap(), one_file());
}

#[tokio::test]
async fn a_page_that_is_too_long_ends_the_request_while_it_comes() {
    // Its length is not announced, and it never ends.
    let gate = Arc::new(Gate::default());
    let server = Server::with(move |_| {
        let head = b"HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n".to_vec();
        let mut chunk = format!("{:x}\r\n", MOST_BYTES + 1).into_bytes();
        chunk.resize(chunk.len() + MOST_BYTES + 1, b' ');
        vec![
            Step::Send(head),
            Step::Send(chunk),
            Step::StopAt(Arc::clone(&gate)),
        ]
    })
    .await;
    let outcome = ask(server.container()).await;
    assert_eq!(why_not(outcome), Unusable::TooLarge);
}

#[tokio::test]
async fn a_page_with_too_many_entries_ends_the_request() {
    let entries = entry("a", "").repeat(MOST_ENTRIES + 1);
    let server = Server::always(answer("200 OK", &page(&entries, ""))).await;
    let outcome = ask(server.container()).await;
    assert_eq!(why_not(outcome), Unusable::TooLarge);
}

#[tokio::test]
async fn a_page_may_have_all_its_bytes() {
    let mut page = one_file();
    page.resize(MOST_BYTES, b' ');
    let server = Server::always(answer("200 OK", &page)).await;
    let outcome = ask(server.container()).await;
    assert_eq!(outcome.unwrap(), Ok(page_with_one_file()));
}

/// Spruit reads a page as XML, whatever the library asks for. The question about an entry gets no body, so it keeps what the library says.
#[tokio::test]
async fn a_listing_asks_for_xml_and_a_question_keeps_its_header() {
    for (method, asked, expected) in [
        (Method::Get, Some("application/another"), "application/xml"),
        (Method::Get, None, "application/xml"),
        (
            Method::Head,
            Some("application/another"),
            "application/another",
        ),
    ] {
        let said = if method == Method::Head {
            properties("200 OK", "")
        } else {
            answer("200 OK", &one_file())
        };
        let server = Server::always(said).await;
        let lookup = Lookup::of_the_system(Arc::default());
        let wire = Wire::new(&server.container(), lookup, since_1970).unwrap();
        let token = AccessToken::new("made up", OffsetDateTime::now_utc());
        let watch = Watch::telling(Silence::of(RequestKind::ListFiles).hearing());
        let context = Context::new()
            .with_value(watch)
            .with_value(Token::of(&token).unwrap());
        let mut request = Request::new(server.container(), method);
        if let Some(asked) = asked {
            request.insert_header("accept", asked);
        }
        wire.send(&context, &mut request, &[]).await.unwrap();
        let requests = server.requests();
        let accepted: Vec<_> = requests[0]
            .lines()
            .filter_map(|line| line.split_once(": "))
            .filter(|(name, _)| name.eq_ignore_ascii_case("accept"))
            .map(|(_, value)| value)
            .collect();
        assert_eq!(accepted, [expected], "{method:?} {asked:?}");
    }
}

#[test]
fn a_request_that_cannot_be_written_is_not_tried_again() {
    let request = reqwest::Client::new().get("http://127.0.0.1/");
    let error = request.header("no\nname", "").build().unwrap_err();
    assert_eq!(why(&error), Fault::Final(Unusable::NoRequest));
}

#[test]
fn only_an_encrypted_address_without_a_secret_gets_a_container() {
    let container = |address: &str| {
        let keeper = keeper_with_the_secret(Arc::default());
        Container::at(address, keeper).err()
    };
    assert_eq!(container("https://127.0.0.1/files"), None);
    for (refused, fault) in [
        ("http://127.0.0.1/files", SettingFault::Scheme),
        ("ftp://127.0.0.1/files", SettingFault::Scheme),
        ("https://user@127.0.0.1/files", SettingFault::Host),
        ("https://:password@127.0.0.1/files", SettingFault::Host),
        ("https://127.0.0.1/files?sig=secret", SettingFault::Path),
        ("https://127.0.0.1/files?", SettingFault::Path),
        ("https://127.0.0.1/files#part", SettingFault::Path),
    ] {
        let expected = NoContainer::Address(fault);
        assert_eq!(container(refused), Some(expected), "{refused}");
    }
}

/// Set in the environment of the process that the test below starts.
const CHILD: &str = "SPRUIT_TEST_PORT";

/// A program's environment can name a proxy. Spruit does not use it, since nothing says yet that it should.
///
/// No thread may change the environment while others run, so the test starts itself again with another one.
#[tokio::test]
async fn a_proxy_in_the_environment_is_not_used() {
    if let Ok(port) = env::var(CHILD) {
        let outcome = ask(container_at(port.parse().unwrap())).await;
        assert_eq!(outcome.unwrap(), Ok(page_with_one_file()));
        // A control: the HTTP client's own default uses it.
        let through_proxy = reqwest::get(container_at(port.parse().unwrap())).await;
        assert_eq!(through_proxy.unwrap().status(), 418);
        return;
    }
    let server = Server::always(answer("200 OK", &one_file())).await;
    let proxy = Server::always(answer("418 I am a teapot", b"")).await;
    let mut child = Command::new(env::current_exe().unwrap());
    child
        .args([
            "--exact",
            "storage::tests::wire_tests::a_proxy_in_the_environment_is_not_used",
        ])
        .env(CHILD, server.port().to_string());
    // Nothing of the environment that the tests themselves run in.
    for name in ["all_proxy", "http_proxy", "https_proxy", "no_proxy"] {
        child.env_remove(name).env_remove(name.to_uppercase());
    }
    child.env("http_proxy", format!("http://127.0.0.1:{}", proxy.port()));
    let child = child.stdout(Stdio::piped()).spawn().unwrap();
    // Neither server runs before the next `await`.
    for server in [&server, &proxy] {
        server.answers_too(child.id());
    }
    let done = tokio::task::spawn_blocking(move || child.wait_with_output())
        .await
        .unwrap()
        .unwrap();
    let said = String::from_utf8_lossy(&done.stdout);
    assert!(done.status.success() && said.contains("1 passed"), "{said}");
    assert_eq!((server.requests().len(), proxy.requests().len()), (1, 1));
}

#[tokio::test]
async fn nothing_that_the_server_wrote_comes_out_with_a_failure() {
    let secret = SECRET.as_bytes();
    let mut broken = answer("200 OK", secret);
    broken.pop();
    let no_xml = format!("<{SECRET}></a>");
    for (bytes, expected) in [
        (answer("200 OK", secret), Ok(Unusable::Unexpected)),
        (
            answer("200 OK", no_xml.as_bytes()),
            Ok(Unusable::Unexpected),
        ),
        (
            answer(&format!("404 {SECRET}"), secret),
            Ok(Unusable::Refused),
        ),
        (broken, Err(RetryFailure::BrokenOff)),
        (secret.to_vec(), Err(RetryFailure::BrokenOff)),
    ] {
        let server = Server::with(move |_| vec![Step::Send(bytes.clone()), Step::Close]).await;
        let outcome = ask(server.container()).await;
        let shown = format!("{outcome:?}");
        assert!(!shown.contains(SECRET), "{shown}");
        match expected {
            Ok(no_page) => assert_eq!(why_not(outcome), no_page),
            Err(why) => assert_eq!(last_failure(&outcome), Some(why)),
        }
    }
}
