//! The greatest numbers, where a step up or down could leave the numbers of 64 bits, and the places of a range in a hole.

use super::{Answer, GREATEST, Reader, given_up, missing, name, named, naming, not_checked, plain};

#[test]
fn the_greatest_number_can_be_the_first_one_seen() {
    let mut reader = Reader::new();
    let event = plain(1, GREATEST, GREATEST - 1);
    reader.expect(&event, &[not_checked(1, 1, GREATEST - 1)]);
    assert_eq!(reader.give(&event), Answer::CameBefore);
    assert_eq!(reader.findings, []);
    // In the middle of a hole that covers nearly all numbers, and then at both of its ends.
    for number in [GREATEST / 2, 1, GREATEST - 1] {
        reader.expect(&plain(1, number, 0), &[]);
    }
    assert_eq!(reader.run(1).holes().len(), 2);
}

#[test]
fn everything_up_to_the_greatest_number_can_be_missing() {
    let mut reader = Reader::new();
    reader.expect(&plain(1, 1, 0), &[]);
    let event = plain(1, GREATEST, GREATEST - 1);
    reader.expect(&event, &[missing(1, 2, GREATEST - 1)]);
    assert_eq!(reader.run(1).reported(), GREATEST - 1);
}

/// The greatest number itself is in a hole here, and is then reported. Nothing comes after it, and nothing is reported twice.
#[test]
fn the_greatest_number_can_be_given_up_and_still_arrive() {
    let mut reader = Reader::new();
    reader.expect(&plain(1, 1, 0), &[]);
    let says = named(1, GREATEST - 1, GREATEST, &[(GREATEST, GREATEST)]);
    let findings = [missing(1, 2, GREATEST - 1), given_up(1, GREATEST, GREATEST)];
    reader.expect(&naming(2, says.clone()), &findings);
    reader.expect(&naming(3, says), &[]);
    reader.expect(&plain(1, GREATEST, GREATEST - 1), &[]);
    assert_eq!(reader.give(&plain(1, GREATEST, 0)), Answer::CameBefore);
}

#[test]
fn a_run_with_the_greatest_number_can_be_named_and_not_held() {
    let mut reader = Reader::new();
    let says = named(1, GREATEST, GREATEST, &[]);
    reader.expect(&naming(2, says), &[not_checked(1, 1, GREATEST)]);
    reader.expect(&plain(1, GREATEST, GREATEST - 1), &[]);
}

/// The lowest hole reaches up to the number before the last two.
#[test]
fn a_hole_below_the_greatest_number_can_be_given_up() {
    let mut reader = Reader::with_limits(1, 10);
    reader.expect(&plain(1, 1, 0), &[]);
    reader.expect(&plain(1, GREATEST - 2, 0), &[]);
    let findings = [not_checked(1, 2, GREATEST - 3)];
    reader.expect(&plain(1, GREATEST, 0), &findings);
    assert_eq!(reader.run(1).first(), GREATEST - 2);
    assert_eq!(reader.give(&plain(1, GREATEST - 3, 0)), Answer::CannotTell);
    assert_eq!(reader.give(&plain(1, GREATEST - 2, 0)), Answer::CameBefore);
}

/// The holes are 2 to 10 and 12 to 20. Each case has the ranges of the statement and what it finds.
#[test]
fn uncertain_ranges_and_holes_can_overlap_in_each_way() {
    let (gone, lost) = (
        |first, last| given_up(1, first, last),
        |first, last| missing(1, first, last),
    );
    for (confirmed, uncertain, findings) in [
        (1, vec![(2, 20)], vec![gone(2, 10), gone(12, 20)]),
        (1, vec![(2, 2)], vec![gone(2, 2), lost(3, 10), lost(12, 20)]),
        (
            4,
            vec![(5, 6), (8, 8)],
            vec![
                lost(2, 4),
                gone(5, 6),
                lost(7, 7),
                gone(8, 8),
                lost(9, 10),
                lost(12, 20),
            ],
        ),
        (
            8,
            vec![(9, 13)],
            vec![lost(2, 8), gone(9, 10), gone(12, 13), lost(14, 20)],
        ),
        (
            10,
            vec![(11, 11), (20, 20)],
            vec![lost(2, 10), lost(12, 19), gone(20, 20)],
        ),
        (
            9,
            vec![(10, 12)],
            vec![lost(2, 9), gone(10, 10), gone(12, 12), lost(13, 20)],
        ),
    ] {
        let mut reader = Reader::new();
        for number in [1, 11, 21] {
            reader.expect(&plain(1, number, 0), &[]);
        }
        let says = named(1, confirmed, 21, &uncertain);
        reader.expect(&naming(2, says), &findings);
        // 21 has arrived, so nothing is left to say.
        assert_eq!(reader.run(1).reported(), 21);
    }
}

/// Only the numbers above those that were reported count, and only those that the statement covers.
#[test]
fn a_statement_reports_only_what_is_new_and_not_above_its_last_number() {
    let mut reader = Reader::new();
    for number in [1, 11] {
        reader.expect(&plain(1, number, 0), &[]);
    }
    reader.expect(&plain(1, 12, 4), &[missing(1, 2, 4)]);
    let says = named(1, 2, 8, &[(3, 6)]);
    reader.expect(&naming(2, says), &[given_up(1, 5, 6), missing(1, 7, 8)]);
    assert_eq!((reader.run(1).reported(), reader.run(1).highest()), (8, 12));
    reader.expect(&plain(1, 13, 12), &[missing(1, 9, 10)]);
    assert_eq!(reader.run(1).name, name(1));
}
