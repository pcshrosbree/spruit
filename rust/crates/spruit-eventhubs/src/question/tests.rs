//! The shared cases in `testdata/hub-answers/`, and what they leave out: bytes that are not UTF-8, the length, and each way in which
//! XML can fail to be well-formed.

mod id_tests;
mod property_tests;
mod shared_cases;
mod xml_tests;

use super::answer::read;
use super::{NotValid, PartitionQuestion, PartitionRange};

const ASKED: PartitionQuestion<'_> = PartitionQuestion {
    hub: "h",
    group: "g",
    partition: "0",
};

/// The start tag of the outermost element, without its end.
const ENTRY: &str = r#"<entry xmlns="http://www.w3.org/2005/Atom""#;
const INSIDE: &str = concat!(
    "<id>https://n/h/consumergroups/g/partitions/0</id>",
    r#"<content><PartitionDescription xmlns="http://schemas.microsoft.com/netservices/2010/10/servicebus/connect">"#,
    "<BeginSequenceNumber>3</BeginSequenceNumber><EndSequenceNumber>7</EndSequenceNumber>",
    "<LastEnqueuedOffset>a</LastEnqueuedOffset><LastEnqueuedTimeUtc>1970-01-01T00:00:00Z</LastEnqueuedTimeUtc>",
    "</PartitionDescription></content>"
);

/// A sound answer with this before its outermost element, this in the start tag, this in the element, and this behind it.
fn answer([before, tag, inside, behind]: [&str; 4]) -> String {
    format!("{before}{ENTRY}{tag}>{INSIDE}{inside}</entry>{behind}")
}

fn read_text(body: &str) -> Result<PartitionRange, NotValid> {
    read(body.as_bytes(), &ASKED)
}

/// The offset, if the answer is valid and has the other three as above.
fn offset_of(body: &str) -> Option<String> {
    let Ok(PartitionRange::HadEvents {
        oldest: 3,
        newest: 7,
        offset,
        enqueued_time,
    }) = read_text(body)
    else {
        return None;
    };
    (enqueued_time.unix_milliseconds() == 0).then_some(offset)
}

#[test]
fn an_answer_can_have_64_kib_and_no_more() {
    let sound = answer(["", "", "", ""]);
    let longest = sound.clone() + &" ".repeat(65_536 - sound.len());
    assert_eq!(offset_of(&longest).as_deref(), Some("a"));
    assert_eq!(read_text(&(longest + " ")), Err(NotValid::TooLong));
}

#[test]
fn bytes_that_are_not_utf8_are_refused_wherever_they_stand() {
    for place in ["<!--?-->", "<x>?</x>", "<x y='?'/>"] {
        let sound = answer(["", "", place, ""]);
        assert_eq!(offset_of(&sound).as_deref(), Some("a"), "{place}");
        let mut body = sound.into_bytes();
        let at = body.iter().rposition(|byte| *byte == b'?').unwrap();
        body[at] = 0xff;
        assert_eq!(read(&body, &ASKED), Err(NotValid::NotXml), "{place}");
    }
}

/// An element counts only in its own namespace. In another one, it is not there, and one more of it does no harm.
#[test]
fn each_element_counts_in_its_namespace_alone() {
    let sound = answer(["", "", "", ""]);
    for name in [
        "entry",
        "id",
        "content",
        "PartitionDescription",
        "EndSequenceNumber",
    ] {
        // What is in it stays where it was.
        let elsewhere = sound
            .replace(&format!("<{name}"), &format!("<e:{name} xmlns:e='urn:x'"))
            .replace(&format!("</{name}>"), &format!("</e:{name}>"));
        assert_ne!(elsewhere, sound);
        assert_eq!(read_text(&elsewhere), Err(NotValid::NotInTheForm), "{name}");
    }
    assert_eq!(
        read_text("<entry><id/></entry>"),
        Err(NotValid::NotInTheForm)
    );
    let more = "<id xmlns='urn:x'/><content xmlns='urn:x'/><title xmlns='urn:x'>1</title>";
    assert_eq!(offset_of(&answer(["", "", more, ""])).as_deref(), Some("a"));
}

#[test]
fn a_document_without_an_element_is_refused() {
    for body in ["", " ", "\u{feff}", "<?xml version='1.0'?>", "<!-- -->"] {
        assert_eq!(read_text(body), Err(NotValid::NotXml), "{body:?}");
    }
}

#[test]
fn each_kind_of_fault_has_its_name() {
    let sound = answer(["", "", "", ""]);
    let cases = [
        ("/partitions/0", "/partitions/1", NotValid::AnotherPartition),
        ("<id>", "<title>1</title><id>", NotValid::AnotherPartition),
        ("LastEnqueuedOffset", "Offset", NotValid::NotInTheForm),
        (">3<", ">8<", NotValid::WrongValue),
        (">3<", ">x<", NotValid::WrongValue),
        ("00Z", "0Z", NotValid::WrongValue),
        ("</entry>", "", NotValid::NotXml),
    ];
    for (old, new, expected) in cases {
        assert!(sound.contains(old), "{old}");
        assert_eq!(read_text(&sound.replace(old, new)), Err(expected), "{new}");
    }
}
