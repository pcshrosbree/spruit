//! The table alone, with homes that the test chooses. Real homes are as good as random, so events would seldom bring long rows of places.

use proptest::prelude::*;

use crate::check::repeats::places::Places;

/// So few that rows of places run into each other, and round the end of the table.
const ROOM: usize = 8;
const HOMES_NEAR_THE_END: std::ops::Range<u16> = 12..19;

proptest! {
    /// The table finds what a plain list has, and nothing else, after any additions and removals. And each entry can be reached from its home:
    /// no vacant place lies between. Random orders matter, since a removal goes wrong only for some rows of homes.
    #[test]
    fn it_finds_what_a_plain_list_has(
        changes in prop::collection::vec((HOMES_NEAR_THE_END, any::<prop::sample::Index>(), any::<bool>()), 1..60),
    ) {
        let mut places = Places::new();
        places.grow(ROOM);
        let mut plain: Vec<(u16, u16)> = Vec::new();
        for (position, (home, index, is_removal)) in (0..).zip(changes) {
            if plain.len() == ROOM || is_removal && !plain.is_empty() {
                let (home, position) = *index.get(&plain);
                plain.retain(|entry| *entry != (home, position));
                places.remove(home, position);
            } else {
                places.insert(home, position);
                plain.push((home, position));
            }
            let mut entries: Vec<_> = places.entries().iter().map(|entry| (entry.0, entry.1)).collect();
            entries.sort_unstable();
            plain.sort_unstable();
            prop_assert_eq!(&entries, &plain);
            for (home, position) in &plain {
                prop_assert_eq!(places.find(*home, |place| place == *position), Some(*position));
            }
        }
    }
}

/// What isn't there stays as it is: another position with the same home, and the same position with another home.
#[test]
fn a_removal_of_what_is_not_there_changes_nothing() {
    let mut places = Places::new();
    places.grow(ROOM);
    places.insert(3, 5);
    places.remove(3, 6);
    places.remove(4, 5);
    assert_eq!(places.entries(), [(3, 5, 0)]);
}

/// Two homes can begin in one place. Then a search asks only about those with its own home.
#[test]
fn a_search_passes_over_another_home() {
    let mut places = Places::new();
    places.grow(ROOM);
    places.insert(3 + 2 * ROOM as u16, 5);
    places.insert(3, 6);
    assert_eq!(places.find(3, |_| true), Some(6));
}

#[test]
fn growing_keeps_the_entries() {
    let mut places = Places::new();
    assert_eq!(places.find(1, |_| true), None);
    places.grow(2);
    // In four places, both have the same home.
    places.insert(1, 0);
    places.insert(5, 1);
    assert_eq!(places.entries(), [(1, 0, 0), (5, 1, 1)]);
    places.grow(4);
    assert_eq!(places.entries(), [(1, 0, 0), (5, 1, 0)]);
}
