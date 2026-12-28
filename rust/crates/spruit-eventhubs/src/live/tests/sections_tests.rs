//! How a message is split. Most inputs are whole messages.

use super::super::items::Items;
use super::super::message_error::MessageFault;
use super::super::sections::{Body, Sections, data_of, find_annotations};
use super::super::value::Value;
use super::bytes::{NULL, TRUE, binary, hex, list, map, section, string, symbol};

/// One of each section, in the order of the standard, with its name.
fn one_of_each() -> [(Vec<u8>, &'static str); 9] {
    [
        (section(0x70, &list(&[TRUE])), "amqp:header:list"),
        (
            section(0x71, &map(&[&symbol("d"), TRUE])),
            "amqp:delivery-annotations:map",
        ),
        (
            section(0x72, &map(&[&symbol("x-opt-offset"), &string("12")])),
            "amqp:message-annotations:map",
        ),
        (
            section(0x73, &list(&[&string("id")])),
            "amqp:properties:list",
        ),
        (
            section(0x74, &map(&[&string("k"), &string("v")])),
            "amqp:application-properties:map",
        ),
        (section(0x75, &binary(&[1, 2])), "amqp:data:binary"),
        (section(0x76, &list(&[TRUE])), "amqp:amqp-sequence:list"),
        (section(0x77, &string("v")), "amqp:amqp-value:*"),
        (
            section(0x78, &map(&[&symbol("f"), TRUE])),
            "amqp:footer:map",
        ),
    ]
}

/// Rewrites a section so that a symbol names it.
fn named(section: &[u8], name: &str) -> Vec<u8> {
    [&[0x00], symbol(name).as_slice(), &section[3..]].concat()
}

#[track_caller]
fn refuse(message: &[u8], fault: MessageFault, position: usize) {
    assert_eq!(
        Sections::split(message),
        Err(fault.at(position)),
        "{message:02x?}"
    );
}

/// All 64 choices of the sections other than the body, times six bodies.
#[test]
fn every_choice_of_sections_is_found() {
    let sections = one_of_each().map(|(section, _)| section);
    let [.., data, sequence, value, footer] = &sections;
    let bodies = [
        vec![],
        data.clone(),
        data.repeat(3),
        sequence.clone(),
        sequence.repeat(2),
        value.clone(),
    ];
    for choice in 0..64_u32 {
        let is_there = |place: usize| choice >> place & 1 == 1;
        let front: Vec<u8> = (0..5)
            .filter(|place| is_there(*place))
            .flat_map(|place| sections[place].clone())
            .collect();
        let back: &[u8] = if is_there(5) { footer } else { &[] };
        for (kind, body) in bodies.iter().enumerate() {
            let message = [&front, body.as_slice(), back].concat();
            let found = Sections::split(&message).unwrap();
            assert_eq!(found.annotations.is_some(), is_there(2));
            assert_eq!(found.properties.is_some(), is_there(3));
            assert_eq!(found.application_properties.is_some(), is_there(4));
            let expected = match kind {
                0 => Body::None,
                1 => Body::Data(&[1, 2]),
                2 => Body::SeveralData(body),
                _ => Body::Encoded(body),
            };
            assert_eq!(found.body, expected, "choice {choice}, body {kind}");
        }
    }
}

#[test]
fn a_whole_message_gives_what_is_in_its_sections() {
    let message = one_of_each().map(|(section, _)| section)[..6].concat();
    let found = Sections::split(&message).unwrap();
    assert_eq!(
        found.annotations.unwrap().bytes,
        [symbol("x-opt-offset"), string("12")].concat()
    );
    assert_eq!(found.properties.unwrap().bytes, string("id"));
    assert_eq!(
        found.application_properties.unwrap().bytes,
        [string("k"), string("v")].concat()
    );
    assert_eq!(found.body, Body::Data(&[1, 2]));
}

/// EVENT-6: a message without a body is another event than one with an empty body.
#[test]
fn an_empty_body_is_a_body() {
    let message = section(0x75, &binary(&[]));
    assert_eq!(Sections::split(&message).unwrap().body, Body::Data(&[]));
    assert_eq!(Sections::split(&[]), Ok(Sections::default()));
}

#[test]
fn the_bytes_of_several_data_sections_come_one_by_one() {
    let message = [
        section(0x75, &binary(&[1, 2])),
        named(&section(0x75, &binary(&[])), "amqp:data:binary"),
        section(0x75, &hex("b0 00000001 03")),
    ]
    .concat();
    let Body::SeveralData(encoded) = Sections::split(&message).unwrap().body else {
        panic!("there are three");
    };
    let parts: Result<Vec<&[u8]>, _> = data_of(encoded).collect();
    assert_eq!(parts.unwrap(), [&[1, 2][..], &[], &[3]]);
}

/// As a number of eight bytes, and as a name. The other tests have the number of one byte.
#[test]
fn each_form_of_a_descriptor_is_understood() {
    for (short, name) in one_of_each() {
        let long = [&hex("00 80 00000000000000"), &short[2..]].concat();
        let expected = Sections::split(&short).unwrap();
        for message in [long, named(&short, name)] {
            let found = Sections::split(&message).unwrap();
            assert_eq!(
                found.annotations.is_some(),
                expected.annotations.is_some(),
                "{name}"
            );
            assert_eq!(
                found.properties.is_some(),
                expected.properties.is_some(),
                "{name}"
            );
            assert_eq!(
                found.application_properties.is_some(),
                expected.application_properties.is_some(),
                "{name}"
            );
            assert_eq!(
                std::mem::discriminant(&found.body),
                std::mem::discriminant(&expected.body),
                "{name}"
            );
        }
    }
}

#[test]
fn what_is_no_section_is_refused() {
    let messages = [
        // One before the first number, one after the last, and one that only its lower bytes make a section.
        "00 53 6f 40",
        "00 53 79 40",
        "00 80 0100000000000075 a0 00",
        // Names that are cut, or in capitals.
        "00 a3 0b 616d71703a686561646572 45",
        "00 a3 10 414d51503a646174613a62696e617279 a0 00",
        // The right number or name, but of another type.
        "00 54 75 a0 00",
        "00 55 75 a0 00",
        "00 50 75 a0 00",
        "00 52 75 a0 00",
        "00 a1 10 616d71703a646174613a62696e617279 a0 00",
        // No descriptor at all.
        "a0 00",
    ];
    for message in messages {
        refuse(&hex(message), MessageFault::UnknownSection, 0);
    }
}

/// Each pair of sections, once with their numbers and once with their names.
#[test]
fn a_section_out_of_order_is_refused_where_it_starts() {
    let numbered = one_of_each().map(|(section, _)| section);
    let with_names = one_of_each().map(|(section, name)| named(&section, name));
    for sections in [numbered, with_names] {
        for (first, before) in sections.iter().enumerate() {
            for (second, after) in sections.iter().enumerate() {
                let message = [before.as_slice(), after].concat();
                let two_bodies = (5..=7).contains(&first) && (5..=7).contains(&second);
                let allowed = if two_bodies {
                    first == second && first != 7
                } else {
                    first < second
                };
                if allowed {
                    assert!(Sections::split(&message).is_ok(), "{first}, then {second}");
                } else {
                    refuse(&message, MessageFault::SectionOutOfOrder, before.len());
                }
            }
        }
    }
}

/// Only the value of a body can be null.
#[test]
fn a_section_of_another_type_is_refused() {
    for code in [0x70, 0x71, 0x72, 0x73, 0x74, 0x75, 0x76, 0x78] {
        refuse(&section(code, NULL), MessageFault::WrongType, 3);
    }
    assert!(Sections::split(&section(0x77, NULL)).is_ok());
    refuse(&section(0x72, &list(&[])), MessageFault::WrongType, 3);
    refuse(&section(0x73, &map(&[])), MessageFault::WrongType, 3);
}

#[test]
fn a_section_with_a_wrong_count_is_refused_for_that() {
    refuse(
        &section(0x72, &hex("c1 02 01 41")),
        MessageFault::InvalidCount,
        3,
    );
    refuse(
        &section(0x73, &hex("c0 02 02 41")),
        MessageFault::InvalidCount,
        3,
    );
}

/// An event has nothing of these three, but the message is broken all the same if nobody can tell where a value in them ends.
#[test]
fn a_fault_inside_a_section_that_is_left_out_is_found() {
    refuse(
        &section(0x70, &list(&[&[0x99]])),
        MessageFault::UnknownType,
        6,
    );
    for code in [0x71, 0x78] {
        let message = section(code, &map(&[&symbol("k"), &[0x99]]));
        refuse(&message, MessageFault::UnknownType, 9);
    }
    // Wrong text is another matter: its end is plain.
    assert!(Sections::split(&section(0x78, &map(&[&symbol("k"), &hex("a1 01 ff")]))).is_ok());
}

/// EVENT-6: the program gets a body of values as the bytes of its sections, whatever is in them.
#[test]
fn a_body_with_wrong_contents_is_given_as_it_is() {
    for message in [
        section(0x77, &hex("a1 01 ff")),
        section(0x76, &hex("c0 02 02 41")),
        section(0x76, &hex("45")),
        section(0x76, &hex("d0 00000004 00000000")),
    ] {
        assert_eq!(
            Sections::split(&message).unwrap().body,
            Body::Encoded(&message)
        );
    }
}

#[test]
fn a_message_that_is_cut_inside_a_section_is_refused() {
    let sections = one_of_each().map(|(section, _)| section);
    let message = [sections[2].as_slice(), &sections[5]].concat();
    for length in (1..message.len()).filter(|length| *length != sections[2].len()) {
        let found = Sections::split(&message[..length]).unwrap_err();
        assert_eq!(found.fault, MessageFault::Truncated, "cut at {length}");
    }
}

/// The keys and values, up to the fault.
fn before_the_fault(message: &[u8]) -> usize {
    let mut items = find_annotations(message).unwrap_or_else(|_| Items::none());
    let mut found = 0;
    while let Ok(Some((Value::Symbol("k"), Value::Boolean(true)))) = items.next_entry() {
        found += 1;
    }
    found
}

#[test]
fn the_annotations_before_a_fault_are_found() {
    let entries: [&[u8]; 4] = [&symbol("k"), TRUE, &symbol("k"), TRUE];
    let sound = map(&entries);
    let front = [section(0x70, &hex("45")), section(0x71, &map(&[]))].concat();
    let cases = [
        (
            "sound",
            [section(0x72, &sound).as_slice(), &[0xff]].concat(),
            2,
        ),
        (
            "behind others",
            [front.as_slice(), &section(0x72, &sound)].concat(),
            2,
        ),
        (
            "a fault in the second value",
            section(0x72, &map(&[&symbol("k"), TRUE, &symbol("k"), &[0x99]])),
            1,
        ),
        (
            "a count too high",
            section(0x72, &hex("c1 09 08 a3 01 6b 41 a3 01 6b 41")),
            2,
        ),
        (
            "a length too high",
            section(0x72, &hex("c1 7f 04 a3 01 6b 41 a3 01 6b 41")),
            2,
        ),
        // What stands behind the map is none of its entries, whatever its count says.
        (
            "a length too low",
            section(0x72, &hex("c1 05 04 a3 01 6b 41 a3 01 6b 41")),
            1,
        ),
        (
            "a long form",
            section(0x72, &hex("d1 0000007f 00000004 a3 01 6b 41 a3 01 6b 41")),
            2,
        ),
        ("no room for a count", section(0x72, &hex("c1 00")), 0),
        ("no map", section(0x72, &list(&entries)), 0),
        (
            "a fault before them",
            [section(0x70, NULL), section(0x72, &sound)].concat(),
            0,
        ),
        ("none", section(0x75, &binary(&[1])), 0),
    ];
    for (name, message, expected) in cases {
        assert_eq!(before_the_fault(&message), expected, "{name}");
    }
}
