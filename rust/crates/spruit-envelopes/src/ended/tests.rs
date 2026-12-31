//! The form of `spruitended`, each rule of ENV-4 by itself. The shared cases show most of them too.

use std::fmt::Write as _;

use proptest::prelude::*;

use super::Statement;
use crate::RunName;
use crate::span::Span;

const OWN: &str = "0f8c1b6e5d2a47939e10c4b7a6f3d852";
const RUN: &str = "b7e4419d02c85f6aa3317c0e9bd64f28";
const OWN_OTHER: &str = "0f8c1b6e5d2a47939e10c4b7a6f3d853";
const GREATEST: i64 = i64::MAX;

/// In bytes, as ENV-4 says it.
const LONGEST_OF_THE_PAGE: usize = 5_708;

fn statement(text: &str) -> Option<Statement<'_>> {
    Statement::from_text(text, RunName::from_text(OWN).unwrap())
}

fn is_good(text: &str) -> bool {
    statement(text).is_some()
}

/// Whether one run with these numbers and ranges is good, behind `all`.
fn is_good_run(entries: &str) -> bool {
    is_good(&format!("all;{RUN},{entries}"))
}

fn runs(count: usize) -> String {
    let mut text = String::from("all");
    for run in 0..count {
        write!(text, ";{run:032x},7,7").unwrap();
    }
    text
}

/// `count` ranges of one number each, 2, 4, 6 and so on, behind the confirmed number 1.
fn ranges(count: usize) -> String {
    let mut text = String::from("1,99");
    for range in 1..=count {
        write!(text, ",{0}-{0}", 2 * range).unwrap();
    }
    text
}

#[test]
fn the_first_part_is_one_of_two_words() {
    for (first, good) in [
        ("all", true),
        ("more", true),
        ("ALL", false),
        ("", false),
        (" all", false),
    ] {
        assert_eq!(is_good(&format!("{first};{RUN},7,7")), good, "{first}");
    }
    assert!(!is_good(&format!("{RUN},7,7")));
}

#[test]
fn one_to_eight_runs_can_be_named() {
    for count in 1..=8 {
        assert!(is_good(&runs(count)), "{count}");
    }
    assert!(!is_good(&runs(0)));
    assert!(!is_good(&runs(9)));
    assert!(!is_good("more"));
}

#[test]
fn a_run_is_named_once_wherever_it_stands() {
    let other = "00000000000000000000000000000001";
    assert!(is_good(&format!("all;{RUN},7,7;{other},7,7")));
    assert!(!is_good(&format!("all;{RUN},7,7;{RUN},7,7")));
    assert!(!is_good(&format!("all;{RUN},7,7;{other},7,7;{RUN},8,8")));
}

#[test]
fn the_own_run_is_never_named() {
    assert!(!is_good(&format!("all;{OWN},7,7")));
    assert!(!is_good(&format!("all;{RUN},7,7;{OWN},7,7")));
}

#[test]
fn zero_to_sixteen_ranges_can_be_named() {
    for count in 1..=16 {
        assert!(is_good_run(&ranges(count)), "{count}");
    }
    assert!(!is_good_run(&ranges(17)));
}

#[test]
fn the_numbers_keep_their_order() {
    for (entries, good, about) in [
        ("0,1,1-1", true, "nothing is confirmed"),
        ("0,0", false, "the last number is 0"),
        ("8,7", false, "more is confirmed than was used"),
        ("7,7", true, "all is confirmed"),
        ("7,8", false, "8 is in no range"),
        ("7,7,8-8", false, "a range above the last number"),
        ("41,44,42-42", true, "the last number is known"),
        ("41,44,43-44", false, "42 is in no range"),
        (
            "41,44,41-42",
            false,
            "the range begins at the confirmed number",
        ),
        ("41,44,42-45", false, "the range ends above the last number"),
        ("41,49,42-43,45-45", true, "one number between two ranges"),
        ("41,49,42-43,44-45", false, "no number between two ranges"),
        ("41,49,42-45,44-47", false, "two ranges overlap"),
        ("41,49,42-42,46-45", false, "a later range falls"),
        (
            "41,49,42-42,48-48,45-45",
            false,
            "the higher one comes first",
        ),
        ("41,49,42-42,0-49", false, "a later range begins at 0"),
    ] {
        assert_eq!(is_good_run(entries), good, "{about}: {entries}");
    }
}

#[test]
fn the_greatest_number_is_no_edge_to_fall_over() {
    let below = GREATEST - 1;
    assert!(is_good_run(&format!("0,{GREATEST},1-{GREATEST}")));
    assert!(is_good_run(&format!(
        "{below},{GREATEST},{GREATEST}-{GREATEST}"
    )));
    assert!(is_good_run(&format!("{GREATEST},{GREATEST}")));
    assert!(!is_good_run(&format!(
        "{GREATEST},{GREATEST},{GREATEST}-{GREATEST}"
    )));
    assert!(!is_good_run("0,9223372036854775808,1-1"));
}

#[test]
fn each_entry_has_its_own_form() {
    for entries in [
        "",
        "7",
        "7,",
        ",7",
        "7,7,",
        "07,7",
        "7,07",
        "+7,7",
        "7,+7",
        "-7,7",
        " 7,7",
        "7,7 ",
        "7;7",
        "x,7",
        "0,7,1",
        "0,7,1-",
        "0,7,-1",
        "0,7,1-1-1",
        "0,7,01-1",
        "0,7,1-01",
        "0,7,1-1,",
        "0,7,1--1",
        "00,7,1-1",
    ] {
        assert!(!is_good_run(entries), "{entries}");
    }
}

#[test]
fn a_text_of_5708_bytes_is_looked_at_and_a_longer_one_is_not() {
    let longest = "a".repeat(LONGEST_OF_THE_PAGE);
    assert_eq!(super::if_short_enough(&longest), Some(longest.as_str()));
    let longer = format!("{longest}a");
    assert_eq!(super::if_short_enough(&longer), None);
}

/// The longest text: eight runs with 16 ranges each, and every number as long as the greatest.
#[test]
fn the_longest_text_has_the_length_of_the_page() {
    let mut text = String::from("more");
    let confirmed = GREATEST - 100;
    for run in 0..8 {
        write!(text, ";{run:032x},{confirmed},{GREATEST}").unwrap();
        for range in 0..16 {
            let start = confirmed + 1 + 2 * range;
            write!(text, ",{start}-{start}").unwrap();
        }
    }
    assert_eq!(text.len(), LONGEST_OF_THE_PAGE);
    assert!(is_good(&text));
}

/// A run as a statement has it: its name, the confirmed number, the last number, and the ranges.
type Named = (String, i64, i64, Vec<(i64, i64)>);

fn runs_in(statement: Statement<'_>) -> Vec<Named> {
    let runs = statement.runs().map(|ended| {
        let ranges = ended.uncertain().map(|Span { first, last }| (first, last));
        let name = ended.run.to_string();
        (name, ended.confirmed, ended.last, ranges.collect())
    });
    runs.collect()
}

#[test]
fn each_run_is_given_with_its_numbers_in_the_order_of_the_text() {
    let other = "00000000000000000000000000000001";
    let text = format!("all;{RUN},41,50,42-42,44-47;{other},7,7;{OWN_OTHER},0,1,1-1");
    let wanted = [
        (RUN.to_owned(), 41, 50, vec![(42, 42), (44, 47)]),
        (other.to_owned(), 7, 7, vec![]),
        (OWN_OTHER.to_owned(), 0, 1, vec![(1, 1)]),
    ];
    assert_eq!(runs_in(statement(&text).unwrap()), wanted);
}

#[test]
fn only_the_word_more_says_that_there_were_more_runs() {
    for (word, more) in [("all", false), ("more", true)] {
        let text = format!("{word};{RUN},7,7");
        assert_eq!(statement(&text).unwrap().has_more(), more);
    }
}

/// A run's part made by the rules, from the confirmed number and a pair for each range. The pair's first number says how many numbers the
/// range has beyond its first one. The second, at least 1, says how many known ones lie between this range and the next. Behind the last range, one
/// less follows, up to the last number, since that can be uncertain itself.
fn made_part(confirmed: i64, ranges: &[(i64, i64)]) -> String {
    let mut text = String::new();
    let mut before = confirmed;
    for (index, (more, known)) in ranges.iter().enumerate() {
        let start = before + 1;
        let end = start + more;
        write!(text, ",{start}-{end}").unwrap();
        before = if index + 1 == ranges.len() {
            end + known - 1
        } else {
            end + known
        };
    }
    // Without a range, everything is confirmed, and at least one number was used.
    let confirmed = if ranges.is_empty() {
        confirmed.max(1)
    } else {
        confirmed
    };
    let last = before.max(1);
    format!("{confirmed},{last}{text}")
}

proptest! {
    /// Every text that is made by the rules is good. The rules on the numbers of one run depend on each other, so random numbers
    /// find what a few cases do not. Numbers up to about 2^41, 0 to 16 ranges, 1 to 8 runs.
    #[test]
    fn a_text_made_by_the_rules_is_good(
        word in prop::sample::select(vec!["all", "more"]),
        parts in prop::collection::vec(
            (0..1_i64 << 40, prop::collection::vec((0..1_i64 << 32, 1..1_i64 << 32), 0..=16)),
            1..=8,
        ),
    ) {
        let mut text = String::from(word);
        for (run, (confirmed, ranges)) in parts.iter().enumerate() {
            write!(text, ";{run:032x},{}", made_part(*confirmed, ranges)).unwrap();
        }
        prop_assert!(is_good(&text), "{text}");
        let runs = runs_in(statement(&text).unwrap());
        prop_assert_eq!(runs.len(), parts.len());
        // Written down again, what it gives is the text.
        let mut again = String::from(word);
        for (name, confirmed, last, ranges) in runs {
            write!(again, ";{name},{confirmed},{last}").unwrap();
            for (first, last) in ranges {
                write!(again, ",{first}-{last}").unwrap();
            }
        }
        prop_assert_eq!(again, text);
    }

    /// No text of the format's own characters makes it panic. Such texts get further than wholly random ones. Up to 160 random characters.
    #[test]
    fn no_text_makes_it_panic(rest in "[0-9a-f,;-]{0,160}") {
        is_good(&rest);
        is_good_run(&rest);
    }
}
