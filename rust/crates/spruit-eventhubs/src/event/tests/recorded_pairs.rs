//! The recorded pairs in `testdata/pairs/`: one event each, as the message that a hub sent and as the file that Capture
//! wrote. Both have to give the same event. This crate reads no messages yet, so only the files are read here. The .NET
//! implementation reads both.

use std::fs;
use std::path::{Path, PathBuf};

use serde_json::Value;

use crate::canonical_form::{json_of, written};
use crate::{CaptureBlocks, CaptureFile, LocalCaptureFile};

/// So that a pair cannot get lost. There can be more, and each one there is read.
const AT_LEAST: usize = 14;

fn pairs() -> Vec<PathBuf> {
    let root = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/pairs");
    let mut pairs: Vec<PathBuf> = fs::read_dir(root)
        .unwrap()
        .map(|entry| entry.unwrap().path())
        .filter(|path| {
            path.extension()
                .is_some_and(|extension| extension == "json")
        })
        .collect();
    pairs.sort();
    pairs
}

/// The events of a file, without the two values that depend on where an event comes from and on the read as a whole.
fn events(blocks: CaptureBlocks<'_>) -> Vec<Value> {
    let mut events = Vec::new();
    for block in blocks {
        for event in block.unwrap().events() {
            let mut line = written(event, true);
            let event = line["event"].as_object_mut().unwrap();
            assert!(event.remove("origin").is_some());
            assert!(event.remove("merge_time").is_some());
            events.push(line["event"].take());
        }
    }
    events
}

#[test]
fn every_recorded_file_gives_the_event_of_its_pair() {
    let pairs = pairs();
    for pair in &pairs {
        let path = pair.with_extension("avro");
        let expected = [json_of(pair)["event"].take()];
        let file = fs::read(&path).unwrap();
        let from_memory = CaptureFile::open(&file).unwrap();
        assert_eq!(events(from_memory.blocks()), expected, "{}", path.display());
        let from_disk = LocalCaptureFile::open(&path).unwrap();
        assert_eq!(events(from_disk.blocks()), expected, "{}", path.display());
    }
    assert!(pairs.len() >= AT_LEAST, "{} pairs", pairs.len());
}
