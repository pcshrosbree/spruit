//! Holds the README to its example: the program that it shows, and what that program prints.

#![allow(clippy::unwrap_used, reason = "a test reports failure by panicking")]

use std::fs;
use std::path::{Path, PathBuf};
use std::process::{Command, Output};

const EXAMPLE: &str = "read_numbers";

fn in_the_crate(name: &str) -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR")).join(name)
}

fn source() -> PathBuf {
    in_the_crate(&format!("examples/{EXAMPLE}.rs"))
}

/// The one block of the README that begins with this fence.
fn block(fence: &str) -> String {
    let readme = fs::read_to_string(in_the_crate("README.md")).unwrap();
    let start = format!("\n```{fence}\n");
    let mut blocks = readme.split(&start).skip(1);
    let block = blocks.next().expect("a block with this fence");
    assert!(blocks.next().is_none(), "two blocks with the fence {fence}");
    let (inside, _) = block.split_once("\n```\n").expect("the end of the block");
    format!("{inside}\n")
}

/// Cargo puts the examples into a folder above that of the tests. It builds them in every run that names no target. A run with
/// `--test readme` does not, and could find an example from before its source changed.
fn run(arguments: &[PathBuf]) -> Output {
    let test = std::env::current_exe().unwrap();
    let built = Path::new("examples").join(format!("{EXAMPLE}{}", std::env::consts::EXE_SUFFIX));
    let program = test
        .ancestors()
        .map(|folder| folder.join(&built))
        .find(|program| program.is_file())
        .expect("the examples have been built: run without `--test`");
    let changed = |path: &Path| fs::metadata(path).unwrap().modified().unwrap();
    assert!(
        changed(&program) >= changed(&source()),
        "the example is older than its source: run without `--test`"
    );
    Command::new(program).args(arguments).output().unwrap()
}

/// Above the first `use`, the example has its description and an exception for the workspace's lints. A reader needs neither.
#[test]
fn the_readme_shows_the_example() {
    let source = fs::read_to_string(source()).unwrap();
    let (above, _) = source.split_once("\nuse ").expect("the first `use`");
    for line in above.lines() {
        let is_left_out =
            line.is_empty() || line.starts_with("//!") || line.starts_with("#![expect(");
        assert!(is_left_out, "the README lacks {line}");
    }
    let shown = source.strip_prefix(above).unwrap().trim_start();
    assert_eq!(block("rust,no_run"), shown);
}

#[test]
fn the_example_prints_what_the_readme_shows() {
    let output = run(&[in_the_crate("../../../testdata/samples/numbered.avro")]);
    assert!(output.status.success(), "{output:?}");
    assert!(output.stderr.is_empty(), "{output:?}");
    assert_eq!(str::from_utf8(&output.stdout).unwrap(), block("text"));
}

#[test]
fn the_example_without_a_path_ends_with_an_error() {
    let output = run(&[]);
    assert_eq!(output.status.code(), Some(1), "{output:?}");
    assert!(output.stdout.is_empty(), "{output:?}");
    let error = str::from_utf8(&output.stderr).unwrap();
    assert_eq!(error, "Error: \"give the path of a Capture file\"\n");
}
