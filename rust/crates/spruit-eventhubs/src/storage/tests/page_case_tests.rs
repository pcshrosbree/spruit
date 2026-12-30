//! The cases of pages in `testdata/answers/`, which both languages share. A server in the test gives each page as its answer.

use std::path::Path;

use serde_json::{Value, json};

use super::asking::{Answer, ask};
use super::server::{Server, answer};
use crate::canonical_form::json_of;
use crate::storage::Unusable;
use crate::storage::marker::Marker;

/// So that cases for Rust cannot get lost. There can be more, and each is read.
const AT_LEAST: usize = 102;

/// A page as the cases write it.
fn written(page: Answer) -> Value {
    let page = match page {
        Ok(page) => page,
        Err(no_page) => {
            // With too many levels, the bounds refuse it first.
            let is_unreadable = matches!(no_page.why, Unusable::Unexpected | Unusable::TooLarge);
            assert!(is_unreadable, "{no_page:?}");
            return json!({ "files": null, "next": null });
        }
    };
    let files: Vec<_> = page
        .entries
        .iter()
        .map(|file| {
            json!({
                "name": file.name,
                "length": file.length,
                "etag": file.etag,
                "archived": file.is_archived,
            })
        })
        .collect();
    json!({ "files": files, "next": page.next.as_ref().map(Marker::text) })
}

#[tokio::test]
async fn each_page_is_read_as_its_case_says() {
    let cases = json_of(
        &Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/answers/pages.json"),
    );
    let cases = cases.as_array().unwrap();
    assert!(cases.len() >= AT_LEAST);
    let mut wrong = Vec::new();
    for case in cases {
        let page = case["page"].as_str().unwrap();
        let status = case["status"].as_u64().unwrap_or(200);
        let server = Server::always(answer(&format!("{status} Status"), page.as_bytes())).await;
        let read = written(ask(server.container()).await.unwrap());
        let expected = json!({ "files": case["files"], "next": case["next"] });
        if read != expected {
            wrong.push(format!("{}: {read}", case["name"]));
        }
    }
    assert!(wrong.is_empty(), "{wrong:#?}");
}
