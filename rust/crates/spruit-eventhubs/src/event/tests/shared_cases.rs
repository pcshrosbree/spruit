//! The stream cases in `testdata/stream/`, which the .NET implementation reads too. So far each reads one
//! file, which can be damaged. The events are written in the canonical form of the specification and compared as JSON.

use std::fs;

use serde_json::{Value, json};

use crate::canonical_form::{cases, error_name, json_of, place_after, stored, written};
use crate::{CaptureFile, CaptureFormatError, ReadError};

/// So that cases cannot get lost. There can be more, and each folder there is read.
const AT_LEAST: usize = 59;

/// What a read of one file gave.
struct Seen {
    lines: Vec<Value>,
    /// How many events each block had.
    blocks: Vec<usize>,
    /// The offset of each event.
    offsets: Vec<String>,
    error: Option<CaptureFormatError>,
}

fn read(file: &[u8], include_offset: bool) -> Seen {
    let (mut lines, mut blocks, mut offsets) = (Vec::new(), Vec::new(), Vec::new());
    let mut last = None;
    let end = match CaptureFile::open(file) {
        Err(error) => Err(error),
        Ok(opened) => {
            let mut given = opened.blocks();
            let end = given.try_for_each(|block| {
                let block = block?;
                blocks.push(block.events().count());
                for event in block.events() {
                    lines.push(written(event, include_offset));
                    offsets.push(event.offset().to_owned());
                    last = Some(event.sequence_number());
                }
                Ok(())
            });
            let after = given.next();
            assert!(after.is_none(), "nothing comes after the end: {after:?}");
            end
        }
    };
    let error = match end {
        Ok(()) => None,
        Err(ReadError::Capture(error)) => Some(error),
        Err(error @ ReadError::OutOfMemory) => panic!("{error}"),
    };
    let name = error.as_ref().map(|error| error_name(error.kind()));
    lines.push(json!({ "end": { "error": name } }));
    if let Some(error) = &error {
        assert_eq!(error.last_sequence_number(), last);
    }
    Seen {
        lines,
        blocks,
        offsets,
        error,
    }
}

#[test]
fn every_stream_case_gives_its_expected_stream() {
    let cases = cases("stream");
    for case in &cases {
        let name = case.display();
        let asked = json_of(&case.join("case.json"));
        assert_eq!(asked["read"], "file", "{name}");
        assert_eq!(asked["asks_hub"], false, "{name}");
        let files = asked["files"].as_array().unwrap();
        assert_eq!(files.len(), 1, "{name}");
        let path = files[0].as_str().unwrap();
        let file = fs::read(case.join(path)).unwrap();
        let seen = read(&file, asked["include_offset"].as_bool().unwrap());
        let events = json_of(&case.join("events.json"));
        // The reader has every event's offset, also if the case does not ask for it.
        let (offsets, blocks) = stored(seen.offsets.len(), &events[path]);
        assert_eq!(seen.offsets, offsets, "{name}");
        assert_eq!(seen.blocks, blocks, "{name}");
        if seen.error.is_none() {
            let (all, _) = stored(usize::MAX, &events[path]);
            assert_eq!(
                offsets, all,
                "{name}: a sound file gives every event stored in it"
            );
        }
        let stopped_at = seen
            .error
            .as_ref()
            .and_then(CaptureFormatError::sequence_number);
        let expected_stop = asked.get("stopped_at").map(|at| at.as_i64().unwrap());
        assert_eq!(stopped_at, expected_stop, "{name}");
        if let (Some(error), Some(_)) = (seen.error, stopped_at) {
            let (block, place) = place_after(offsets.len(), &file, &events[path]);
            assert_eq!(
                (error.offset(), error.record()),
                (Some(block), Some(place)),
                "{name}"
            );
        }
        let expected = fs::read_to_string(case.join("expected.jsonl")).unwrap();
        let expected: Vec<Value> = expected
            .lines()
            .map(|line| serde_json::from_str(line).unwrap())
            .collect();
        assert_eq!(seen.lines.len(), expected.len(), "{name}");
        for (given, expected) in seen.lines.iter().zip(&expected) {
            assert_eq!(given, expected, "{name}");
        }
    }
    assert!(cases.len() >= AT_LEAST, "{} cases", cases.len());
}
