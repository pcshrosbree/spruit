//! Times, each rule of RFC 3339 by itself.

use super::is_time;

const YEARS_OF_28: [&str; 6] = ["2026", "2025", "1900", "2100", "2200", "0001"];
const YEARS_OF_29: [&str; 6] = ["2024", "2028", "2000", "2400", "0000", "0004"];

#[test]
fn each_month_has_its_days() {
    let days_of_february = YEARS_OF_28
        .map(|year| (year, 28))
        .into_iter()
        .chain(YEARS_OF_29.map(|year| (year, 29)));
    for (year, february) in days_of_february {
        let months = [31, february, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31];
        for month in 0..100_usize {
            let days = month.checked_sub(1).and_then(|place| months.get(place));
            for day in 0..100 {
                let is_good = days.is_some_and(|days| (1..=*days).contains(&day));
                let text = format!("{year}-{month:02}-{day:02}T00:00:00Z");
                assert_eq!(is_time(&text), is_good, "{text}");
            }
        }
    }
}

#[test]
fn hours_minutes_and_seconds_have_their_highest_values() {
    for value in 0..100 {
        for (text, highest) in [
            (format!("2026-04-10T{value:02}:00:00Z"), 23),
            (format!("2026-04-10T00:{value:02}:00Z"), 59),
            (format!("2026-04-10T00:00:{value:02}Z"), 59),
            (format!("2026-04-10T00:00:00+{value:02}:00"), 23),
            (format!("2026-04-10T00:00:00-00:{value:02}"), 59),
        ] {
            assert_eq!(is_time(&text), value <= highest, "{text}");
        }
    }
}

/// Another character at any place breaks this text: no digit is a mark, and no mark is a digit.
#[test]
fn each_place_has_its_kind_of_character() {
    let good = "2026-04-10T10:00:00.5+01:00";
    assert!(is_time(good));
    for (place, character) in good.char_indices() {
        for wrong in ["x", " ", "/", ":", "-", "\u{e9}", ""] {
            // The same character is no change, and the sign can also be a minus.
            if wrong.starts_with(character) || (character == '+' && wrong == "-") {
                continue;
            }
            let mut text = String::from(good);
            text.replace_range(place..=place, wrong);
            assert!(!is_time(&text), "{text}");
        }
    }
}

#[test]
fn a_fraction_has_one_digit_or_more() {
    for (end, is_good) in [
        (".0Z", true),
        (".12345678901234567890123456789+00:00", true),
        (".Z", false),
        (".+00:00", false),
        (".5", false),
        (".", false),
        (",5Z", false),
        (".5.5Z", false),
        (".5 Z", false),
    ] {
        let text = format!("2026-04-10T10:00:00{end}");
        assert_eq!(is_time(&text), is_good, "{text}");
    }
}

#[test]
fn an_offset_is_there_and_ends_the_text() {
    for (end, is_good) in [
        ("Z", true),
        ("z", false),
        ("-00:00", true),
        ("+23:59", true),
        ("", false),
        ("Z ", false),
        ("ZZ", false),
        ("+1:00", false),
        ("+0100", false),
        ("+01", false),
        ("+01:00Z", false),
        ("+01:00:00", false),
        ("01:00", false),
    ] {
        let text = format!("2026-04-10T10:00:00{end}");
        assert_eq!(is_time(&text), is_good, "{text}");
    }
}

#[test]
fn a_part_of_a_time_is_none() {
    for text in [
        "",
        "2026",
        "2026-04-10",
        "10:00:00Z",
        "2026-04-10T10:00Z",
        " 2026-04-10T10:00:00Z",
        "2026-04-10t10:00:00Z",
        "26-04-10T10:00:00Z",
        "12026-04-10T10:00:00Z",
    ] {
        assert!(!is_time(text), "{text}");
    }
}
