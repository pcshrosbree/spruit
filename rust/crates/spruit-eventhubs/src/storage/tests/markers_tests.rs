//! Which markers of a list are noticed if they come again (decision 0135).

use crate::storage::marker::Marker;
use crate::storage::markers::Markers;

/// At which of these markers the list is noticed to lead back, counted from zero, if so many fingerprints are kept.
fn noticed(most_fingerprints: usize, names: &[&str]) -> Option<usize> {
    let mut markers = Markers::new(most_fingerprints);
    (names.iter()).position(|name| markers.comes_again(&Marker::of((*name).to_owned()).unwrap()))
}

#[test]
fn each_marker_of_the_first_pages_is_known_for_good() {
    let names = ["a", "b", "c", "x", "y", "z", "v", "w"];
    for first in ["a", "b", "c"] {
        let with_one_again = [&names[..], &[first]].concat();
        assert_eq!(noticed(3, &with_one_again), Some(8), "{first}");
    }
    assert_eq!(noticed(3, &names), None);
}

/// Behind the third page, those of the pages 4, 5, 7, 11 and 19 are remembered, each until the next one.
#[test]
fn of_the_later_pages_one_marker_at_a_time_is_known() {
    let names: Vec<String> = (1..=30).map(|page| format!("page {page}")).collect();
    let names: Vec<&str> = names.iter().map(String::as_str).collect();
    for (so_many, known) in [
        (4, 4),
        (5, 5),
        (6, 5),
        (7, 7),
        (10, 7),
        (11, 11),
        (18, 11),
        (19, 19),
        (30, 19),
    ] {
        for page in 4..=so_many {
            let with_one_again = [&names[..so_many], &[names[page - 1]]].concat();
            let expected = (page == known).then_some(so_many);
            assert_eq!(noticed(3, &with_one_again), expected, "{so_many}, {page}");
        }
    }
}

/// However long it is and wherever it begins, if it stays the same.
#[test]
fn every_circle_ends() {
    for before in 0..12 {
        for length in 1..12 {
            let names: Vec<String> = (0..200)
                .map(|page: usize| {
                    page.checked_sub(before)
                        .map_or(page, |inside| before + inside % length)
                })
                .map(|page| format!("page {page}"))
                .collect();
            let names: Vec<&str> = names.iter().map(String::as_str).collect();
            assert!(noticed(3, &names).is_some(), "{before}, {length}");
        }
    }
}
