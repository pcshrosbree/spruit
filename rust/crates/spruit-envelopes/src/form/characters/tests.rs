//! The characters and the texts that a writer refuses, each at its edges.

use proptest::prelude::*;

use super::{has_above_the_basic_plane, has_forbidden, reads_as_an_error};

/// The definition of the page for one code point.
fn is_forbidden(point: u32) -> bool {
    let is_control = point <= 0x1F || (0x7F..=0x9F).contains(&point);
    let is_in_the_middle = (0xFDD0..=0xFDEF).contains(&point);
    is_control || is_in_the_middle || point % 0x1_0000 >= 0xFFFE
}

/// Also those of the planes above, so that this reason comes before `AboveTheBasicPlane`.
#[test]
fn each_character_is_judged_as_the_page_says() {
    for character in '\0'..=char::MAX {
        let point = u32::from(character);
        let text = String::from(character);
        assert_eq!(has_forbidden(&text), is_forbidden(point), "{point:x}");
        assert_eq!(
            has_above_the_basic_plane(&text),
            point > 0xFFFF,
            "{point:x}"
        );
    }
}

#[test]
fn a_character_counts_wherever_it_stands() {
    for text in ["\u{1}ab", "a\u{1}b", "ab\u{1}"] {
        assert!(has_forbidden(text), "{text:?}");
    }
    for text in ["\u{1F600}ab", "a\u{1F600}b", "ab\u{1F600}"] {
        assert!(has_above_the_basic_plane(text), "{text:?}");
    }
    assert!(!has_forbidden(""));
    assert!(!has_above_the_basic_plane(""));
}

#[test]
fn three_texts_read_as_an_error() {
    for (text, is_error) in [
        ("x cannot be converted to an Avro type", true),
        (" cannot be converted to an Avro type", true),
        ("cannot be converted to an Avro type", false),
        ("x cannot be converted to an Avro type ", false),
        ("x cannot be converted to an avro type", false),
        ("0001-01-01T00:00:00.0000000", true),
        ("9999-12-31T23:59:59.9999999", true),
        (" 0001-01-01T00:00:00.0000000", false),
        ("9999-12-31T23:59:59.9999999Z", false),
        ("0001-01-01T00:00:00", false),
        ("", false),
    ] {
        assert_eq!(reads_as_an_error(text), is_error, "{text:?}");
    }
}

proptest! {
    /// In a longer text, one wrong character is enough, and none is found where none is. Random texts mix characters of every length in
    /// UTF-8. Up to about 100 characters.
    #[test]
    fn a_text_is_as_bad_as_its_worst_character(text in any::<String>()) {
        prop_assert_eq!(has_forbidden(&text), text.chars().any(|character| is_forbidden(character.into())));
        prop_assert_eq!(has_above_the_basic_plane(&text), text.chars().any(|character| character.len_utf8() == 4));
    }
}
