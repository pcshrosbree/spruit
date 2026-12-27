//! Each bound of a page: what just fits, and one more.

use super::server::{entry, page};
use crate::storage::Unusable;
use crate::storage::page_bounds::{LONGEST_TAG, MOST_DEPTH, MOST_ENTRIES, MOST_PARTS, check};

#[test]
fn a_page_may_have_a_thousand_entries() {
    let entries = |count| page(&entry("a", "").repeat(count), "");
    assert_eq!(check(&entries(MOST_ENTRIES)), Ok(()));
    assert_eq!(check(&entries(MOST_ENTRIES + 1)), Err(Unusable::TooLarge));
    // However they are written.
    for entry in ["<Blob/>", "<x:Blob/>", "<x:Blob></x:Blob>"] {
        let page = page(&entry.repeat(MOST_ENTRIES + 1), "");
        assert_eq!(check(&page), Err(Unusable::TooLarge), "{entry}");
    }
}

#[test]
fn tags_texts_and_attributes_are_parts() {
    // The outer tag has two. A tag of one part fills up what is left, or goes one beyond.
    let room = MOST_PARTS - 2;
    let filled = |part: &str, count: usize, more: usize| {
        let (parts, rest) = (
            part.repeat(room / count),
            "<b/>".repeat(room % count + more),
        );
        format!("<a>{parts}{rest}</a>").into_bytes()
    };
    for (part, count) in [
        ("<b/>", 1),
        ("<b></b>", 2),
        ("<b/>text", 2),
        ("<b c='' d=''/>", 3),
    ] {
        assert_eq!(check(&filled(part, count, 0)), Ok(()), "{part}");
        assert_eq!(
            check(&filled(part, count, 1)),
            Err(Unusable::TooLarge),
            "{part}"
        );
    }
}

#[test]
fn a_text_with_many_references_is_one_part() {
    let beside = |tags: usize| {
        let (tags, text) = ("<b/>".repeat(tags), "&amp;b".repeat(MOST_PARTS));
        format!("<a>{tags}{text}</a>").into_bytes()
    };
    // The outer tag has two, and the text is one.
    assert_eq!(check(&beside(MOST_PARTS - 3)), Ok(()));
    assert_eq!(check(&beside(MOST_PARTS - 2)), Err(Unusable::TooLarge));
}

#[test]
fn tags_may_be_nested_sixteen_deep() {
    let nested = |depth| format!("{}{}", "<a>".repeat(depth), "</a>".repeat(depth)).into_bytes();
    assert_eq!(check(&nested(MOST_DEPTH)), Ok(()));
    assert_eq!(check(&nested(MOST_DEPTH + 1)), Err(Unusable::TooLarge));
    // An empty tag is one level too.
    let around = |inner: &str| {
        let (open, close) = ("<a>".repeat(MOST_DEPTH - 1), "</a>".repeat(MOST_DEPTH - 1));
        format!("{open}{inner}{close}").into_bytes()
    };
    assert_eq!(check(&around("<b/><b/>")), Ok(()));
    assert_eq!(check(&around("<b><c/></b>")), Err(Unusable::TooLarge));
    // Only what is open counts.
    let beside = format!("<a>{}</a>", "<b></b>".repeat(MOST_DEPTH));
    assert_eq!(check(beside.as_bytes()), Ok(()));
}

#[test]
fn a_tag_may_have_64_kilobytes() {
    let tag = |length: usize| format!("<{}/>", "a".repeat(length)).into_bytes();
    assert_eq!(check(&tag(LONGEST_TAG)), Ok(()));
    assert_eq!(check(&tag(LONGEST_TAG + 1)), Err(Unusable::TooLarge));
}

#[test]
fn what_is_no_xml_is_no_listing() {
    assert_eq!(check(b"<a></b>"), Err(Unusable::Unexpected));
}
