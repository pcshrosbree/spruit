//! Clippy only warns about a misspelt entry of `disallowed-methods`, and the call is then allowed. So each list is run
//! here on `src/lib.rs`, which uses each call once.

use std::path::{Path, PathBuf};
use std::process::Command;
use std::{fs, io};

const HERE: &str = env!("CARGO_MANIFEST_DIR");
const MESSAGE: &str = "error: use of a disallowed method `";

fn read(path: &Path) -> String {
    fs::read_to_string(path).unwrap_or_else(|error| panic!("{}: {error}", path.display()))
}

fn shared() -> PathBuf {
    Path::new(HERE).join("../clippy.toml")
}

fn event_hubs() -> PathBuf {
    Path::new(HERE).join("../crates/spruit-eventhubs/clippy.toml")
}

fn envelopes() -> PathBuf {
    Path::new(HERE).join("../crates/spruit-envelopes/clippy.toml")
}

/// The calls in a clippy.toml, sorted. Each stands on a line of its own, in one form, so that none is passed over.
fn forbidden(settings: &Path) -> Vec<String> {
    let text = read(settings);
    let (_, list) = text
        .split_once("\ndisallowed-methods = [\n")
        .expect("a list");
    let (list, _) = list.split_once("\n]\n").expect("the end of the list");
    let entries = list
        .lines()
        .filter(|line| !line.trim_start().starts_with('#'));
    let mut calls: Vec<_> = entries
        .map(|line| {
            let entry = line.strip_prefix("  { path = \"").and_then(|rest| {
                let rest = rest.strip_suffix(" },")?;
                // For a call of a library that is not there with every feature.
                rest.strip_suffix(", allow-invalid = true")
                    .unwrap_or(rest)
                    .strip_suffix('"')
            });
            let parts = entry.and_then(|entry| entry.split_once("\", reason = \""));
            // A quotation mark in the reason would hide a second entry on the line.
            let parts = parts.filter(|(_, reason)| !reason.contains('"'));
            let (call, _) =
                parts.unwrap_or_else(|| panic!("not in the form of the others: {line}"));
            call.to_owned()
        })
        .collect();
    calls.sort();
    calls
}

/// Which crates forbid a call. Each of these groups is a function in `src/lib.rs`, and they stand there in this order. A crate that
/// forbids one group also forbids those before it.
#[derive(Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
enum Group {
    EveryCrate,
    CratesThatReadOutsideBytes,
    EventHubs,
}

/// A use in `src/lib.rs`: the call that its comment names, the comment's line, and its group.
struct Use {
    call: String,
    line: usize,
    group: Group,
}

fn uses() -> Vec<Use> {
    let text = read(&Path::new(HERE).join("src/lib.rs"));
    let mut group = Group::EveryCrate;
    let mut uses = Vec::new();
    for (line, text) in (1..).zip(text.lines()) {
        if text.starts_with("pub fn in_crates_that_read_outside_bytes") {
            group = Group::CratesThatReadOutsideBytes;
        } else if text.starts_with("pub fn in_spruit_eventhubs") {
            group = Group::EventHubs;
        }
        if let Some(call) = text.strip_prefix("    // ") {
            let call = call.to_owned();
            uses.push(Use { call, line, group });
        }
    }
    uses
}

/// Each call that Clippy reports on `src/lib.rs` with these settings, and its line. Any other error fails the test.
fn reported(settings: &Path, name: &str) -> Vec<(String, usize)> {
    let target = Path::new(HERE).join("target/proof").join(name);
    // Clippy does not look again at a crate that it has checked, although the list may have changed.
    match fs::remove_dir_all(&target) {
        Err(error) if error.kind() != io::ErrorKind::NotFound => {
            panic!("{}: {error}", target.display())
        }
        _ => {}
    }
    let output = Command::new(env!("CARGO"))
        .args([
            "clippy",
            "--locked",
            "--color",
            "never",
            "--message-format=short",
            "--target-dir",
        ])
        .arg(target)
        .args([
            "--",
            "-A",
            "clippy::all",
            "-D",
            "clippy::disallowed_methods",
        ])
        .current_dir(HERE)
        .env("CLIPPY_CONF_DIR", settings.parent().expect("a folder"))
        .output()
        .unwrap();
    let text = String::from_utf8(output.stderr).unwrap();
    assert!(!output.status.success(), "Clippy found nothing:\n{text}");
    let errors = text.lines().filter(|line| {
        (line.starts_with("error") || line.contains(": error"))
            && !line.starts_with("error: could not compile")
    });
    errors
        .map(|error| {
            // src/lib.rs:7:13: error: use of a disallowed method `std::thread::sleep`: the reason
            let parts = error.split_once(MESSAGE).and_then(|(place, rest)| {
                let place = place.replace('\\', "/");
                let line = place
                    .strip_prefix("src/lib.rs:")?
                    .split(':')
                    .next()?
                    .parse()
                    .ok()?;
                Some((rest.split_once('`')?.0.to_owned(), line))
            });
            parts.unwrap_or_else(|| panic!("another error:\n{text}"))
        })
        .collect()
}

/// Checks that the list and the uses name the same calls, and that Clippy reports each call at its own use.
fn check(settings: &Path, name: &str, last_group: Group) {
    let uses = uses();
    let forbidden = forbidden(settings);
    let mut used: Vec<_> = uses
        .iter()
        .filter(|x| x.group <= last_group)
        .map(|x| x.call.clone())
        .collect();
    used.sort();
    assert_eq!(forbidden, used, "in {}, and used", settings.display());
    let mut calls = Vec::new();
    for (call, line) in reported(settings, name) {
        let place = uses
            .iter()
            .rfind(|x| x.line < line)
            .expect("a comment above it");
        assert_eq!(call, place.call, "reported at line {line}, and named there");
        calls.push(call);
    }
    calls.sort();
    assert_eq!(calls, forbidden, "reported, and in {}", settings.display());
}

/// The versions of the storage library in a lock file.
fn storage_library(lock: &Path) -> Vec<String> {
    let text = read(lock);
    let after = text
        .split("name = \"azure_storage_blob\"\nversion = \"")
        .skip(1);
    after
        .map(|rest| rest.split('"').next().unwrap_or_default().to_owned())
        .collect()
}

/// Otherwise, the list would be tried on calls that the product no longer has.
#[test]
fn the_storage_library_is_the_one_of_the_product() {
    let ours = storage_library(&Path::new(HERE).join("Cargo.lock"));
    let of_the_product = storage_library(&Path::new(HERE).join("../Cargo.lock"));
    assert_eq!(ours.len(), 1);
    assert_eq!(ours, of_the_product, "raise the version in both");
}

#[test]
fn each_call_forbidden_in_every_crate_is_reported() {
    check(&shared(), "shared", Group::EveryCrate);
}

#[test]
fn each_call_forbidden_in_spruit_eventhubs_is_reported() {
    check(&event_hubs(), "eventhubs", Group::EventHubs);
}

#[test]
fn each_call_forbidden_in_spruit_envelopes_is_reported() {
    let last_group = Group::CratesThatReadOutsideBytes;
    check(&envelopes(), "envelopes", last_group);
}

/// The lines of a clippy.toml without its comments: the settings, and the entries of the list.
fn lines(settings: &Path) -> (Vec<String>, Vec<String>) {
    let text = read(settings);
    let lines = text
        .lines()
        .filter(|line| !line.trim_start().starts_with('#') && !line.is_empty());
    lines
        .map(str::to_owned)
        .partition(|line| !line.starts_with("  { path = "))
}

/// Clippy reads only the nearest settings, so a crate's own must repeat the shared ones.
#[test]
fn a_crate_with_its_own_settings_repeats_the_shared_ones() {
    let (shared_settings, shared_entries) = lines(&shared());
    for own in [envelopes(), event_hubs()] {
        let (own_settings, own_entries) = lines(&own);
        let own = own.display();
        assert_eq!(
            own_settings, shared_settings,
            "the settings in {own}, and the shared ones"
        );
        for entry in &shared_entries {
            assert!(own_entries.contains(entry), "{own} lacks {entry}");
        }
    }
}

/// Adds the settings files in this folder and those below it, under either of Clippy's names for one.
fn find_settings(folder: &Path, found: &mut Vec<PathBuf>) {
    for entry in fs::read_dir(folder).unwrap() {
        let path = entry.unwrap().path();
        let name = path.file_name().unwrap().to_str().unwrap();
        // On Windows and macOS, `Clippy.toml` is the same file.
        if ["clippy.toml", ".clippy.toml"]
            .iter()
            .any(|x| name.eq_ignore_ascii_case(x))
        {
            found.push(path);
        } else if path.is_dir() && name != "target" {
            find_settings(&path, found);
        }
    }
}

/// A new file would take the place of the shared one for the crates below it, and needs its own test here.
#[test]
fn there_is_no_other_settings_file() {
    let mut found = Vec::new();
    find_settings(&Path::new(HERE).join(".."), &mut found);
    found.sort();
    assert_eq!(found, [shared(), envelopes(), event_hubs()]);
}
