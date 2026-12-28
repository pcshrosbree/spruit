//! The cases in `testdata/hub-answers/`, which both languages share.

use std::fs;
use std::path::Path;

use serde_json::Value;

use super::super::answer::read;
use super::super::{NotValid, PartitionQuestion, PartitionRange};
use crate::event::time;

/// The result in the form of the cases. `null` stands for every reason why an answer is not valid.
fn written(result: Result<PartitionRange, NotValid>) -> Value {
    match result {
        Ok(PartitionRange::NeverHadAnEvent) => "never-had-an-event".into(),
        Ok(PartitionRange::HadEvents {
            oldest,
            newest,
            offset,
            enqueued_time,
        }) => {
            let [year, month, day, hour, minute, second, millisecond] =
                time::date_and_time(enqueued_time.unix_milliseconds());
            let time = format!(
                "{year:04}-{month:02}-{day:02}T{hour:02}:{minute:02}:{second:02}.{millisecond:03}Z"
            );
            serde_json::json!({"oldest": oldest, "newest": newest, "offset": offset, "time": time})
        }
        Err(_) => Value::Null,
    }
}

#[test]
fn each_shared_answer_gives_what_the_case_says() {
    let path =
        Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/hub-answers/range.json");
    let cases: Value = serde_json::from_slice(&fs::read(path).unwrap()).unwrap();
    let cases = cases.as_array().unwrap();
    let mut wrong = Vec::new();
    for case in cases {
        let asked = &case["asked"];
        let question = PartitionQuestion {
            hub: asked["hub"].as_str().unwrap(),
            group: asked["group"].as_str().unwrap(),
            partition: asked["partition"].as_str().unwrap(),
        };
        let result = read(case["body"].as_str().unwrap().as_bytes(), &question);
        if written(result.clone()) != case["result"] {
            wrong.push(format!("{}: {result:?}", case["name"]));
        }
    }
    assert!(wrong.is_empty(), "{wrong:#?}");
    assert!(cases.len() >= 122, "{}", cases.len());
}
