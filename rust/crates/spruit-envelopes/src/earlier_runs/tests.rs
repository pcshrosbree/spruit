//! The text about earlier runs, against the function that reads it.

use proptest::prelude::*;

use super::{Before, EarlierRun, text};
use crate::RunName;
use crate::ended::Statement;

const OWN: &str = "0f8c1b6e5d2a47939e10c4b7a6f3d852";

fn run_of(name: u128, confirmed: i64, last: i64) -> EarlierRun {
    EarlierRun {
        run: RunName::from_text(&format!("{name:032x}")).unwrap(),
        confirmed,
        last,
    }
}

fn runs(count: u128) -> Vec<EarlierRun> {
    (1..=count).map(|name| run_of(name, 7, 7)).collect()
}

/// The names in a text, in their order.
fn names(text: &str) -> Vec<u128> {
    let parts = text.split(';').skip(1);
    parts
        .map(|part| u128::from_str_radix(part.split(',').next().unwrap(), 16).unwrap())
        .collect()
}

#[test]
fn without_a_run_there_is_no_text() {
    assert_eq!(text(&[], Before::Nothing), None);
    assert_eq!(text(&[], Before::More), None);
}

#[test]
fn each_way_to_end_has_its_entries() {
    let name = "00000000000000000000000000000001";
    for (confirmed, last, entries) in [
        (7, 7, "7,7"),
        (6, 7, "6,7,7-7"),
        (0, 3, "0,3,1-3"),
        (
            i64::MAX,
            i64::MAX,
            "9223372036854775807,9223372036854775807",
        ),
        (
            i64::MAX - 1,
            i64::MAX,
            "9223372036854775806,9223372036854775807,9223372036854775807-9223372036854775807",
        ),
    ] {
        let text = text(&[run_of(1, confirmed, last)], Before::Nothing);
        assert_eq!(text.unwrap(), format!("all;{name},{entries}"));
    }
}

#[test]
fn eight_runs_are_all_and_of_nine_the_latest_eight_are_named() {
    let eight = text(&runs(8), Before::Nothing).unwrap();
    assert!(eight.starts_with("all;"));
    assert_eq!(names(&eight), Vec::from_iter(1..=8));
    let nine = text(&runs(9), Before::Nothing).unwrap();
    assert!(nine.starts_with("more;"));
    assert_eq!(names(&nine), Vec::from_iter(2..=9));
}

#[test]
fn it_says_that_others_ended_before() {
    let text = text(&runs(2), Before::More).unwrap();
    assert!(text.starts_with("more;"));
    assert_eq!(names(&text), [1, 2]);
}

proptest! {
    /// Whatever the runs are, the reader finds the form good. The rules on the numbers depend on each other, so random numbers find what
    /// a few cases do not. 1 to 12 runs with any numbers.
    #[test]
    fn the_reader_takes_every_text(
        numbers in prop::collection::vec((0..=i64::MAX, 1..=i64::MAX), 1..=12),
        before in prop::sample::select(vec![Before::Nothing, Before::More]),
    ) {
        let runs: Vec<_> = (1..)
            .zip(numbers)
            .map(|(name, (confirmed, last))| run_of(name, confirmed.min(last), last))
            .collect();
        let text = text(&runs, before).unwrap();
        let own = RunName::from_text(OWN).unwrap();
        prop_assert!(Statement::from_text(&text, own).is_some(), "{}", text);
    }
}
