//! The storage by itself: what it finds, and that nothing of an earlier event stays.

use proptest::prelude::*;

use super::AttributeStorage;

const LONG: [(&str, &str); 4] = [("b", ""), ("subject", ""), ("b", ""), ("subject", "")];

#[test]
fn it_finds_the_lowest_name_that_comes_twice() {
    for (attributes, name) in [
        (vec![], None),
        (vec![("a", "")], None),
        (vec![("b", ""), ("a", "")], None),
        (vec![("a", "x"), ("a", "y")], Some("a")),
        (
            vec![("c", ""), ("b", ""), ("a", ""), ("c", ""), ("b", "")],
            Some("b"),
        ),
        (
            vec![("b", ""), ("c", ""), ("b", ""), ("a", ""), ("c", "")],
            Some("b"),
        ),
    ] {
        let found = AttributeStorage::default().first_repeated(&attributes);
        assert_eq!(found, name, "{attributes:?}");
    }
}

/// If a place of the longer event stayed, it would stand there a second time, and its name would seem to come twice.
#[test]
fn nothing_stays_of_a_longer_event() {
    let mut storage = AttributeStorage::default();
    for short in [&[][..], &[("a", "")], &[("a", ""), ("b", "")]] {
        assert_eq!(storage.first_repeated(&LONG), Some("b"));
        assert_eq!(storage.first_repeated(short), None, "{short:?}");
        storage.names_with_prefix(&LONG);
        let names = short.iter().map(|(name, _)| format!("cloudEvents:{name}"));
        assert_eq!(storage.names_with_prefix(short), String::from_iter(names));
    }
}

proptest! {
    /// It finds what counting each name finds, whatever the storage was used for before. Few letters give many equal names, and more than 20
    /// of them make the library sort in another way than a short list. Two lists of up to 60 names each.
    #[test]
    fn it_agrees_with_counting(
        before in prop::collection::vec("[ab]{0,4}", 0..60),
        names in prop::collection::vec("[ab]{0,4}", 0..60),
    ) {
        let before: Vec<_> = before.iter().map(|name| (name.as_str(), "")).collect();
        let attributes: Vec<_> = names.iter().map(|name| (name.as_str(), "")).collect();
        let count = |wanted: &str| attributes.iter().filter(|(name, _)| *name == wanted).count();
        let repeated = attributes.iter().map(|(name, _)| *name).filter(|name| count(name) > 1);
        let expected = repeated.min();
        let mut storage = AttributeStorage::default();
        storage.first_repeated(&before);
        prop_assert_eq!(storage.first_repeated(&attributes), expected);
    }
}
