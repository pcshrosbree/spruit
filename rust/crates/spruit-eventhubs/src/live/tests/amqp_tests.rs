//! Frames and commands. What a hub sends is written by hand here, and what we write is held against bytes written by hand.

use std::mem::discriminant;

use super::super::amqp::frame::{AMQP_HEADER, FrameFault, FrameKind, SASL_HEADER, first_frame};
use super::super::amqp::read::{
    Begin, Command, Detach, Disposition, Flow, LinkFlow, Login, Open, ReceiverSettles, Role,
    SenderSettles,
};
use super::super::amqp::write::{
    self, NotWritten, OurAttach, OurBegin, OurFlow, OurLinkFlow, OurOpen, PutToken, SIGN_OF_LIFE,
    Values,
};
use super::super::hub::Condition;
use super::super::message_error::MessageFault::{
    self, BytesLeftOver, InvalidCount, InvalidValue, MissingField, Truncated, UnknownCommand,
    WrongType,
};
use super::super::sections::{Body, Sections};
use super::bytes::{NULL, TRUE, binary, hex, list, long_compound, map, string, symbol};

const FALSE: &[u8] = &[0x42];
const SELECTOR: &str = "apache.org:selector-filter:string";
const MOST: usize = 65_536;

fn uint(number: u32) -> Vec<u8> {
    [&[0x70][..], &number.to_be_bytes()].concat()
}

fn ushort(number: u16) -> Vec<u8> {
    [&[0x60][..], &number.to_be_bytes()].concat()
}

/// A command, or a value inside one, with the shortest descriptor.
fn command(code: u8, fields: &[&[u8]]) -> Vec<u8> {
    [&[0x00, 0x53, code][..], &list(fields)].concat()
}

fn read(bytes: &[u8]) -> Command<'_> {
    Command::read(bytes).unwrap_or_else(|error| panic!("{bytes:02x?}: {error}"))
}

#[track_caller]
fn refused(bytes: &[u8], fault: MessageFault) {
    let found = Command::read(bytes).err().map(|error| error.fault);
    assert_eq!(found, Some(fault), "{bytes:02x?}");
}

#[test]
fn frames_are_cut_where_their_sizes_say() {
    let bytes =
        hex("00000008 02 00 0000  0000000d 03 01 0102 ffffffff aa  0000000a 02 00 0001 bbcc");
    let (life, size) = first_frame(&bytes, MOST).ok().flatten().unwrap();
    assert_eq!((life.kind, life.channel, size), (FrameKind::Amqp, 0, 8));
    assert!(life.contents.is_empty());
    // This one has a longer beginning, which is passed over.
    let (second, size) = first_frame(&bytes[8..], MOST).ok().flatten().unwrap();
    assert_eq!(
        (second.kind, second.channel, size),
        (FrameKind::Sasl, 0x0102, 13)
    );
    assert_eq!(second.contents, [0xaa]);
    let third = &bytes[21..];
    let (last, size) = first_frame(third, 10).ok().flatten().unwrap();
    assert_eq!((last.kind, last.channel, size), (FrameKind::Amqp, 1, 10));
    assert_eq!(last.contents, [0xbb, 0xcc]);
    for length in 0..third.len() {
        assert!(
            matches!(first_frame(&third[..length], MOST), Ok(None)),
            "{length}"
        );
    }
}

#[test]
fn a_frame_with_a_wrong_beginning_is_refused() {
    for (digits, most, fault) in [
        ("00000007 02 00 0000", MOST, FrameFault::TooShort),
        ("00000000", MOST, FrameFault::TooShort),
        // Nobody waits for the rest.
        ("0000000b", 10, FrameFault::TooLarge),
        ("ffffffff", MOST, FrameFault::TooLarge),
        ("00000008 01 00 0000", MOST, FrameFault::WrongPlace),
        ("00000009 03 00 0000 aa", MOST, FrameFault::WrongPlace),
        ("00000008 02 02 0000", MOST, FrameFault::UnknownKind),
    ] {
        assert_eq!(
            first_frame(&hex(digits), most).err(),
            Some(fault),
            "{digits}"
        );
    }
}

#[test]
fn an_open_is_read() {
    let properties = map(&[&symbol("amqp:connection-establishment-failed"), TRUE]);
    let whole = command(
        0x10,
        &[
            &string("c"),
            &string("h"),
            &uint(1024),
            &ushort(3),
            &uint(120_000),
            NULL,
            NULL,
            NULL,
            NULL,
            &properties,
        ],
    );
    let expected = Open {
        max_frame_size: 1024,
        channel_max: 3,
        idle_time_out: Some(120_000),
        has_failed: true,
    };
    assert!(matches!(read(&whole), Command::Open(open) if open == expected));
    let expected = Open {
        max_frame_size: u32::MAX,
        channel_max: u16::MAX,
        idle_time_out: None,
        has_failed: false,
    };
    let other = map(&[
        &symbol("product"),
        TRUE,
        &symbol("amqp:connection-establishment-failed"),
        FALSE,
    ]);
    for fields in [
        &[&string("c")[..]][..],
        &[
            &string("c"),
            NULL,
            NULL,
            NULL,
            NULL,
            NULL,
            NULL,
            NULL,
            NULL,
            &other,
        ],
    ] {
        assert!(matches!(read(&command(0x10, fields)), Command::Open(open) if open == expected));
    }
}

#[test]
fn a_begin_is_read() {
    let numbers = [&uint(1)[..], &uint(2), &uint(3)];
    for (channel, handle_max, remote_channel, expected) in [
        (ushort(7), uint(9), Some(7), 9),
        (NULL.to_vec(), NULL.to_vec(), None, u32::MAX),
    ] {
        let bytes = command(
            0x11,
            &[&channel, numbers[0], numbers[1], numbers[2], &handle_max],
        );
        let expected = Begin {
            remote_channel,
            next_outgoing_id: 1,
            incoming_window: 2,
            outgoing_window: 3,
            handle_max: expected,
        };
        assert!(matches!(read(&bytes), Command::Begin(begin) if begin == expected));
    }
}

/// The hub's answer to our receiver, with this source and these two ways of settling.
fn attach(source: &[u8], sender_settles: &[u8], receiver_settles: &[u8]) -> Vec<u8> {
    command(
        0x12,
        &[
            &string("n"),
            &uint(4),
            FALSE,
            sender_settles,
            receiver_settles,
            source,
            &command(0x29, &[&string("t")]),
            NULL,
            NULL,
            &uint(5),
            &hex("80 0000000000200000"),
        ],
    )
}

#[test]
fn an_attach_is_read() {
    let filters = map(&[
        &symbol(SELECTOR),
        &[&hex("00 80 0000468c00000004")[..], &string("x > '1'")].concat(),
    ]);
    let source = command(
        0x28,
        &[&string("a"), NULL, NULL, NULL, NULL, NULL, NULL, &filters],
    );
    let bytes = attach(&source, &hex("50 00"), &hex("50 01"));
    let Command::Attach(found) = read(&bytes) else {
        panic!("another command");
    };
    assert_eq!(
        (found.name, found.handle, found.role),
        ("n", 4, Role::Sender)
    );
    assert_eq!(found.sender_settles, SenderSettles::Never);
    assert_eq!(found.receiver_settles, ReceiverSettles::Second);
    assert_eq!(found.target.unwrap().address, Some("t"));
    assert_eq!(found.initial_delivery_count, Some(5));
    assert_eq!(found.max_message_size, Some(2 << 20));
    let source = found.source.unwrap();
    assert_eq!(
        (source.address, source.selector),
        (Some("a"), Some("x > '1'"))
    );
    assert!(!source.has_other_filters);

    let bytes = command(0x12, &[&string("n"), &uint(4), TRUE]);
    let Command::Attach(refused) = read(&bytes) else {
        panic!("another command");
    };
    assert_eq!(refused.role, Role::Receiver);
    assert_eq!(refused.sender_settles, SenderSettles::AsItLikes);
    assert_eq!(refused.receiver_settles, ReceiverSettles::First);
    assert!(refused.source.is_none() && refused.target.is_none());
    assert_eq!(
        (refused.initial_delivery_count, refused.max_message_size),
        (None, None)
    );
}

#[test]
fn the_ways_of_settling_are_told_apart() {
    for (digits, expected) in [
        ("50 01", Some(SenderSettles::Always)),
        ("50 02", Some(SenderSettles::AsItLikes)),
        ("50 03", None),
    ] {
        let bytes = attach(NULL, &hex(digits), NULL);
        let found = match Command::read(&bytes) {
            Ok(Command::Attach(attach)) => Some(attach.sender_settles),
            _ => None,
        };
        assert_eq!(found, expected, "{digits}");
    }
    refused(&attach(NULL, NULL, &hex("50 02")), InvalidValue);
}

#[test]
fn only_the_filter_of_its_kind_is_the_selector() {
    let text = string("e");
    let by_name = [&[0x00][..], &symbol(SELECTOR), &text].concat();
    let by_number = [&hex("00 80 0000468c00000004")[..], &text].concat();
    let other_kind = [&hex("00 80 0000468c00000005")[..], &text].concat();
    let no_text = [&hex("00 80 0000468c00000004")[..], &symbol("e")].concat();
    let (ours, other) = (symbol(SELECTOR), symbol("other"));
    for (entries, selector, others) in [
        (vec![&ours, &by_name], Some("e"), false),
        (vec![&ours, &by_number], Some("e"), false),
        (vec![&ours, &by_number, &other, &by_number], Some("e"), true),
        (vec![&other, &by_number, &ours, &by_number], Some("e"), true),
        (vec![&ours, &by_number, &ours, &by_number], Some("e"), true),
        (vec![&other, &by_number], None, true),
        (vec![&ours, &other_kind], None, true),
        (vec![&ours, &no_text], None, true),
        (vec![&ours, &text], None, true),
        (vec![&ours, &NULL.to_vec()], None, false),
        (vec![], None, false),
    ] {
        let entries: Vec<&[u8]> = entries.into_iter().map(|entry| &entry[..]).collect();
        // The map is long, so its form with four bytes for the length is needed.
        let filters = long_compound(0xd1, &entries);
        let source = [
            &hex("00 53 28")[..],
            &long_compound(0xd0, &[NULL, NULL, NULL, NULL, NULL, NULL, NULL, &filters]),
        ]
        .concat();
        let bytes = [
            &hex("00 53 12")[..],
            &long_compound(0xd0, &[&string("n"), &uint(0), FALSE, NULL, NULL, &source]),
        ]
        .concat();
        let Command::Attach(found) = read(&bytes) else {
            panic!("another command");
        };
        let source = found.source.unwrap();
        assert_eq!(
            (source.selector, source.has_other_filters),
            (selector, others),
            "{entries:02x?}"
        );
    }
}

#[test]
fn a_flow_is_read() {
    let session = [&uint(1)[..], &uint(2), &uint(3), &uint(4)];
    let link = [&uint(5)[..], &uint(6), &uint(7), &uint(8), TRUE, TRUE];
    let mut expected = Flow {
        next_incoming_id: Some(1),
        incoming_window: 2,
        next_outgoing_id: 3,
        outgoing_window: 4,
        link: Some(LinkFlow {
            handle: 5,
            delivery_count: Some(6),
            credit: Some(7),
            drain: true,
        }),
        echo: true,
    };
    let whole = command(0x13, &[&session[..], &link].concat());
    assert!(matches!(read(&whole), Command::Flow(flow) if flow == expected));
    // A number that isn't there is not 0, and 0 is a number.
    expected.echo = false;
    for (counts, number) in [
        (vec![], None),
        (vec![NULL, NULL], None),
        (vec![&uint(0)[..], &uint(0)], Some(0)),
    ] {
        expected.link = Some(LinkFlow {
            handle: 5,
            delivery_count: number,
            credit: number,
            drain: false,
        });
        let bytes = command(0x13, &[&session[..], &[&uint(5)], &counts].concat());
        assert!(matches!(read(&bytes), Command::Flow(flow) if flow == expected));
    }
    expected.link = None;
    let alone = command(0x13, &session);
    assert!(matches!(read(&alone), Command::Flow(flow) if flow == expected));
    expected.next_incoming_id = None;
    let early = command(0x13, &[NULL, session[1], session[2], session[3]]);
    assert!(matches!(read(&early), Command::Flow(flow) if flow == expected));
}

#[test]
fn a_transfer_is_read_with_the_bytes_behind_it() {
    let state = command(0x24, &[]);
    let whole = command(
        0x14,
        &[
            &uint(1),
            &uint(2),
            &binary(&[3, 3]),
            &uint(0),
            TRUE,
            TRUE,
            &hex("50 01"),
            &state,
            TRUE,
            TRUE,
            TRUE,
        ],
    );
    // What stands behind the command isn't looked at, though it looks like another one.
    let piece = command(0x14, &[]);
    let bytes = [&whole[..], &piece].concat();
    let Command::Transfer(found) = read(&bytes) else {
        panic!("another command");
    };
    assert_eq!((found.handle, found.delivery_id), (1, Some(2)));
    assert_eq!(found.delivery_tag, Some(&[3_u8, 3][..]));
    assert_eq!(found.message_format, Some(0));
    assert_eq!(found.settled, Some(true));
    assert!(found.more && found.resume && found.is_aborted);
    assert_eq!(found.payload, piece);

    let later = command(0x14, &[&uint(1)]);
    let Command::Transfer(found) = read(&later) else {
        panic!("another command");
    };
    assert_eq!(
        (
            found.handle,
            found.delivery_id,
            found.delivery_tag,
            found.message_format
        ),
        (1, None, None, None)
    );
    assert_eq!(found.settled, None);
    assert!(!(found.more || found.resume || found.is_aborted));
    assert!(found.payload.is_empty());
}

/// Each flag alone, so that none is taken for another one.
#[test]
fn the_flags_of_a_transfer_are_told_apart() {
    for place in [4, 5, 8, 9] {
        let mut fields = vec![NULL; 11];
        let handle = uint(1);
        fields[0] = &handle;
        fields[place] = TRUE;
        let bytes = command(0x14, &fields);
        let Command::Transfer(found) = read(&bytes) else {
            panic!("another command");
        };
        assert_eq!(found.settled, (place == 4).then_some(true));
        let flags = [found.more, found.resume, found.is_aborted];
        assert_eq!(flags, [place == 5, place == 8, place == 9]);
    }
    let unsettled = command(0x14, &[&uint(1), NULL, NULL, NULL, FALSE]);
    assert!(matches!(read(&unsettled), Command::Transfer(found) if found.settled == Some(false)));
}

#[test]
fn a_disposition_a_detach_and_the_endings_are_read() {
    let bytes = command(0x15, &[TRUE, &uint(1), &uint(9), TRUE]);
    let expected = Disposition {
        role: Role::Receiver,
        first: 1,
        last: 9,
        is_settled: true,
    };
    assert!(matches!(read(&bytes), Command::Disposition(found) if found == expected));
    let bytes = command(0x15, &[FALSE, &uint(1)]);
    let expected = Disposition {
        role: Role::Sender,
        first: 1,
        last: 1,
        is_settled: false,
    };
    assert!(matches!(read(&bytes), Command::Disposition(found) if found == expected));

    let stolen = command(
        0x1d,
        &[&symbol("amqp:link:stolen"), &string("made-up-secret"), NULL],
    );
    let expected = Detach {
        handle: 3,
        is_closed: true,
        condition: Some(Condition::LinkStolen),
    };
    let bytes = command(0x16, &[&uint(3), TRUE, &stolen]);
    assert!(matches!(read(&bytes), Command::Detach(found) if found == expected));
    let bytes = command(0x16, &[&uint(3)]);
    let expected = Detach {
        handle: 3,
        is_closed: false,
        condition: None,
    };
    assert!(matches!(read(&bytes), Command::Detach(found) if found == expected));

    assert!(matches!(
        read(&command(0x17, &[&stolen])),
        Command::End(Some(Condition::LinkStolen))
    ));
    assert!(matches!(read(&command(0x17, &[])), Command::End(None)));
    assert!(matches!(
        read(&command(0x18, &[&stolen])),
        Command::Close(Some(Condition::LinkStolen))
    ));
    assert!(matches!(
        read(&command(0x18, &[NULL])),
        Command::Close(None)
    ));
}

#[test]
fn a_condition_is_known_by_the_name_that_it_shows() {
    for condition in [
        Condition::LinkStolen,
        Condition::UnauthorizedAccess,
        Condition::NotFound,
        Condition::ResourceLimitExceeded,
        Condition::ConnectionForced,
        Condition::DetachForced,
        Condition::MessageSizeExceeded,
        Condition::InternalError,
        Condition::ServerBusy,
        Condition::Timeout,
        Condition::ArgumentError,
        Condition::InvalidOffset,
        Condition::EntityUpdated,
    ] {
        assert_eq!(Condition::named(&condition.to_string()), condition);
    }
    let unknown = Condition::named("made-up-secret");
    assert_eq!(unknown, Condition::Unknown);
    assert!(!format!("{unknown} {unknown:?}").contains("secret"));
}

#[test]
fn a_command_can_have_a_name_and_the_long_form_of_a_number() {
    let empty = list(&[]);
    for descriptor in [hex("80 0000000000000017"), symbol("amqp:end:list")] {
        let bytes = [&[0x00][..], &descriptor, &empty].concat();
        assert!(matches!(read(&bytes), Command::End(None)));
    }
    for descriptor in [
        hex("53 19"),
        hex("53 40"),
        hex("52 17"),
        symbol("amqp:end"),
        string("amqp:end:list"),
    ] {
        refused(&[&[0x00][..], &descriptor, &empty].concat(), UnknownCommand);
    }
    refused(&empty, WrongType);
    refused(&[], WrongType);
    refused(&hex("00 53 17"), Truncated);
    refused(&hex("00 53 17 c1 01 00"), WrongType);
    refused(&hex("00 53 17 c0 02 05 40"), InvalidCount);
}

/// Whatever a hub can name, it can name as the standard does, in place of the number.
#[test]
fn each_name_of_the_standard_is_known() {
    let named = |name: &str, fields: &[&[u8]]| {
        [&[0x00][..], &symbol(name), &long_compound(0xd0, fields)].concat()
    };
    for (code, name) in [
        (0x10, "amqp:open:list"),
        (0x11, "amqp:begin:list"),
        (0x12, "amqp:attach:list"),
        (0x13, "amqp:flow:list"),
        (0x14, "amqp:transfer:list"),
        (0x15, "amqp:disposition:list"),
        (0x16, "amqp:detach:list"),
        (0x17, "amqp:end:list"),
        (0x18, "amqp:close:list"),
    ] {
        let fields = needed().into_iter().find(|(needs, ..)| *needs == code);
        let fields = fields.map_or_else(Vec::new, |(_, fields, _)| fields);
        let fields: Vec<&[u8]> = fields.iter().map(Vec::as_slice).collect();
        let (by_name, by_number) = (named(name, &fields), command(code, &fields));
        let [by_name, by_number] = [read(&by_name), read(&by_number)];
        assert_eq!(discriminant(&by_name), discriminant(&by_number), "{name}");
    }

    let source = named("amqp:source:list", &[&string("a")]);
    let target = named("amqp:target:list", &[&string("t")]);
    let fields = [
        &string("n")[..],
        &uint(4),
        TRUE,
        NULL,
        NULL,
        &source,
        &target,
    ];
    let bytes = named("amqp:attach:list", &fields);
    let Command::Attach(attach) = read(&bytes) else {
        panic!("another command");
    };
    assert_eq!(attach.source.unwrap().address, Some("a"));
    assert_eq!(attach.target.unwrap().address, Some("t"));
    let error = named("amqp:error:list", &[&symbol("amqp:not-found")]);
    let bytes = command(0x18, &[&error]);
    assert!(matches!(
        read(&bytes),
        Command::Close(Some(Condition::NotFound))
    ));

    let ways = named("amqp:sasl-mechanisms:list", &[&symbol("ANONYMOUS")]);
    let anonymous = Login::Ways {
        mssbcbs: false,
        anonymous: true,
    };
    assert_eq!(login(&ways), Ok(anonymous));
    let outcome = named("amqp:sasl-outcome:list", &[&hex("50 00")]);
    assert_eq!(login(&outcome), Ok(Login::Outcome(0)));
}

/// The fields of each command that have to be there, with good values.
fn needed() -> Vec<(u8, Vec<Vec<u8>>, Vec<usize>)> {
    let null = || NULL.to_vec();
    vec![
        (0x10, vec![string("c")], vec![0]),
        (0x11, vec![null(), uint(1), uint(1), uint(1)], vec![1, 2, 3]),
        (
            0x12,
            vec![string("n"), uint(1), TRUE.to_vec()],
            vec![0, 1, 2],
        ),
        (0x13, vec![null(), uint(1), uint(1), uint(1)], vec![1, 2, 3]),
        (0x14, vec![uint(1)], vec![0]),
        (0x15, vec![TRUE.to_vec(), uint(1)], vec![0, 1]),
        (0x16, vec![uint(1)], vec![0]),
    ]
}

#[test]
fn a_field_that_has_to_be_there_is_there() {
    for (code, fields, places) in needed() {
        let whole: Vec<&[u8]> = fields.iter().map(Vec::as_slice).collect();
        assert!(Command::read(&command(code, &whole)).is_ok(), "{code:x}");
        for place in places {
            let mut without = whole.clone();
            without[place] = NULL;
            refused(&command(code, &without), MissingField);
            // The list can also end before it.
            refused(&command(code, &whole[..place]), MissingField);
        }
    }
    // An error needs a condition.
    refused(&command(0x18, &[&command(0x1d, &[])]), MissingField);
}

/// Equal numbers of another size, and other types that could be taken for the right one.
#[test]
fn each_field_has_its_own_type() {
    let one = uint(1);
    let name = string("n");
    for (code, fields) in [
        (0x10, vec![symbol("c")]),
        (0x10, vec![name.clone(), NULL.to_vec(), hex("60 0400")]),
        (
            0x10,
            vec![name.clone(), NULL.to_vec(), NULL.to_vec(), uint(3)],
        ),
        (0x11, vec![uint(0), one.clone(), one.clone(), one.clone()]),
        (
            0x11,
            vec![NULL.to_vec(), hex("53 01"), one.clone(), one.clone()],
        ),
        (0x12, vec![name.clone(), hex("50 01"), TRUE.to_vec()]),
        (0x12, vec![name.clone(), one.clone(), hex("50 01")]),
        (
            0x12,
            vec![name.clone(), one.clone(), TRUE.to_vec(), uint(1)],
        ),
        (
            0x12,
            vec![
                name,
                one.clone(),
                TRUE.to_vec(),
                NULL.to_vec(),
                NULL.to_vec(),
                command(0x29, &[]),
            ],
        ),
        // The properties of an `open`, and the largest message of an `attach`.
        (
            0x10,
            [vec![string("c")], vec![NULL.to_vec(); 8], vec![uint(1)]].concat(),
        ),
        (
            0x12,
            [
                vec![string("n"), one.clone(), TRUE.to_vec()],
                vec![NULL.to_vec(); 7],
                vec![uint(1)],
            ]
            .concat(),
        ),
        (0x14, vec![one.clone(), one.clone(), string("t")]),
        (0x14, vec![hex("71 00000001")]),
        (0x16, vec![one, TRUE.to_vec(), command(0x28, &[])]),
        (0x18, vec![command(0x1d, &[&string("amqp:not-found")])]),
        (0x18, vec![symbol("amqp:not-found")]),
    ] {
        let fields: Vec<&[u8]> = fields.iter().map(Vec::as_slice).collect();
        refused(&command(code, &fields), WrongType);
    }
    // The three forms of a number of 32 bits are one type.
    for form in ["43", "52 00", "70 00000000"] {
        assert!(
            Command::read(&command(0x14, &[&hex(form)])).is_ok(),
            "{form}"
        );
    }
}

#[test]
fn nothing_may_be_left_over_but_behind_a_transfer() {
    for (code, fields, _) in needed() {
        let fields: Vec<&[u8]> = fields.iter().map(Vec::as_slice).collect();
        let behind = [&command(code, &fields)[..], NULL].concat();
        if code == 0x14 {
            assert!(Command::read(&behind).is_ok());
        } else {
            refused(&behind, BytesLeftOver);
        }
        // The list has more bytes than its count says.
        let mut inside = command(code, &[&fields[..], &[NULL]].concat());
        inside[5] -= 1;
        refused(&inside, BytesLeftOver);
    }
    refused(&[&command(0x17, &[])[..], NULL].concat(), BytesLeftOver);
}

/// The same for the values inside a command: each has more bytes than its count says.
#[test]
fn nothing_may_be_left_over_deep_inside() {
    let longer = |code, fields: &[&[u8]]| {
        let mut bytes = command(code, &[fields, &[NULL]].concat());
        bytes[5] -= 1;
        bytes
    };
    let mut filters = map(&[&symbol("f"), NULL, NULL, NULL]);
    // One entry, and two bytes behind it.
    filters[2] = 2;
    let filtered = command(0x28, &[NULL, NULL, NULL, NULL, NULL, NULL, NULL, &filters]);
    let good = command(0x28, &[NULL]);
    let name = string("n");
    for (what, source, target) in [
        ("source", longer(0x28, &[NULL]), command(0x29, &[NULL])),
        ("target", good, longer(0x29, &[NULL])),
        ("filters", filtered, command(0x29, &[NULL])),
    ] {
        let fields = [&name[..], &uint(4), TRUE, NULL, NULL, &source, &target];
        let found = Command::read(&command(0x12, &fields))
            .err()
            .map(|error| error.fault);
        assert_eq!(found, Some(BytesLeftOver), "{what}");
    }
    let error = longer(0x1d, &[&symbol("e")]);
    refused(&command(0x16, &[&uint(4), TRUE, &error]), BytesLeftOver);
    refused(&command(0x17, &[&error]), BytesLeftOver);
    refused(&command(0x18, &[&error]), BytesLeftOver);
}

#[test]
fn fields_that_a_later_standard_adds_are_passed_over() {
    let more = [NULL, NULL, NULL, NULL, NULL, TRUE];
    let bytes = command(0x17, &more);
    assert!(matches!(read(&bytes), Command::End(None)));
}

/// So deep that a call for each value would end the stack.
#[test]
fn a_deep_value_in_a_field_is_passed_over() {
    let deep = [vec![0x00; 40_000], NULL.repeat(40_001)].concat();
    let bytes = [&hex("00 53 17")[..], &long_compound(0xd0, &[NULL, &deep])].concat();
    assert!(matches!(read(&bytes), Command::End(None)));
}

fn login(bytes: &[u8]) -> Result<Login, MessageFault> {
    Login::read(bytes).map_err(|error| error.fault)
}

#[test]
fn the_ways_to_log_in_are_read() {
    let ways = |mssbcbs, anonymous| Ok(Login::Ways { mssbcbs, anonymous });
    for (digits, expected) in [
        // PLAIN, MSSBCBS and ANONYMOUS as an array, in both forms.
        (
            "e0 1a 03 a3 05 504c41494e 07 4d535342434253 09 414e4f4e594d4f5553",
            ways(true, true),
        ),
        (
            "f0 00000011 00000001 b3 00000008 4d53534243425320",
            ways(false, false),
        ),
        (
            "f0 00000010 00000001 b3 00000007 4d535342434253",
            ways(true, false),
        ),
        ("a3 09 414e4f4e594d4f5553", ways(false, true)),
        // The length of a name and that of the array have their own sizes.
        ("e0 0d 01 b3 00000007 4d535342434253", ways(true, false)),
        (
            "f0 0000000d 00000001 a3 07 4d535342434253",
            ways(true, false),
        ),
        ("b3 00000007 4d535342434253", ways(true, false)),
        ("40", ways(false, false)),
        ("e0 02 00 a3", ways(false, false)),
        // The count is too high, too low, or can't be true.
        ("e0 0a 02 a3 07 4d535342434253", Err(Truncated)),
        ("e0 0b 01 a3 07 4d535342434253 00", Err(BytesLeftOver)),
        ("e0 02 09 a3", Err(InvalidCount)),
        ("e0 00", Err(InvalidCount)),
        ("e0 01 00", Err(Truncated)),
        ("e0 0a 01 a1 07 4d535342434253", Err(WrongType)),
        ("e0 04 01 a3 01 ff", Err(InvalidValue)),
        ("a1 07 4d535342434253", Err(WrongType)),
        ("a3 01 ff", Err(InvalidValue)),
    ] {
        assert_eq!(login(&command(0x40, &[&hex(digits)])), expected, "{digits}");
    }
    // The list ends before them.
    assert_eq!(login(&command(0x40, &[])), ways(false, false));
}

#[test]
fn the_outcome_of_the_login_is_read() {
    for (digits, code) in [("50 00", 0), ("50 01", 1), ("50 04", 4)] {
        let bytes = command(0x44, &[&hex(digits), &binary(b"made-up-secret")]);
        assert_eq!(login(&bytes), Ok(Login::Outcome(code)), "{digits}");
    }
    assert_eq!(login(&command(0x44, &[])), Err(MissingField));
    assert_eq!(login(&command(0x44, &[&hex("52 00")])), Err(WrongType));
    assert_eq!(login(&command(0x10, &[&string("c")])), Err(UnknownCommand));
    assert_eq!(
        login(&[&command(0x44, &[&hex("50 00")])[..], NULL].concat()),
        Err(BytesLeftOver)
    );
}

/// Our frame with these contents, but for the eight bytes at its beginning.
fn written(contents: impl Fn(&mut Values)) -> Vec<u8> {
    let bytes = write::frame(FrameKind::Amqp, 0x0102, MOST, contents).unwrap();
    assert_eq!(
        bytes.len(),
        bytes.capacity(),
        "its memory had to grow, or is too large"
    );
    let (beginning, rest) = bytes.split_at_checked(8).unwrap();
    let size = u32::try_from(bytes.len()).unwrap().to_be_bytes();
    assert_eq!(beginning, [&size[..], &hex("02 00 0102")].concat());
    rest.to_vec()
}

/// What we write has the long forms alone.
fn long(code: u8, bytes: &[u8]) -> Vec<u8> {
    let length = u32::try_from(bytes.len()).unwrap().to_be_bytes();
    [&[code][..], &length, bytes].concat()
}

fn ours(code: u8, fields: &[&[u8]]) -> Vec<u8> {
    [
        &hex("00 80 00000000000000")[..],
        &[code],
        &long_compound(0xd0, fields),
    ]
    .concat()
}

/// Our first bytes are those that a hub has taken from another client, for the login.
#[test]
fn both_headers_are_those_of_the_standard() {
    assert_eq!(SASL_HEADER, hex("41 4d 51 50 03 01 00 00")[..]);
    assert_eq!(AMQP_HEADER, hex("41 4d 51 50 00 01 00 00")[..]);
}

#[test]
fn our_commands_are_written_as_the_standard_has_them() {
    let host = long(0xb1, b"h");
    let login = write::frame(FrameKind::Sasl, 0, MOST, |to| {
        write::sasl_init(to, "MSSBCBS");
    });
    let contents = ours(0x41, &[&long(0xb3, b"MSSBCBS"), NULL, NULL]);
    let size = u32::try_from(contents.len() + 8).unwrap().to_be_bytes();
    let frame = [&size[..], &hex("02 01 0000"), &contents].concat();
    assert_eq!(login.unwrap(), frame);
    let open = OurOpen {
        container: "c",
        host: "h",
        max_frame_size: 65_536,
        channel_max: 1,
        idle_time_out: 60_000,
    };
    assert_eq!(
        written(|to| open.write(to)),
        ours(
            0x10,
            &[
                &long(0xb1, b"c"),
                &host,
                &uint(65_536),
                &ushort(1),
                &uint(60_000)
            ]
        )
    );
    let begin = OurBegin {
        next_outgoing_id: 1,
        incoming_window: 2,
        outgoing_window: 3,
        handle_max: 4,
    };
    assert_eq!(
        written(|to| begin.write(to)),
        ours(0x11, &[NULL, &uint(1), &uint(2), &uint(3), &uint(4)])
    );
}

#[test]
fn our_attach_is_written_as_the_standard_has_it() {
    let name = long(0xb1, b"n");
    let receiver = OurAttach {
        name: "n",
        handle: 1,
        role: Role::Receiver,
        is_sent_settled: false,
        source: Some("s"),
        selector: Some("e"),
        target: None,
        max_message_size: Some(2),
    };
    let filter = [&hex("00 80 0000468c00000004")[..], &long(0xb1, b"e")].concat();
    let filters = long_compound(0xd1, &[&long(0xb3, SELECTOR.as_bytes()), &filter]);
    let source = ours(
        0x28,
        &[
            &long(0xb1, b"s"),
            NULL,
            NULL,
            NULL,
            NULL,
            NULL,
            NULL,
            &filters,
        ],
    );
    assert_eq!(
        written(|to| receiver.write(to)),
        ours(
            0x12,
            &[
                &name,
                &uint(1),
                TRUE,
                &hex("50 00"),
                &hex("50 00"),
                &source,
                &ours(0x29, &[NULL]),
                NULL,
                NULL,
                NULL,
                &hex("80 0000000000000002")
            ]
        )
    );
    let sender = OurAttach {
        role: Role::Sender,
        is_sent_settled: true,
        selector: None,
        target: Some("t"),
        max_message_size: None,
        ..receiver
    };
    let (source, target) = (
        ours(0x28, &[&long(0xb1, b"s")]),
        ours(0x29, &[&long(0xb1, b"t")]),
    );
    assert_eq!(
        written(|to| sender.write(to)),
        ours(
            0x12,
            &[
                &name,
                &uint(1),
                FALSE,
                &hex("50 01"),
                &hex("50 00"),
                &source,
                &target,
                NULL,
                NULL,
                &uint(0),
                NULL
            ]
        )
    );
}

#[test]
fn our_flows_and_endings_are_written_as_the_standard_has_them() {
    let mut flow = OurFlow {
        next_incoming_id: Some(1),
        incoming_window: 2,
        next_outgoing_id: 3,
        outgoing_window: 4,
        link: Some(OurLinkFlow {
            handle: 5,
            delivery_count: 6,
            credit: 7,
            drain: true,
        }),
    };
    assert_eq!(
        written(|to| flow.write(to)),
        ours(
            0x13,
            &[
                &uint(1),
                &uint(2),
                &uint(3),
                &uint(4),
                &uint(5),
                &uint(6),
                &uint(7),
                NULL,
                TRUE
            ]
        )
    );
    flow.link = None;
    flow.next_incoming_id = None;
    assert_eq!(
        written(|to| flow.write(to)),
        ours(0x13, &[NULL, &uint(2), &uint(3), &uint(4)])
    );
    let message = |to: &mut Values| {
        to.described(0x77, |to| {
            to.map(|to| {
                to.string("made-up");
                to.timestamp(-2);
            });
        })
    };
    assert_eq!(
        written(|to| write::transfer(to, 1, 2, message)),
        [
            &ours(
                0x14,
                &[
                    &uint(1),
                    &uint(2),
                    &long(0xb0, &[0, 0, 0, 2]),
                    &uint(0),
                    TRUE
                ]
            )[..],
            &hex("00 80 0000000000000077"),
            &long_compound(
                0xd1,
                &[&long(0xb1, b"made-up"), &hex("83 fffffffffffffffe")]
            )
        ]
        .concat()
    );
    assert_eq!(
        written(|to| write::accept(to, 1, 2)),
        ours(0x15, &[TRUE, &uint(1), &uint(2), TRUE, &ours(0x24, &[])])
    );
    assert_eq!(
        written(|to| write::detach(to, 1)),
        ours(0x16, &[&uint(1), TRUE])
    );
    assert_eq!(written(write::end), ours(0x17, &[]));
    assert_eq!(written(write::close), ours(0x18, &[]));
    let (life, size) = first_frame(&SIGN_OF_LIFE, 8).ok().flatten().unwrap();
    assert_eq!(
        (life.kind, life.channel, life.contents, size),
        (FrameKind::Amqp, 0, &[][..], 8)
    );
}

#[test]
fn a_frame_is_never_larger_than_the_hub_allows() {
    let name = "x".repeat(1_000);
    let contents = |to: &mut Values| to.string(&name);
    let size = write::frame(FrameKind::Sasl, 0, MOST, contents)
        .unwrap()
        .len();
    assert!(write::frame(FrameKind::Sasl, 0, size, contents).is_ok());
    let refused = write::frame(FrameKind::Sasl, 0, size - 1, contents);
    assert_eq!(refused, Err(NotWritten::TooLarge));
}

/// Texts and bytes of the hub's, and those of a message, don't show in the types that borrow them.
#[test]
fn no_value_shows_what_is_in_it() {
    use super::super::cursor::Cursor;
    use super::super::items::Items;
    use super::super::value::Value;

    let secret = "made-up-secret";
    let values = [
        string(secret),
        symbol(secret),
        binary(secret.as_bytes()),
        list(&[&string(secret)]),
        map(&[&string(secret), NULL]),
    ];
    for (place, bytes) in values.iter().enumerate() {
        let mut cursor = Cursor::new(bytes, 0);
        let before = format!("{cursor:?}");
        let value = cursor.read().unwrap();
        let mut shown = format!("{before} {value:?} {value:#?}");
        if let Value::List(compound) | Value::Map(compound) = value {
            shown += &format!("{compound:?} {:?}", Items::new(compound));
        }
        // The bytes as numbers would do as well. The message doesn't repeat what was found.
        assert!(
            !shown.contains(secret) && !shown.contains("109, 97"),
            "value {place} shows what is in it"
        );
    }
}

#[test]
fn a_login_has_no_other_outcome_than_the_standards() {
    assert_eq!(login(&command(0x44, &[&hex("50 05")])), Err(InvalidValue));
}

#[test]
fn a_delivery_tag_has_at_most_32_bytes() {
    let with = |length| command(0x14, &[&uint(0), &uint(0), &binary(&vec![7; length])]);
    assert!(matches!(read(&with(32)), Command::Transfer(_)));
    refused(&with(33), InvalidValue);
}

#[test]
fn no_body_shows_what_is_in_it() {
    let secret = b"made-up-secret".as_slice();
    let bodies = [
        Body::Data(secret),
        Body::SeveralData(secret),
        Body::Encoded(secret),
    ];
    let shown = bodies.map(|body| {
        let sections = Sections {
            body,
            ..Sections::default()
        };
        format!("{sections:?}")
    });
    for (shown, kind) in shown.iter().zip(["Data", "SeveralData", "Encoded"]) {
        assert!(shown.ends_with(&format!("body: {kind} }}")), "{kind}");
    }
}

#[test]
fn a_token_is_handed_over_in_a_message() {
    let message = PutToken {
        id: "question",
        answer_to: "address",
        audience: "amqp://host/hub",
        runs_out: 2,
        token: "made-up",
    };
    let text = |text: &str| long(0xb1, text.as_bytes());
    let entries = [
        text("operation"),
        text("put-token"),
        text("type"),
        text("jwt"),
        text("name"),
        text("amqp://host/hub"),
        text("expiration"),
        hex("83 0000000000000002"),
    ];
    let entries: Vec<&[u8]> = entries.iter().map(Vec::as_slice).collect();
    assert_eq!(
        written(|to| message.write(to)),
        [
            &ours(
                0x73,
                &[&text("question"), NULL, NULL, NULL, &text("address")]
            )[..],
            &hex("00 80 0000000000000074"),
            &long_compound(0xd1, &entries),
            &hex("00 80 0000000000000077"),
            &text("made-up"),
        ]
        .concat()
    );
}
