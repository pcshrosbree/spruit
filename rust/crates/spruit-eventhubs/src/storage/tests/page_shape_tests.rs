//! Each rule that makes a page a listing. Every page here differs in one thing from a sound one.

use super::asking::{Tries, ask, request, sender, why_not};
use super::server::{Server, answer, one_file};
use crate::retry::TryResult;
use crate::storage::Unusable;
use crate::storage::list_page::WhichPage;
use crate::storage::page_shape::check;

const ENTRY: &str = "<Blob><Name>a</Name><Properties><Content-Length>7</Content-Length><Etag>e</Etag>\
                     <AccessTier>Hot</AccessTier></Properties></Blob>";

/// A sound listing with one entry, in which `old` is replaced by `new`.
fn listing_with(old: &str, new: &str) -> String {
    let sound = format!(
        "<?xml version=\"1.0\" encoding=\"utf-8\"?><EnumerationResults ContainerName=\"c\"><Prefix>p</Prefix>\
         <Blobs>{ENTRY}</Blobs><NextMarker>m</NextMarker></EnumerationResults>"
    );
    assert_eq!(sound.matches(old).count(), 1, "{old}");
    sound.replace(old, new)
}

#[track_caller]
fn is_a_listing(page: &str) {
    assert_eq!(check(page.as_bytes()), Ok(()), "{page}");
}

#[track_caller]
fn is_none(page: &str) {
    assert_eq!(check(page.as_bytes()), Err(Unusable::Unexpected), "{page}");
}

#[test]
fn what_storage_writes_is_a_listing() {
    is_a_listing(&listing_with("<Prefix>", "<Prefix>"));
    is_a_listing(str::from_utf8(&one_file()).unwrap());
    // Without an entry, and without what an entry may lack.
    is_a_listing(&listing_with(ENTRY, ""));
    is_a_listing(&listing_with("<Etag>e</Etag>", ""));
    is_a_listing("<EnumerationResults><Blobs/></EnumerationResults>");
    // White space between the elements, and a comment.
    is_a_listing(&listing_with("<Blobs>", "\r\n\t <!-- c --><Blobs> "));
    is_a_listing(&listing_with(
        "</EnumerationResults>",
        "</EnumerationResults>\n",
    ));
    // A text may hold references.
    is_a_listing(&listing_with("<Name>a", "<Name>a&amp;<![CDATA[b]]>"));
}

#[test]
fn an_element_that_spruit_does_not_know_is_no_fault() {
    let new = "<New a=\"b\"><Etag/>text<Name/><Properties><EnumerationResults/></Properties></New>";
    for before in ["<Prefix>", "<Name>", "<Etag>"] {
        is_a_listing(&listing_with(before, &format!("{new}{before}")));
    }
    // But in the list, there are only entries.
    is_none(&listing_with("<Blobs>", &format!("<Blobs>{new}")));
}

#[test]
fn only_characters_of_xml_stand_in_a_listing() {
    // In a name, in an element that Spruit does not know, and in an attribute.
    let places: [fn(&str) -> String; 3] = [
        |text| listing_with("<Name>a", &format!("<Name>{text}")),
        |text| listing_with("<Prefix>p", &format!("<Prefix>{text}")),
        |text| listing_with("\"c\"", &format!("\"{text}\"")),
    ];
    for place in places {
        for text in [
            "\t",
            "&#9;",
            "&#x20;",
            "\u{7f}",
            "\u{fffd}",
            "&#x10000;",
            "\u{10ffff}",
            "&lt;&#65;",
        ] {
            is_a_listing(&place(text));
        }
        for text in [
            "\u{1}",
            "\u{c}",
            "\u{1f}",
            "\u{fffe}",
            "\u{ffff}",
            "&#1;",
            "&#x1F;",
            "&#xFFFE;",
            "&#65535;",
            "&#0;",
            "&#xD800;",
            "a&lt;&#1;",
        ] {
            is_none(&place(text));
        }
    }
    is_none(&listing_with("<Name>a", "<Name><![CDATA[\u{1}]]>"));
    is_none(&listing_with("<Blobs>", "<!-- \u{1} --><Blobs>"));
    // Neither writes a character by its number.
    is_a_listing(&listing_with("<Name>a", "<Name><![CDATA[&#1;]]>"));
    is_a_listing(&listing_with("<Blobs>", "<!-- &#1; --><Blobs>"));
    // Storage writes a name with such a character in another form.
    is_a_listing(&listing_with("<Name>a", "<Name Encoded=\"true\">a%01"));
}

#[test]
fn the_outermost_element_is_a_listing_and_stands_alone() {
    is_none("");
    is_none("<html><body>Please sign in</body></html>");
    is_none("<Error><Code>ServerBusy</Code></Error>");
    let sound = "<EnumerationResults><Blobs/></EnumerationResults>";
    is_none(&format!("{sound}{sound}"));
    is_none(&format!("{sound}<More/>"));
    // It has its end.
    is_none("<EnumerationResults><Blobs/>");
}

#[test]
fn a_listing_has_one_list() {
    is_none("<EnumerationResults/>");
    is_none("<EnumerationResults><NextMarker/></EnumerationResults>");
    is_none(&listing_with("<Blobs>", "<Blobs/><Blobs>"));
}

#[test]
fn an_entry_has_one_name_and_one_group_of_properties() {
    is_none(&listing_with("<Name>a</Name>", ""));
    is_none(&listing_with(
        "<Name>a</Name>",
        "<Name>a</Name><Name>b</Name>",
    ));
    is_none(&listing_with(ENTRY, "<Blob><Name>a</Name></Blob>"));
    is_none(&listing_with("<Properties>", "<Properties/><Properties>"));
    is_none(&listing_with(ENTRY, "<Blob/>"));
}

#[test]
fn what_spruit_uses_stands_once() {
    for value in [
        "<NextMarker>m</NextMarker>",
        "<Content-Length>7</Content-Length>",
        "<Etag>e</Etag>",
        "<AccessTier>Hot</AccessTier>",
    ] {
        is_none(&listing_with(value, &format!("{value}{value}")));
    }
}

#[test]
fn a_file_and_the_way_to_the_next_page_stand_in_their_place() {
    for (before, misplaced) in [
        ("<Prefix>", "<Blob/>"),
        ("<Name>", "<Blob/>"),
        ("<Name>", "<Blobs/>"),
        ("<Name>", "<NextMarker/>"),
        ("<Etag>", "<Blob/>"),
        ("<Etag>", "<Blobs/>"),
        ("<Etag>", "<NextMarker/>"),
    ] {
        is_none(&listing_with(before, &format!("{misplaced}{before}")));
    }
    // Nor in an element that Spruit does not know, however deep.
    for hidden in ["<Blobs/>", "<Blob/>", "<NextMarker/>"] {
        for before in ["<Prefix>", "<Name>", "<Etag>"] {
            for new in [
                format!("<New>{hidden}</New>"),
                format!("<New><Deeper>{hidden}</Deeper></New>"),
            ] {
                is_none(&listing_with(before, &format!("{new}{before}")));
            }
        }
    }
}

#[test]
fn anything_else_in_a_wrong_place_is_no_fault() {
    for (before, misplaced) in [
        ("<Prefix>", "<Etag/>"),
        ("<Prefix>", "<Name>b</Name>"),
        ("<Prefix>", "<EnumerationResults/>"),
        ("<Name>", "<Etag>f</Etag>"),
        ("<Name>", "<Content-Length/>"),
        ("<Etag>", "<Name/>"),
        ("<Etag>", "<Properties/>"),
        ("<Etag>", "<EnumerationResults/>"),
    ] {
        is_a_listing(&listing_with(before, &format!("{misplaced}{before}")));
    }
}

#[test]
fn a_value_holds_no_element() {
    for value in [
        "<NextMarker>",
        "<Name>",
        "<Content-Length>",
        "<Etag>",
        "<AccessTier>",
    ] {
        is_none(&listing_with(value, &format!("{value}<b/>")));
    }
}

#[test]
fn no_text_stands_between_the_elements() {
    for text in ["x", "&#65;", "<![CDATA[x]]>"] {
        for behind in [
            "<Blobs>",
            "<Blob>",
            "<Properties>",
            "ContainerName=\"c\">",
            "</EnumerationResults>",
        ] {
            is_none(&listing_with(behind, &format!("{behind}{text}")));
        }
        is_none(&format!(
            "{text}<EnumerationResults><Blobs/></EnumerationResults>"
        ));
    }
}

#[test]
fn a_listing_has_no_document_type_and_one_declaration_at_its_beginning() {
    is_none("<!DOCTYPE a><EnumerationResults><Blobs/></EnumerationResults>");
    is_none(&listing_with("<Blobs>", "<?xml version=\"1.0\"?><Blobs>"));
    is_none(" <?xml version=\"1.0\"?><EnumerationResults><Blobs/></EnumerationResults>");
}

#[test]
fn a_listing_has_no_namespace() {
    for (plain, with_namespace) in [
        ("ContainerName=\"c\"", "xmlns=\"n\""),
        ("ContainerName=\"c\"", "xmlns:x=\"n\""),
        ("<Prefix>p</Prefix>", "<x:Prefix>p</x:Prefix>"),
        ("<Prefix>", "<Prefix x:a=\"b\">"),
        ("<Prefix>", "<New><New xmlns=\"n\"/></New><Prefix>"),
    ] {
        is_none(&listing_with(plain, with_namespace));
    }
    // An attribute that cannot be read could be one.
    is_none(&listing_with("ContainerName=\"c\"", "xmlns"));
}

/// The mark `EF BB BF` may stand before the declaration, and changes nothing in what is read.
#[tokio::test]
async fn a_byte_order_mark_may_begin_a_listing() {
    let plain = listing_with("<Prefix>", "<Prefix>");
    let marked = format!("\u{feff}{plain}");
    assert_eq!(marked.as_bytes().get(..4), Some(&b"\xef\xbb\xbf<"[..]));
    let mut pages = Vec::new();
    for body in [plain, marked] {
        is_a_listing(&body);
        let server = Server::always(answer("200 OK", body.as_bytes())).await;
        pages.push(ask(server.container()).await.unwrap().unwrap());
    }
    assert_eq!(pages[0].entries.len(), 1);
    assert_eq!(pages[0].entries, pages[1].entries);
}

/// The tests turn on the reader's other encodings, as another dependency of the program could.
#[test]
fn a_listing_is_utf_8() {
    is_a_listing(&listing_with(" encoding=\"utf-8\"", ""));
    is_a_listing(&listing_with("\"utf-8\"", "'UTF-8'"));
    for other in ["iso-2022-jp", "utf-16", "windows-1252", ""] {
        is_none(&listing_with("utf-8", other));
    }
    // Not even one byte in a value that Spruit does not use.
    let page = listing_with("<Prefix>p", "<Prefix>");
    let (before, behind) = page.split_once("<Prefix>").unwrap();
    let page = [before.as_bytes(), b"<Prefix>\xff", behind.as_bytes()].concat();
    assert_eq!(check(&page), Err(Unusable::Unexpected));
}

#[test]
fn utf_16_is_no_listing_with_its_mark_and_without() {
    let page = listing_with("utf-8", "utf-16");
    let bytes: Vec<u8> = page.encode_utf16().flat_map(u16::to_le_bytes).collect();
    assert_eq!(check(&bytes), Err(Unusable::Unexpected));
    let marked = [&[0xff, 0xfe], &bytes[..]].concat();
    assert_eq!(check(&marked), Err(Unusable::Unexpected));
}

#[tokio::test]
async fn a_page_of_another_kind_ends_the_request_and_is_no_empty_listing() {
    for body in [
        "<html><body>Please sign in</body></html>",
        "<Error><Code>ServerBusy</Code></Error>",
        "<EnumerationResults/>",
        "<EnumerationResults><Blobs><Item/></Blobs></EnumerationResults>",
    ] {
        let server = Server::always(answer("200 OK", body.as_bytes())).await;
        let strategy = Tries::at_most(5);
        let sender = sender(server.container(), WhichPage::default());
        let outcome = request(sender, &strategy).outcome().await;
        assert_eq!(why_not(outcome), Unusable::Unexpected, "{body}");
        assert_eq!(strategy.heard(), [TryResult::Answered]);
    }
    // A control: a listing can be empty.
    let empty = "<EnumerationResults><Blobs/></EnumerationResults>";
    let server = Server::always(answer("200 OK", empty.as_bytes())).await;
    let page = ask(server.container()).await.unwrap().unwrap();
    assert_eq!(page.entries, []);
}
