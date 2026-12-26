//! Runs the examples that the documentation site shows, and compares what they print.

#![allow(clippy::unwrap_used, reason = "a test reports failure by panicking")]

use std::fs;
use std::path::{Path, PathBuf};
use std::process::{Command, Output};

const SOUND: &str = "readings.avro";
const CUT: &str = "readings-cut.avro";

fn file(name: &str) -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../../testdata/samples")
        .join(name)
}

/// Cargo puts the examples into a folder above that of the tests. It builds them in every run that names no target. A run with
/// `--test samples` does not, and could find an example from before its source changed.
fn run(sample: &str, name: &str) -> Output {
    let test = std::env::current_exe().unwrap();
    let built = Path::new("examples").join(format!("{sample}{}", std::env::consts::EXE_SUFFIX));
    let program = test
        .ancestors()
        .map(|folder| folder.join(&built))
        .find(|program| program.is_file())
        .expect("the examples have been built: run without `--test`");
    let source = Path::new(env!("CARGO_MANIFEST_DIR")).join(format!("examples/{sample}.rs"));
    let changed = |path: &Path| fs::metadata(path).unwrap().modified().unwrap();
    assert!(
        changed(&program) >= changed(&source),
        "{sample} is older than its source: run without `--test`"
    );
    Command::new(program).arg(file(name)).output().unwrap()
}

fn printed(output: &Output) -> &str {
    std::str::from_utf8(&output.stdout).unwrap()
}

/// What a sample prints that must end without an error.
fn printed_well(sample: &str, name: &str) -> String {
    let output = run(sample, name);
    assert!(output.status.success(), "{output:?}");
    assert!(output.stderr.is_empty(), "{output:?}");
    printed(&output).to_owned()
}

/// What a sample prints that must report a fault in its output, and fail.
fn printed_and_failed(sample: &str, name: &str) -> String {
    let output = run(sample, name);
    assert_eq!(output.status.code(), Some(1), "{output:?}");
    assert!(output.stderr.is_empty(), "{output:?}");
    printed(&output).to_owned()
}

/// What the page shows as the output: one file for both.
fn expected(name: &str) -> String {
    fs::read_to_string(file(&format!("expected/{name}.txt"))).unwrap()
}

#[test]
fn read_file_prints_what_the_page_shows() {
    assert_eq!(printed_well("read_file", SOUND), expected("read-file.rust"));
}

#[test]
fn read_file_prints_the_events_before_a_fault_and_fails() {
    let output = run("read_file", CUT);
    assert!(!output.status.success());
    let all = expected("read-file.rust");
    assert!(printed(&output).lines().eq(all.lines().take(4)));
    let error = String::from_utf8(output.stderr).unwrap();
    let start = "Error: Capture(CaptureFormatError(Contents { kind: LengthExceedsInput,";
    assert!(error.starts_with(start), "{error}");
}

#[test]
fn read_json_bodies_prints_what_the_page_shows() {
    assert_eq!(
        printed_well("read_json_bodies", SOUND),
        expected("read-json-bodies")
    );
}

#[test]
fn read_properties_prints_what_the_page_shows() {
    assert_eq!(
        printed_well("read_properties", SOUND),
        expected("read-properties.rust")
    );
}

#[test]
fn keep_good_events_prints_what_the_page_shows_and_fails() {
    assert_eq!(
        printed_and_failed("keep_good_events", CUT),
        expected("keep-good-events")
    );
}

#[test]
fn keep_good_events_reports_no_fault_in_a_sound_file() {
    assert_eq!(printed_well("keep_good_events", SOUND), "6 good events\n");
}

#[test]
fn tell_errors_apart_prints_what_the_page_shows_and_fails() {
    for (name, output) in [
        (CUT, "damaged"),
        ("readings-many-notes.avro", "limit"),
        ("no-such-file.avro", "no-file.rust"),
    ] {
        assert_eq!(
            printed_and_failed("tell_errors_apart", name),
            expected(&format!("tell-errors-apart.{output}")),
            "{name}"
        );
    }
}

#[test]
fn tell_errors_apart_does_not_call_every_refusal_damage() {
    const HEADER: &str = "not a kind of file that Spruit reads";
    const SOUND_FILE: &str = "Look at where the file comes from. It can be sound.";
    const EVENT: &str = "an event that Spruit cannot use";
    const GOOD_EVENTS: &str =
        "Look at where the file comes from. The events before this one are good.";
    for (name, what, kind, advice) in [
        (
            "capture/malformed/bad-magic.avro",
            HEADER,
            "BadMagic",
            SOUND_FILE,
        ),
        (
            "capture/departures/codec-snappy.avro",
            HEADER,
            "UnsupportedCodec",
            SOUND_FILE,
        ),
        (
            "capture/departures/schema-field-added.avro",
            HEADER,
            "UnexpectedSchema",
            SOUND_FILE,
        ),
        (
            "stream/sequence-number-twice/blobs/events.avro",
            EVENT,
            "SequenceNumberNotRising",
            GOOD_EVENTS,
        ),
        (
            "stream/enqueued-time-missing/blobs/events.avro",
            EVENT,
            "EnqueuedTimeUnusable",
            GOOD_EVENTS,
        ),
        (
            "stream/offset-empty/blobs/events.avro",
            EVENT,
            "OffsetUnusable",
            GOOD_EVENTS,
        ),
    ] {
        assert_eq!(
            printed_and_failed("tell_errors_apart", &format!("../{name}")),
            format!("{what}: {kind}\n{advice}\n")
        );
    }
}

#[test]
fn tell_errors_apart_reports_no_fault_in_a_sound_file() {
    assert_eq!(printed_well("tell_errors_apart", SOUND), "6 events\n");
}

#[test]
fn read_on_another_thread_prints_what_the_page_shows() {
    assert_eq!(
        printed_well("read_on_another_thread", SOUND),
        expected("read-on-another-thread")
    );
}
