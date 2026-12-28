//! What XML allows around the six values, and what it does not. Each text stands in an answer that is sound without it.

use super::{ENTRY, INSIDE, NotValid, answer, offset_of, read_text};

/// Where in the answer a text is put.
#[derive(Debug, Clone, Copy)]
enum Place {
    Before,
    InTheTag,
    Inside,
    Behind,
}

fn with(place: Place, text: &str) -> String {
    answer(match place {
        Place::Before => [text, "", "", ""],
        Place::InTheTag => ["", text, "", ""],
        Place::Inside => ["", "", text, ""],
        Place::Behind => ["", "", "", text],
    })
}

#[track_caller]
fn sound(place: Place, texts: &[&str]) {
    for text in texts {
        assert_eq!(
            offset_of(&with(place, text)).as_deref(),
            Some("a"),
            "{place:?}: {text}"
        );
    }
}

#[track_caller]
fn refused(place: Place, texts: &[&str]) {
    for text in texts {
        assert_eq!(
            read_text(&with(place, text)),
            Err(NotValid::NotXml),
            "{place:?}: {text}"
        );
    }
}

#[test]
fn a_declaration_stands_first_and_names_xml_1_0_and_utf_8() {
    sound(
        Place::Before,
        &[
            "<?xml version='1.0'?>",
            "\u{feff}<?xml version=\"1.0\" encoding=\"UTF-8\" standalone='yes' ?>\n",
            "<?xml version = '1.0' standalone='no'?>",
        ],
    );
    refused(
        Place::Before,
        &[
            " <?xml version='1.0'?>",
            "<!-- --><?xml version='1.0'?>",
            "<?xml version='1.0'?><?xml version='1.0'?>",
            "<?xml version='1.1'?>",
            "<?xml version='1.0' encoding='utf-16'?>",
            "<?xml encoding='utf-8'?>",
            "<?xml encoding='utf-8' version='1.0'?>",
            "<?xml version='1.0' standalone='yes' encoding='utf-8'?>",
            "<?xml version='1.0' version='1.0'?>",
            "<?xml version='1.0' standalone='maybe'?>",
            "<?xml version='1.0' more='1'?>",
            "<?xml version='1.0'encoding='utf-8'?>",
            "<?xml ?>",
            "<?xml?>",
            "<?XML version='1.0'?>",
            "\u{feff}\u{feff}",
        ],
    );
    refused(Place::Inside, &["<?xml version='1.0'?>"]);
}

#[test]
fn around_the_outermost_element_stand_only_spaces_comments_and_instructions() {
    for place in [Place::Before, Place::Behind] {
        sound(place, &[" \t\r\n", "<!-- a - b -->", "<?a?>", "<?a b?c ?>"]);
        refused(
            place,
            &[
                "x",
                "&#32;",
                "&amp;",
                "<![CDATA[]]>",
                "\u{a0}",
                "</x>",
                "<!DOCTYPE entry>",
            ],
        );
    }
    refused(Place::Behind, &["<", "<!--", "<x/>", "<x>", "\u{feff}"]);
}

#[test]
fn a_tag_and_its_attributes_have_the_form_of_xml() {
    sound(
        Place::InTheTag,
        &[
            " ",
            " a='1' b=\"2\"",
            " a = '>'\n",
            " a='&lt;&#x41;&#65;&quot;'",
            " \u{e9}.-1='\"'",
            " xml:lang='en'",
        ],
    );
    refused(
        Place::InTheTag,
        &[
            " a",
            " a=",
            " a=1",
            " a=11",
            " a='1'b='2'",
            " a='<'",
            " a='&'",
            " a='&a'",
            " a='&b;'",
            " a='1' a='2'",
            " a='1' b='1' a='2'",
            " 1a='1'",
            " ='1'",
            " a b='1'",
            " a:b:c='1'",
            " :a='1'",
            " a:='1'",
            " /",
        ],
    );
    sound(Place::Inside, &["<x/>", "<x />", "<x></x >", "<x\n/>"]);
    refused(
        Place::Inside,
        &[
            "<x>",
            "<x></y>",
            "< x/>",
            "<1/>",
            "<x/ >",
            "<x></ x>",
            "<x></x y>",
            "<>",
            "<!x>",
        ],
    );
}

#[test]
fn a_text_has_only_characters_and_references_of_xml() {
    sound(
        Place::Inside,
        &[
            "]] > ]>",
            "<x>&amp;&lt;&gt;&apos;&quot;&#9;&#x10FFFF;</x>",
            "<![CDATA[<&]] >]]>",
            "\u{fffd}\u{10000}\t",
        ],
    );
    refused(
        Place::Inside,
        &[
            "]]>",
            "<x>]]></x>",
            "&",
            "& ",
            "&nbsp;",
            "&#0;",
            "&#11;",
            "&#xFFFE;",
            "&#xD800;",
            "&#x110000;",
            "&#99999999999;",
            "&#+65;",
            "&#x+41;",
            "&#X41;",
            "&#;",
            "&#x;",
            "&;",
            "&# 65;",
            "\u{0}",
            "\u{b}",
            "\u{fffe}",
            "<!-- a -- b -->",
            "<!-- a --->",
            "<!-->",
            "<?1?>",
            "<? a?>",
            "<?a:b?>",
            "<?xMl a?>",
            "<!DOCTYPE entry>",
        ],
    );
}

#[test]
fn a_prefix_stands_for_what_its_element_says() {
    sound(
        Place::Inside,
        &[
            "<x xmlns:a='1' a:b='' b=''/>",
            "<a:x a:b='' xmlns:a='1'><a:y/></a:x>",
            "<x xmlns:a='1' xmlns:b='2' a:c='' b:c=''/>",
            "<x xmlns='1' xmlns:a='1' b='' a:b=''/>",
            "<x xmlns:a='1 2' xmlns:b='1&#9;2' a:c='' b:c=''/>",
            "<x xmlns=''/>",
            "<xml:x/>",
            "<x xmlns:xml='http://www.w3.org/XML/1998/namespace'/>",
        ],
    );
    refused(
        Place::Inside,
        &[
            "<a:x/>",
            "<x a:b=''/>",
            "<x xmlns:a='1'/><a:x/>",
            "<x><y xmlns:a='1'/><a:x/></x>",
            "<x xmlns:a=''/>",
            "<x xmlns:a='1' xmlns:a='1'/>",
            "<x xmlns='1' xmlns='1'/>",
            "<x xmlns:a='1' xmlns:b='&#49;' a:c='' b:c=''/>",
            // A tab in a value is a space, so both are one namespace.
            "<x xmlns:a='1 2' xmlns:b='1\t2' a:c='' b:c=''/>",
            "<x xmlns:xml='1'/>",
            "<x xmlns:a='http://www.w3.org/XML/1998/namespace'/>",
            "<x xmlns='http://www.w3.org/XML/1998/namespace'/>",
            "<x xmlns:xmlns='http://www.w3.org/2000/xmlns/'/>",
            "<x xmlns:xmlns='1'/>",
            "<x xmlns:a='http://www.w3.org/2000/xmlns/'/>",
            "<x xmlns='http://www.w3.org/2000/xmlns/'/>",
            "<xmlns:x/>",
        ],
    );
}

/// A namespace counts by its text, however the document writes it. Behind an element that is closed, the outer one holds again.
#[test]
fn a_namespace_is_resolved_as_it_is_meant() {
    let written = answer(["", "", "", ""]).replace("http://www.w3.org", "&#104;ttp://www.w3.org");
    assert_eq!(offset_of(&written).as_deref(), Some("a"));
    let inner = format!("{ENTRY}><x xmlns='1'><id xmlns='2'/></x>{INSIDE}</entry>");
    assert_eq!(offset_of(&inner).as_deref(), Some("a"));
}

/// A value is all of its text, in whatever pieces and ways it is written. A line end in it is one character.
#[test]
fn a_value_is_put_together_from_its_pieces() {
    let cases = [
        ("b<!-- -->c<?d?>e", "bce"),
        ("b&amp;<![CDATA[&amp;<c>]]>&#x64;", "b&&amp;<c>d"),
        ("b\r\nc\rd\ne", "b\nc\nd\ne"),
        ("b&#13;\n", "b\r\n"),
        ("\u{feff}", "\u{feff}"),
        (" ", " "),
    ];
    let sound = answer(["", "", "", ""]);
    for (written, expected) in cases {
        let body = sound.replace(">a<", &format!(">{written}<"));
        assert_eq!(offset_of(&body).as_deref(), Some(expected), "{written:?}");
    }
}

/// As deep and as full as 64 KiB can be. It ends, and soon.
#[test]
fn the_most_that_fits_in_an_answer_is_read() {
    let depth = 9_000;
    let deep = "<x>".repeat(depth) + &"</x>".repeat(depth);
    sound(Place::Inside, &[&deep]);
    let many: String = (0..2_500).map(|n| format!(" xmlns:a{n}='1'")).collect();
    let full = format!("<x{many}>{}</x>", "<a0:y/>".repeat(3_000));
    sound(Place::Inside, &[&full]);
}
