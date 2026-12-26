//! Runs the comparisons that the documentation site shows, and compares what they print.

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

/// What a comparison prints that must end with this exit code, and without an error.
fn printed(program: &str, name: &str, code: i32) -> String {
    let output: Output = Command::new(program).arg(file(name)).output().unwrap();
    assert_eq!(output.status.code(), Some(code), "{output:?}");
    assert!(output.stderr.is_empty(), "{output:?}");
    String::from_utf8(output.stdout).unwrap()
}

/// What the page shows as the output: one file for both.
fn expected(name: &str) -> String {
    fs::read_to_string(file(&format!("expected/{name}.txt"))).unwrap()
}

/// The lines with a rule or the name of a table, from the first table of lints on.
fn rules(manifest: &str) -> Vec<String> {
    let path = Path::new(env!("CARGO_MANIFEST_DIR")).join(manifest);
    let text = fs::read_to_string(path)
        .unwrap()
        .replace("[workspace.lints.", "[lints.");
    let (_, lints) = text.split_once("[lints.rust]").unwrap();
    lints
        .lines()
        .take_while(|line| !line.starts_with("[profile"))
        .filter(|line| !line.is_empty() && !line.starts_with('#'))
        .map(str::to_owned)
        .collect()
}

#[test]
fn the_lints_are_those_of_the_shared_workspace() {
    let shared = rules("../../Cargo.toml");
    assert!(shared.len() > 20, "{shared:?}");
    assert_eq!(rules("Cargo.toml"), shared);
}

#[test]
fn read_file_prints_what_the_page_shows() {
    let program = env!("CARGO_BIN_EXE_read_file");
    assert_eq!(
        printed(program, SOUND, 0),
        expected("read-file.apache-avro.rust")
    );
}

#[test]
fn read_properties_prints_what_the_page_shows() {
    let program = env!("CARGO_BIN_EXE_read_properties");
    assert_eq!(printed(program, SOUND, 0), expected("read-properties.rust"));
}

#[test]
fn keep_good_events_prints_what_the_page_shows_and_fails() {
    let program = env!("CARGO_BIN_EXE_keep_good_events");
    assert_eq!(
        printed(program, CUT, 1),
        expected("keep-good-events.apache-avro.rust")
    );
}

#[test]
fn keep_good_events_reports_no_fault_in_a_sound_file() {
    let program = env!("CARGO_BIN_EXE_keep_good_events");
    assert_eq!(printed(program, SOUND, 0), "6 good events\n");
}
