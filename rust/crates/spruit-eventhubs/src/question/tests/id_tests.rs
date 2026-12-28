//! The `id` of an answer where the shared cases do not show a rule by itself.

use super::super::PartitionQuestion;
use super::super::id::is_about;
use super::ASKED;

const PATH: &str = "/h/consumergroups/g/partitions/0";

#[test]
fn a_scheme_and_a_host_can_be_any_but_have_only_what_the_form_allows() {
    for start in ["https://n", "s b://n:1", "%://[::1]", "x://\u{e9}"] {
        assert!(is_about(&format!("{start}{PATH}"), &ASKED), "{start}");
    }
    for start in [
        "a:b://n",
        "a/b://n",
        "a#b://n",
        "://n",
        "https://n#",
        "https://#",
        "https:/n",
    ] {
        assert!(!is_about(&format!("{start}{PATH}"), &ASKED), "{start}");
    }
}

/// Bytes that are not UTF-8 are no name, also not the one with the sign for such bytes.
#[test]
fn a_name_that_is_not_utf8_is_another_one() {
    let question = PartitionQuestion {
        hub: "\u{fffd}",
        ..ASKED
    };
    for (written, is_it) in [("\u{fffd}", true), ("%EF%bf%BD", true), ("%ff", false)] {
        let id = format!("https://n/{written}/consumergroups/g/partitions/0");
        assert_eq!(is_about(&id, &question), is_it, "{written}");
    }
}

/// Only A to Z have a second form. The sign for kelvin is another character than `k`.
#[test]
fn other_letters_count_as_they_are() {
    let question = PartitionQuestion {
        hub: "k\u{e9}",
        ..ASKED
    };
    for (written, is_it) in [
        ("K\u{e9}", true),
        ("k\u{c9}", false),
        ("\u{212a}\u{e9}", false),
    ] {
        let id = format!("https://n/{written}/consumergroups/g/partitions/0");
        assert_eq!(is_about(&id, &question), is_it, "{written}");
    }
}

/// The partition is one text. Only its percent-encoding is undone.
#[test]
fn a_partition_has_to_be_the_same_text() {
    let question = PartitionQuestion {
        partition: "A",
        ..ASKED
    };
    for (written, is_it) in [("A", true), ("%41", true), ("a", false), ("%61", false)] {
        let id = format!("https://n/h/consumergroups/g/partitions/{written}");
        assert_eq!(is_about(&id, &question), is_it, "{written}");
    }
}

#[test]
fn the_two_words_are_written_exactly_so() {
    for (groups, partitions) in [
        ("ConsumerGroups", "partitions"),
        ("consumergroups", "Partitions"),
        ("consumergroups", "%70artitions"),
    ] {
        let id = format!("https://n/h/{groups}/g/{partitions}/0");
        assert!(!is_about(&id, &ASKED), "{id}");
    }
}
