//! The cases of waits, error codes and ids in `testdata/answers/`, which both languages share.

use std::path::Path;
use std::time::Duration;

use azure_core::time::parse_rfc3339;
use reqwest::header::HeaderMap;
use serde_json::{Value, json};

use super::answer_tests::headers;
use super::asking::{ask, last_failure};
use super::server::{Server, Step};
use crate::canonical_form::json_of;
use crate::retry::RetryFailure;
use crate::retry::run::RequestError;
use crate::storage::answer_head::AnswerHead;

fn cases_of(file: &str, at_least: usize) -> Vec<Value> {
    let folder = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/answers");
    let cases = json_of(&folder.join(file)).as_array().unwrap().clone();
    // So that cases for Rust cannot get lost. There can be more, and each is read.
    assert!(cases.len() >= at_least);
    cases
}

fn status_of(case: &Value) -> u16 {
    u16::try_from(case["status"].as_u64().unwrap()).unwrap()
}

fn headers_of(case: &Value) -> HeaderMap {
    let of_case: Vec<_> = case["headers"]
        .as_array()
        .unwrap()
        .iter()
        .map(|header| (header[0].as_str().unwrap(), header[1].as_str().unwrap()))
        .collect();
    headers(&of_case)
}

/// The cases for which something else came than they say.
fn wrong(cases: &[Value], key: &str, read: impl Fn(&Value) -> Value) -> Vec<String> {
    cases
        .iter()
        .map(|case| (case, read(case)))
        .filter(|(case, read)| case[key] != *read)
        .map(|(case, read)| format!("{}: {read}", case["name"]))
        .collect()
}

#[test]
fn each_wait_is_read_as_its_case_says() {
    let wait = |case: &Value| {
        let headers = headers_of(case);
        let now = parse_rfc3339(case["now"].as_str().unwrap()).unwrap();
        let now = Duration::from_nanos(u64::try_from(now.unix_timestamp_nanos()).unwrap());
        let failure = AnswerHead::of(status_of(case), &headers).failure(&headers, now);
        json!(
            failure
                .and_then(|failure| failure.requested_wait)
                .map(|wait| {
                    assert_eq!(wait.subsec_nanos() % 1_000_000, 0);
                    u64::try_from(wait.as_millis()).unwrap()
                })
        )
    };
    let wrong = wrong(&cases_of("waits.json", 48), "wait", wait);
    assert!(wrong.is_empty(), "{wrong:#?}");
}

#[test]
fn each_code_is_read_as_its_case_says() {
    let code = |case: &Value| {
        let headers = case["header"]
            .as_str()
            .map_or_else(HeaderMap::new, |code| headers(&[("x-ms-error-code", code)]));
        let head = AnswerHead::of(status_of(case), &headers);
        // It stays, also if the code is left out.
        assert_eq!(head.status, status_of(case));
        json!(head.code.map(|code| format!("{code:?}")))
    };
    let wrong = wrong(&cases_of("codes.json", 26), "code", code);
    assert!(wrong.is_empty(), "{wrong:#?}");
}

#[test]
fn each_id_is_kept_as_its_case_says() {
    let id = |case: &Value| {
        let head = AnswerHead::of(404, &headers_of(case));
        json!(head.request_id.map(|id| id.to_string()))
    };
    let wrong = wrong(&cases_of("ids.json", 18), "id", id);
    assert!(wrong.is_empty(), "{wrong:#?}");
}

/// Each answer goes over a real connection.
#[tokio::test]
async fn a_page_counts_only_with_a_length_that_can_be_right() {
    for case in cases_of("page-lengths.json", 8) {
        let (name, value) = (&case["headers"][0][0], &case["headers"][0][1]);
        assert_eq!(case["headers"].as_array().unwrap().len(), 1);
        let answer = format!(
            "HTTP/1.1 {} Said\r\n{}: {}\r\n\r\n{}",
            case["status"],
            name.as_str().unwrap(),
            value.as_str().unwrap(),
            case["page"].as_str().unwrap()
        );
        let steps = vec![Step::Send(answer.into_bytes()), Step::Close];
        let server = Server::with(move |_| steps.clone()).await;
        let outcome = ask(server.container()).await;
        let result = match &outcome {
            Ok(Ok(_)) => "page",
            // Nobody has seen the status, so nobody hears of it.
            Err(RequestError::Ended { head: None, .. })
                if last_failure(&outcome) == Some(RetryFailure::BrokenOff) =>
            {
                "broken-off"
            }
            _ => "another end",
        };
        assert_eq!(json!(result), case["result"], "{case} {outcome:?}");
    }
}
