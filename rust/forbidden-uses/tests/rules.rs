//! The files with the reader's rules use no clock and send nothing. They are told what arrived and what time it is. And only one file has
//! a client of the storage library, and one other asks the program's credential.
//!
//! `clippy.toml` cannot say this: it holds for a whole crate, and the code around the rules needs a clock. It also knows only the calls
//! on its list, and any file can make an exception for itself. So this looks for names. That finds what somebody writes without thinking of the rule, and not every way round it. It is about requests,
//! and not meant for code that runs for each event.

use std::fs;
use std::path::{Path, PathBuf};

/// Below `crates/spruit-eventhubs/src/`. A new file with rules belongs in this list.
const FILES: [&str; 19] = [
    "names.rs",
    "names/characters.rs",
    "names/format.rs",
    "names/listing.rs",
    "names/machine.rs",
    "names/partition_names.rs",
    "partition.rs",
    "partition/files_error.rs",
    "partition/listed_file.rs",
    "partition/resume.rs",
    "partition/search.rs",
    "retry.rs",
    "retry/backoff.rs",
    "retry/steps.rs",
    "retry/strategy.rs",
    "storage/entry_address.rs",
    "storage/entry_kind.rs",
    "storage/page_bounds.rs",
    "storage/page_shape.rs",
];

/// What none of them may name, and why.
const NAMES: [(&str, &str); 19] = [
    ("tokio", "brings a clock, tasks and the network"),
    ("Instant", "is a clock"),
    ("async", "waits for something"),
    ("await", "waits for something"),
    ("azure_core", "sends requests"),
    ("azure_storage_blob", "sends requests"),
    ("reqwest", "sends requests"),
    ("fs", "reads files"),
    ("net", "sends requests"),
    ("io", "reads and writes"),
    ("thread", "can wait"),
    ("mpsc", "can wait"),
    ("Condvar", "can wait"),
    ("Request", "starts a request"),
    ("Sender", "sends requests"),
    ("Hearing", "reads a clock"),
    ("Silence", "reads a clock"),
    ("since_1970", "reads a clock"),
    ("LocalCaptureFile", "reads files"),
];

/// The one file that sends requests to storage.
const SENDING: &str = "storage/container.rs";

/// The one file that asks the program's credential for a token.
const ASKING: &str = "storage/token_sender.rs";

fn sources() -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR")).join("../crates/spruit-eventhubs/src")
}

/// The words of the code, with the number of the line. A comment does not count, on a line of its own or behind the code.
fn words(code: &str) -> Vec<(usize, &str)> {
    let mut found = Vec::new();
    for (number, line) in (1..).zip(code.lines()) {
        // An address in a text has no space before its slashes.
        if line.trim_start().starts_with("//") {
            continue;
        }
        let line = line.split(" //").next().unwrap_or_default();
        let here = line.split(|sign: char| !sign.is_alphanumeric() && sign != '_');
        found.extend(here.map(|word| (number, word)));
    }
    found
}

/// The names that no rule may use.
fn forbidden(code: &str) -> Vec<(usize, &str)> {
    let is_forbidden = |word: &str| NAMES.iter().any(|(name, _)| *name == word);
    let mut found = words(code);
    found.retain(|(_, word)| is_forbidden(word));
    found
}

/// The library's clients, such as `BlobClient`. Whoever has none can send nothing with it.
fn clients(code: &str) -> Vec<(usize, &str)> {
    let mut found = words(code);
    found.retain(|(_, word)| word.contains("Blob") && word.ends_with("Client"));
    found
}

fn asks_a_credential(code: &str) -> bool {
    words(code).iter().any(|(_, word)| *word == "get_token")
}

/// Of Rust alone: a system or an editor can leave files of its own there, and they are no text.
fn rust_files(folder: &Path, found: &mut Vec<PathBuf>) {
    for entry in fs::read_dir(folder).unwrap() {
        let path = entry.unwrap().path();
        if path.is_dir() {
            rust_files(&path, found);
        } else if path.extension().is_some_and(|x| x == "rs") {
            found.push(path);
        }
    }
}

#[test]
fn the_rules_use_no_clock_and_send_nothing() {
    let mut wrong = Vec::new();
    for file in FILES {
        let path = sources().join(file);
        let code =
            fs::read_to_string(&path).unwrap_or_else(|error| panic!("{}: {error}", path.display()));
        for (line, name) in forbidden(&code) {
            let why = NAMES.iter().find(|x| x.0 == name).map(|x| x.1);
            wrong.push(format!(
                "{file}:{line}: `{name}` {}",
                why.unwrap_or_default()
            ));
        }
    }
    assert!(wrong.is_empty(), "{wrong:#?}");
}

#[test]
fn only_one_file_has_a_client_of_the_storage_library() {
    let sending = sources().join(SENDING);
    let mut files = Vec::new();
    rust_files(&sources(), &mut files);
    files.retain(|file| !clients(&fs::read_to_string(file).unwrap()).is_empty());
    assert_eq!(files, [sending]);
}

/// The tests have credentials of their own, and a layer for faults around them. Those don't count.
#[test]
fn only_one_file_asks_the_credential() {
    let mut files = Vec::new();
    rust_files(&sources(), &mut files);
    files.retain(|file| {
        // Below the sources: the checkout itself can stand in a folder of that name.
        let below = file.strip_prefix(sources()).unwrap();
        let is_test = below.components().any(|part| part.as_os_str() == "tests");
        !is_test && asks_a_credential(&fs::read_to_string(file).unwrap())
    });
    assert_eq!(files, [sources().join(ASKING)]);
}

#[test]
fn a_call_of_a_credential_is_found() {
    assert!(asks_a_credential(
        "let token = credential\n    .get_token(&[SCOPE], None);"
    ));
    assert!(!asks_a_credential(
        "// get_token\nlet kind = RequestKind::GetToken;"
    ));
}

#[test]
fn each_client_is_found() {
    for name in [
        "BlobClient",
        "BlobContainerClient",
        "BlobServiceClient",
        "BlockBlobClient",
    ] {
        assert_eq!(clients(&format!("\nuse a::{name};")), [(2, name)]);
    }
    assert_eq!(clients("use a::{BlobContainerClientOptions, Client};"), []);
}

#[test]
fn each_name_is_found() {
    for (name, _) in NAMES {
        assert_eq!(forbidden(&format!("\nuse a::{name}::b;")), [(2, name)]);
    }
    assert_eq!(forbidden("let x = tokio::time::Instant::now();").len(), 2);
    let behind_an_address = "let x = (\"https://example\", Instant::now());";
    assert_eq!(forbidden(behind_an_address), [(1, "Instant")]);
}

#[test]
fn a_comment_and_a_part_of_a_name_are_no_use() {
    assert_eq!(
        forbidden("// tokio\nlet offset = 1; // await\nfn internet() {}"),
        []
    );
}
