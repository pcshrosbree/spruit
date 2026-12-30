//! What a program can do with the name of a run.

use std::collections::HashSet;

use super::RunName;

const TEXT: &str = "0f8c1b6e5d2a47939e10c4b7a6f3d852";

#[test]
fn it_prints_as_it_stands_in_the_event() {
    for text in [
        TEXT,
        "00000000000000000000000000000000",
        "ffffffffffffffffffffffffffffffff",
    ] {
        let run = RunName::from_text(text).unwrap();
        assert_eq!(run.to_string(), text);
        assert_eq!(run.to_text().as_str(), text);
        assert_eq!(format!("{run:?}"), format!("RunName({text})"));
    }
}

#[test]
fn names_are_equal_if_their_texts_are() {
    let run = RunName::from_text(TEXT).unwrap();
    let again = RunName::from_text(&String::from(TEXT)).unwrap();
    assert_eq!(run, again);
    let mut seen = HashSet::from([run]);
    assert!(!seen.insert(again));
    // One name for each digit that can differ.
    for place in 0..TEXT.len() {
        let mut other = String::from(TEXT);
        let digit = if &TEXT[place..=place] == "0" {
            "1"
        } else {
            "0"
        };
        other.replace_range(place..=place, digit);
        let other = RunName::from_text(&other).unwrap();
        assert_ne!(run, other);
        assert!(seen.insert(other), "{place}");
    }
}

#[test]
fn a_name_has_32_digits() {
    for text in ["", &TEXT[1..], &format!("0{TEXT}"), &TEXT.to_uppercase()] {
        assert_eq!(RunName::from_text(text), None, "{text}");
    }
}
