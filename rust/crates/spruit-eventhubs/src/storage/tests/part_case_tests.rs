//! The cases of answers to a request for a part of a file in `testdata/answers/`, which both languages share. A server in the test gives each answer.

use std::path::Path;
use std::sync::Arc;

use serde_json::{Value, json};

use super::asking::{Tries, container_of, last_failure, question};
use super::server::{Server, Step};
use crate::canonical_form::json_of;
use crate::retry::RetryFailure;
use crate::retry::run::RequestError;
use crate::storage::Unusable;
use crate::storage::answer_error::AnswerError;
use crate::storage::container::PartSender;
use crate::storage::entry_address::EntryAddress;
use crate::storage::file_part::FilePart;

/// So that cases for Rust cannot get lost. There can be more, and each is played.
const AT_LEAST: usize = 77;

/// The keys that this test knows. One that it doesn't know would be a rule that nobody looks at.
const KEYS: [&str; 9] = [
    "name",
    "description",
    "listed",
    "asked",
    "status",
    "headers",
    "body",
    "result",
    "counts",
];

/// The answer, byte for byte. After it, the connection closes.
fn answer_of(case: &Value) -> Vec<u8> {
    let mut answer = format!("HTTP/1.1 {} Status\r\n", case["status"]);
    for header in case["headers"].as_array().unwrap() {
        let [name, value] = [0, 1].map(|place| header[place].as_str().unwrap());
        answer.push_str(&format!("{name}: {value}\r\n"));
    }
    answer.push_str("\r\n");
    let mut answer = answer.into_bytes();
    answer.extend(bytes_of(case));
    answer
}

fn bytes_of(case: &Value) -> Vec<u8> {
    let digits = case["body"].as_str().unwrap();
    let (pairs, rest) = digits.as_bytes().as_chunks::<2>();
    assert!(rest.is_empty(), "{case}");
    let byte = |pair: &[u8; 2]| u8::from_str_radix(str::from_utf8(pair).unwrap(), 16).unwrap();
    pairs.iter().map(byte).collect()
}

fn part_of(case: &Value) -> FilePart {
    let asked = case["asked"].as_str().unwrap();
    let (first, last) = asked
        .strip_prefix("bytes=")
        .unwrap()
        .split_once('-')
        .unwrap();
    let [first, last]: [u64; 2] = [first, last].map(|number| number.parse().unwrap());
    let listed = &case["listed"];
    FilePart {
        address: EntryAddress::of("a/0.avro").unwrap(),
        etag: listed["etag"].as_str().unwrap().to_owned(),
        file_length: listed["length"].as_u64().unwrap(),
        first,
        length: last - first + 1,
    }
}

/// The word that the cases have for an outcome.
fn written(outcome: &Result<Result<Vec<u8>, AnswerError>, RequestError>) -> &'static str {
    let error = match outcome {
        Ok(Ok(_)) => return "part",
        Ok(Err(error)) => error,
        Err(_) => {
            return match last_failure(outcome) {
                Some(RetryFailure::BrokenOff) => "broken-off",
                Some(RetryFailure::Busy) => "tried-again",
                other => panic!("{other:?}"),
            };
        }
    };
    match error.why {
        Unusable::Changed => "file-changed",
        Unusable::Gone => "file-gone",
        Unusable::Archived => "file-in-archive-tier",
        Unusable::Unexpected => "not-what-was-asked-for",
        Unusable::Refused => "refused",
        Unusable::TooLarge | Unusable::NoMemory | Unusable::NoRequest => panic!("{error:?}"),
    }
}

/// `counts` is compared for a whole part, and for an answer that is wrong: then no byte comes out. After one that broke off, the next try asks for all bytes again,
/// so here nobody says how many of them count.
#[tokio::test]
async fn each_answer_with_a_part_means_what_its_case_says() {
    let cases = json_of(
        &Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/answers/parts.json"),
    );
    let cases = cases.as_array().unwrap();
    assert!(cases.len() >= AT_LEAST);
    let mut wrong = Vec::new();
    for case in cases {
        let mut keys = case.as_object().unwrap().keys();
        assert!(keys.all(|key| KEYS.contains(&key.as_str())), "{case}");
        let answer = answer_of(case);
        let server = Server::with(move |_| vec![Step::Send(answer.clone()), Step::Close]).await;
        let container = container_of(server.container(), Arc::default());
        let sender = PartSender::asking(container, part_of(case));
        let outcome = question(sender, &Tries::at_most(1)).outcome().await;
        let result = written(&outcome);
        let bytes = outcome.ok().and_then(Result::ok).unwrap_or_default();
        let broke_off = matches!(result, "broken-off");
        let has_its_bytes = broke_off || json!(bytes.len()) == case["counts"];
        let are_its_bytes = bytes.is_empty() || bytes == bytes_of(case);
        // The range goes out as the case has it, on the condition that the file is still the listed one.
        let requests = server.requests();
        let etag = case["listed"]["etag"].as_str().unwrap();
        let range = case["asked"].as_str().unwrap();
        // Each once, by either of its names, and with nothing beside it that says something else.
        let asks = |names: &[&str], value: &str| {
            let lines = requests.iter().flat_map(|head| head.lines());
            let values: Vec<_> = lines
                .filter_map(|line| line.split_once(':'))
                .filter(|(name, _)| names.contains(&name.to_lowercase().as_str()))
                .map(|(_, value)| value.trim())
                .collect();
            values == [value]
        };
        let is_asked = requests.len() == 1
            && asks(&["range", "x-ms-range"], range)
            && asks(&["if-match"], &format!("\"{etag}\""));
        if result != case["result"] || !has_its_bytes || !are_its_bytes || !is_asked {
            wrong.push(format!(
                "{}: {result}, {} bytes, asked rightly: {is_asked}",
                case["name"],
                bytes.len()
            ));
        }
    }
    assert!(wrong.is_empty(), "{wrong:#?}");
}
