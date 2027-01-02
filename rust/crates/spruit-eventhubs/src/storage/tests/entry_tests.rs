//! Requests about one entry: its address, and whether it is a file or a folder.

use std::path::Path;
use std::sync::Arc;
use std::time::Duration;

use serde_json::Value;
use tokio::time;

use super::asking::{StillClock, Tries, container_of, last_failure, question};
use super::server::{Gate, SECRET, Server, Step};
use super::shown::shown_question;
use crate::canonical_form::json_of;
use crate::retry::run::RequestError;
use crate::retry::{RetryFailure, TryResult};
use crate::storage::Unusable;
use crate::storage::answer_error::AnswerError;
use crate::storage::answer_head::StorageCode;
use crate::storage::container::KindSender;
use crate::storage::entry_address::EntryAddress;
use crate::storage::entry_kind::EntryKind;

/// An answer to a question for properties. It names the length of the entry, and has no body.
pub(super) fn properties(status: &str, headers: &str) -> Vec<u8> {
    format!("HTTP/1.1 {status}\r\nContent-Length: 7\r\nSet-Cookie: id={SECRET}\r\n{headers}\r\n")
        .into_bytes()
}

/// The answer of a case, with the headers that the case names and no other one.
pub(super) fn answer_of(case: &Value, status: &str) -> Vec<u8> {
    let headers: String = case["headers"]
        .as_array()
        .unwrap()
        .iter()
        .map(|header| {
            let [name, value] = [&header[0], &header[1]].map(|text| text.as_str().unwrap());
            format!("{name}: {value}\r\n")
        })
        .collect();
    format!("HTTP/1.1 {status} Said\r\n{headers}\r\n").into_bytes()
}

pub(super) fn asking_for(name: &str, server: &Server) -> KindSender {
    let container = container_of(server.container(), Arc::default());
    KindSender::asking(container, EntryAddress::of(name).unwrap())
}

/// Asks once.
async fn kind(server: &Server) -> Result<Result<EntryKind, AnswerError>, RequestError> {
    question(asking_for("a/0.avro", server), &Tries::at_most(1))
        .outcome()
        .await
}

/// The bytes that the address stands for.
fn unescaped(text: &str) -> String {
    let mut pieces = text.split('%');
    let mut bytes = pieces.next().unwrap().as_bytes().to_vec();
    for piece in pieces {
        let (byte, rest) = piece.split_at_checked(2).unwrap();
        bytes.push(u8::from_str_radix(byte, 16).unwrap());
        bytes.extend_from_slice(rest.as_bytes());
    }
    String::from_utf8(bytes).unwrap()
}

#[tokio::test]
async fn a_request_names_the_entry_and_no_other_one() {
    let server = Server::always(properties("200 OK", "")).await;
    let names = [
        "a/0.avro",
        "a b+c",
        "ä/日/0.avro",
        "a?b#c&d=e",
        "%2E%2E/a",
        "100%",
        "a\\b",
        "a\\..\\b",
        "/a",
        "a//b",
        "a/",
        "...",
        "a/..b",
        ".a/b.",
        " a ",
        "C:/a",
        "http://b/c",
    ];
    let container = container_of(server.container(), Arc::default());
    for name in names {
        let address = EntryAddress::of(name).unwrap();
        let asking = KindSender::asking(container.clone(), address);
        let outcome = question(asking, &Tries::at_most(1)).outcome().await;
        assert!(matches!(outcome.unwrap(), Ok(EntryKind::File(_))), "{name}");
    }
    let requests = server.requests();
    let asked: Vec<_> = requests
        .iter()
        .map(|head| {
            let line = head.lines().next().unwrap();
            let path = line.strip_prefix("HEAD /files/").unwrap();
            // All of it is the name, and no question behind one.
            assert!(!path.contains(['?', '#']), "{path}");
            unescaped(path.strip_suffix(" HTTP/1.1").unwrap())
        })
        .collect();
    assert_eq!(asked, names);
    // Each answer has a length and no body. The connection is good for the next request all the same.
    assert_eq!(server.connections(), [0; 17]);
}

#[test]
fn a_name_that_no_address_means_has_none() {
    for name in [
        "", ".", "..", "./a", "../a", "a/./b", "a/../b", "a/.", "a/..", "a\tb", "a\rb", "a\nb",
        "a\0b", "a\u{7f}b", "a\u{85}b",
    ] {
        assert_eq!(EntryAddress::of(name), None, "{name:?}");
    }
}

#[tokio::test]
async fn only_a_directory_is_a_folder() {
    let of = |value: &str| format!("x-ms-resource-type: {value}\r\n");
    for (headers, is_a_folder) in [
        (String::new(), false),
        (of("file"), false),
        (of("directory"), true),
        (of("Directory"), true),
        (of(""), false),
        (of(SECRET), false),
        (of("directory").repeat(2), false),
    ] {
        let server = Server::always(properties("200 OK", &headers)).await;
        let kind = kind(&server).await.unwrap().unwrap();
        assert_eq!(kind == EntryKind::Folder, is_a_folder, "{headers}");
        assert!(!format!("{kind:?}").contains(SECRET));
    }
}

#[tokio::test]
async fn only_the_status_200_says_what_an_entry_is() {
    for (status, code, why) in [
        (
            "404 Not Found",
            Some(StorageCode::BlobNotFound),
            Unusable::Gone,
        ),
        ("403 Forbidden", None, Unusable::Refused),
        ("204 No Content", None, Unusable::Unexpected),
        ("206 Partial Content", None, Unusable::Unexpected),
    ] {
        let named = code.map_or(SECRET.to_owned(), |code| format!("{code:?}"));
        let headers = format!("x-ms-resource-type: directory\r\nx-ms-error-code: {named}\r\n");
        let mut answer = String::from_utf8(properties(status, &headers)).unwrap();
        if status.starts_with("204") {
            // Such an answer has no length, and the client would take one with it for broken.
            answer = answer.replace("Content-Length: 7\r\n", "");
        }
        let server = Server::always(answer.into_bytes()).await;
        let strategy = Tries::at_most(5);
        let outcome = question(asking_for("a", &server), &strategy)
            .outcome()
            .await;
        assert!(!format!("{outcome:?}").contains(SECRET), "{outcome:?}");
        let error = outcome.unwrap().unwrap_err();
        assert_eq!(error.why, why, "{status}");
        let head = error.head.unwrap();
        assert!(status.starts_with(&head.status.to_string()));
        assert_eq!(head.code, code);
        assert_eq!(strategy.heard(), [TryResult::Answered]);
        assert_eq!(server.requests().len(), 1);
    }
}

#[tokio::test]
async fn a_question_that_failed_is_asked_again() {
    let server = Server::with(|number| match number {
        0 => vec![Step::Send(properties("503 Busy", ""))],
        1 => vec![Step::Close],
        _ => vec![Step::Send(properties("200 OK", ""))],
    })
    .await;
    let strategy = Tries::at_most(5);
    let outcome = question(asking_for("a", &server), &strategy)
        .outcome()
        .await;
    assert!(matches!(outcome.unwrap(), Ok(EntryKind::File(_))));
    let failures = [
        None,
        Some(RetryFailure::Busy),
        Some(RetryFailure::BrokenOff),
    ];
    assert_eq!(strategy.failures_before(), failures);
}

/// The first try has an answer with a status. The second one has none, or another status.
#[tokio::test]
async fn a_failure_has_the_head_of_its_own_try() {
    for (last, expected) in [
        (vec![Step::Close], None),
        (vec![Step::Send(properties("500 Error", ""))], Some(500)),
    ] {
        let server = Server::with(move |number| match number {
            0 => vec![Step::Send(properties("503 Busy", ""))],
            _ => last.clone(),
        })
        .await;
        let outcome = question(asking_for("a", &server), &Tries::at_most(2))
            .outcome()
            .await;
        let Err(RequestError::Ended { head, .. }) = outcome else {
            panic!("{outcome:?}");
        };
        assert_eq!(head.map(|head| head.status), expected);
    }
}

#[tokio::test(start_paused = true)]
async fn a_question_without_an_answer_ends_after_the_silence() {
    let still = StillClock::new();
    let gate = Arc::new(Gate::default());
    let at = Arc::clone(&gate);
    // Nothing opens the gate.
    let server = Server::with(move |_| vec![Step::StopAt(Arc::clone(&at))]).await;
    let mut asked = question(asking_for("a", &server), &Tries::at_most(1));
    gate.is_reached().await;
    time::advance(Duration::from_secs(30)).await;
    let outcome = asked.outcome().await;
    assert_eq!(last_failure(&outcome), Some(RetryFailure::NoAnswer));
    // It was the test that moved the clock.
    assert!(still.is_still());
}

/// The answer is whole with its headers. What is done with it is no silence of storage.
#[tokio::test]
async fn the_silence_ends_with_the_headers() {
    let server = Server::always(properties("200 OK", "")).await;
    let (mut asked, hearing) = shown_question(asking_for("a", &server), &Tries::at_most(1));
    assert!(matches!(
        asked.outcome().await.unwrap(),
        Ok(EntryKind::File(_))
    ));
    assert_eq!(hearing.get().unwrap().heard_at(), None);
}

/// What the answer means, in the words of the cases.
fn meaning(outcome: &Result<Result<EntryKind, AnswerError>, RequestError>) -> &'static str {
    match outcome {
        Ok(Ok(EntryKind::Folder)) => "folder",
        Ok(Ok(EntryKind::File(_))) => "file",
        Ok(Err(error)) => match error.why {
            Unusable::Gone => "file-gone",
            Unusable::Unexpected => "not-what-was-asked-for",
            Unusable::Refused => "refused",
            Unusable::TooLarge
            | Unusable::NoMemory
            | Unusable::NoRequest
            | Unusable::Changed
            | Unusable::Archived => "another end",
        },
        Err(_) if last_failure(outcome) == Some(RetryFailure::Busy) => "tried-again",
        Err(_) => "another failure",
    }
}

/// The cases are in `testdata/answers/folders.json`, which both languages share. Each answer goes over a real connection.
#[tokio::test]
async fn each_answer_about_an_entry_means_what_its_case_says() {
    let path = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/answers/folders.json");
    let cases = json_of(&path).as_array().unwrap().clone();
    // So that cases cannot get lost. There can be more, and each is read.
    assert!(cases.len() >= 24);
    for case in &cases {
        let status = case["status"].to_string();
        let server = Server::always(answer_of(case, &status)).await;
        let outcome = kind(&server).await;
        assert_eq!(Value::from(meaning(&outcome)), case["result"], "{case}");
        assert_eq!(server.requests().len(), 1);
    }
}
