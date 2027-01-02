//! The files with the reader's rules use no clock and send nothing. They are told what arrived and what time it is. And only one file has
//! a client of the storage library, and one other asks the program's credential.
//!
//! `clippy.toml` cannot say this: it holds for a whole crate, and the code around the rules needs a clock. It also knows only the calls
//! on its list, and any file can make an exception for itself. So this looks for names. That finds what somebody writes without thinking of the rule, and not every way round it. It is about requests,
//! and not meant for code that runs for each event.

use std::fs;
use std::path::{Path, PathBuf};

/// Below `crates/spruit-eventhubs/src/`: what waits, sends, reads files or looks at a clock, and a few that only the tests use. Every other file counts as one with rules, so a
/// new one is checked without a word here. Such a file can decide something too, and nobody looks at that here. So whoever adds a name keeps the rules in another file.
const NOT_RULES: [&str; 52] = [
    "canonical_form.rs",
    "capture_file/file_events.rs",
    "credential_call.rs",
    "date_clock.rs",
    "http_client.rs",
    "lib.rs",
    "live/connect.rs",
    "live/connect/lookup.rs",
    "live/connect/tls.rs",
    "live/first_hub_read.rs",
    "live/hub_receiver.rs",
    "live/hub_receiver/desk.rs",
    "live/hub_receiver/line.rs",
    "live/hub_receiver/task.rs",
    "live/hub_tokens.rs",
    "live/hub_tries.rs",
    "live/jump_check.rs",
    "live/live_read.rs",
    // It drives the hub's read up to the switch, and looks how long a receiver has been open.
    "live/live_read/at_a_forced_switch.rs",
    "live/live_read/at_a_number.rs",
    "live/live_read/at_an_offset.rs",
    "live/question_over_https.rs",
    "live/talk/rows.rs",
    "local_capture_file.rs",
    "local_capture_file/disk.rs",
    "local_capture_file/disk_source.rs",
    "local_capture_file/opened_file.rs",
    // It waits for the file whose turn it is. Which one that is, `partition/listed_read.rs` decides.
    "partition/fetched_files.rs",
    // The same for a search. What it wants next, each search decides in a file of its own.
    "partition/fetched_search.rs",
    "partition/joined_read.rs",
    "partition/joined_read/at_a_lost_place/its_wait.rs",
    "partition/joined_read/at_a_number.rs",
    // It waits for the hub, a listing and a new file side by side.
    "partition/joined_read/at_a_stall.rs",
    "partition/joined_read/at_the_end.rs",
    "partition/joined_read/from_a_checkpoint.rs",
    // It only hands the wait on.
    "partition/stored_files.rs",
    "retry/clock.rs",
    "retry/outermost.rs",
    "retry/programs_own.rs",
    "retry/run.rs",
    "retry/silence.rs",
    "storage/container.rs",
    "storage/first_read.rs",
    "storage/held_place.rs",
    "storage/lookup.rs",
    "storage/partition_files.rs",
    "storage/progress.rs",
    "storage/shared_desk.rs",
    "storage/token_keeper.rs",
    "storage/token_run.rs",
    "storage/wire.rs",
    "threads.rs",
];

/// These hold rules, and name just these words: they are told the time in the types of the clocks, or an answer in those of a library, or the word means something else
/// there. They may not look at a clock.
const MAY_NAME: [(&str, &[&str]); 21] = [
    ("live/amqp/read.rs", &["Sender"]),
    ("live/amqp/write.rs", &["Sender"]),
    ("live/hub_receiver/renewal.rs", &["Instant", "since_1970"]),
    ("live/silence.rs", &["Silence"]),
    ("live/talk.rs", &["Instant"]),
    ("live/talk/event_link.rs", &["Instant", "Sender"]),
    ("live/talk/token_exchange.rs", &["Sender", "azure_core"]),
    ("partition/behind_the_files.rs", &["Instant"]),
    ("partition/file_source.rs", &["Instant"]),
    (
        "partition/joined_read/at_a_lost_place.rs",
        &["Instant", "Request"],
    ),
    ("partition/shared_time.rs", &["Instant"]),
    ("read_error.rs", &["io"]),
    (
        "storage/answer_head.rs",
        &["azure_core", "reqwest", "since_1970"],
    ),
    ("storage/file_part.rs", &["reqwest"]),
    ("storage/list_page.rs", &["azure_storage_blob"]),
    ("storage/marker.rs", &["azure_core"]),
    ("storage/token.rs", &["azure_core", "reqwest", "since_1970"]),
    ("storage/token_desk.rs", &["Instant", "since_1970"]),
    // A program can give this type for a time, and get one.
    ("event/time.rs", &["SystemTime"]),
    ("live/time_start.rs", &["SystemTime"]),
    ("timestamp.rs", &["SystemTime", "io"]),
];

/// What none of them may name, and why.
const NAMES: [(&str, &str); 20] = [
    ("tokio", "brings a clock, tasks and the network"),
    ("Instant", "is a clock"),
    ("SystemTime", "is a clock"),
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
const ASKING: &str = "credential_call.rs";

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
        // Who is told the time needs its type, and nothing else of that library.
        let line = if line == "use tokio::time::Instant;" {
            "Instant"
        } else {
            line
        };
        // The one address in the code has a forbidden name in it.
        for code in line.split("azure.net") {
            let here = code.split(|sign: char| !sign.is_alphanumeric() && sign != '_');
            found.extend(here.map(|word| (number, word)));
        }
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

/// The lines that look at a clock. That a line of code goes over two of the text is what this doesn't see.
fn looks_at_a_clock(code: &str) -> Vec<&str> {
    let mut lines: Vec<_> = code.lines().map(str::trim_start).collect();
    lines.retain(|line| !line.starts_with("//"));
    lines.retain(|line| {
        ["::now", ".elapsed(", "since_1970(", "since_1970)("]
            .iter()
            .any(|look| line.contains(look))
    });
    lines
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

/// The files of the crate, by their names below its sources. Those of the tests and one with proofs are left out.
fn product_files() -> Vec<String> {
    let mut files = Vec::new();
    rust_files(&sources(), &mut files);
    let mut names = Vec::new();
    for file in files {
        let below = file.strip_prefix(sources()).unwrap();
        let parts: Vec<_> = below.iter().map(|part| part.to_str().unwrap()).collect();
        let is_test = parts
            .iter()
            .any(|part| ["tests", "tests.rs"].contains(part));
        let name = parts.join("/");
        if !is_test && name != "capture/proofs.rs" {
            names.push(name);
        }
    }
    names.sort();
    names
}

fn code_of(file: &str) -> String {
    let code = fs::read_to_string(sources().join(file)).unwrap();
    without_its_tests(&code).to_owned()
}

/// A file can have its tests inside. They come last: Clippy refuses code behind them.
fn without_its_tests(code: &str) -> &str {
    code.split("\nmod tests {").next().unwrap_or_default()
}

#[test]
fn the_rules_use_no_clock_and_send_nothing() {
    let mut wrong = Vec::new();
    for file in product_files() {
        if NOT_RULES.contains(&&*file) {
            continue;
        }
        let may_name = MAY_NAME.iter().find(|(rules, _)| *rules == file);
        let may_name = may_name.map_or(&[][..], |(_, names)| names);
        let code = code_of(&file);
        for (line, name) in forbidden(&code) {
            if may_name.contains(&name) {
                continue;
            }
            let why = NAMES.iter().find(|x| x.0 == name).map(|x| x.1);
            wrong.push(format!(
                "{file}:{line}: `{name}` {}",
                why.unwrap_or_default()
            ));
        }
        let looks = looks_at_a_clock(&code);
        wrong.extend(looks.iter().map(|line| format!("{file}: {line}")));
    }
    assert!(wrong.is_empty(), "{wrong:#?}");
}

/// If a file here names nothing forbidden any more, it has to go from the list, so that it is checked again.
#[test]
fn each_exception_is_still_needed() {
    let files = product_files();
    for file in NOT_RULES {
        assert!(files.contains(&file.to_owned()), "{file} is gone");
        assert!(!forbidden(&code_of(file)).is_empty(), "{file}");
    }
    for (file, may_name) in MAY_NAME {
        assert!(files.contains(&file.to_owned()), "{file} is gone");
        assert!(!NOT_RULES.contains(&file), "{file} is there twice");
        let code = code_of(file);
        let mut named: Vec<_> = forbidden(&code).into_iter().map(|(_, name)| name).collect();
        named.sort_unstable();
        named.dedup();
        assert_eq!(named, may_name, "{file}");
    }
}

#[test]
fn a_look_at_a_clock_is_found() {
    for look in [
        "let now = Instant::now();",
        "let late = began.elapsed();",
        "let now = std::time::SystemTime::now();",
        "let now = since_1970();",
        "let now = (self.since_1970)();",
    ] {
        assert_eq!(looks_at_a_clock(look).len(), 1, "{look}");
    }
    let told = "// Instant::now()\nlet late = look.now.saturating_duration_since(began);";
    assert_eq!(looks_at_a_clock(told), Vec::<&str>::new());
}

#[test]
fn only_the_tests_inside_a_file_are_left_out() {
    let code = "use tokio::x;\n#[cfg(test)]\nmod tests {\n    use std::fs;\n}\n";
    assert_eq!(forbidden(without_its_tests(code)), [(1, "tokio")]);
    // These have a file of their own, and what follows is the product's.
    let code = "#[cfg(test)]\nmod tests;\nuse std::fs;\n";
    assert_eq!(forbidden(without_its_tests(code)), [(3, "fs")]);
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
    assert_eq!(forbidden("use tokio::time::Instant;"), [(1, "Instant")]);
    assert_eq!(forbidden("use tokio::time::{Instant, sleep};").len(), 2);
    let behind_an_address = "let x = (\"https://example\", Instant::now());";
    assert_eq!(forbidden(behind_an_address), [(1, "Instant")]);
    let in_an_address = "scope: \"https://eventhubs.azure.net/.default\",";
    assert_eq!(forbidden(in_an_address), []);
    assert_eq!(
        forbidden("std::net::TcpStream::connect(address)"),
        [(1, "net")]
    );
}

#[test]
fn a_comment_and_a_part_of_a_name_are_no_use() {
    assert_eq!(
        forbidden("// tokio\nlet offset = 1; // await\nfn internet() {}"),
        []
    );
}
