//! What we write against what an AMQP library writes for the same values: `testdata/amqp/library-commands.json`. The library isn't needed
//! here. A program in `spikes/renew-rust/` made the file with it.

use std::path::Path;

use super::super::amqp::frame::FrameKind;
use super::super::amqp::read::Role;
use super::super::amqp::write::{self, OurAttach, OurBegin, OurFlow, OurLinkFlow, OurOpen, Values};
use super::super::cursor::Cursor;
use super::super::items::Items;
use super::super::value::Value;
use super::bytes::hex;
use crate::canonical_form::json_of;

/// The value that begins here as text. Two forms of one value give the same text, and two types of number don't.
fn plain(cursor: &mut Cursor<'_>) -> String {
    let start = cursor.position();
    if cursor.take_descriptor() {
        let descriptor = plain(cursor);
        return format!("{descriptor}:{}", plain(cursor));
    }
    let code = cursor.code().unwrap();
    let mut inside = cursor.clone();
    match cursor.read().unwrap() {
        Value::Null => "null".to_owned(),
        Value::Boolean(value) => value.to_string(),
        Value::Unsigned(value) => match code {
            0x50 => format!("ubyte {value}"),
            0x60 => format!("ushort {value}"),
            _ => format!("uint {value}"),
        },
        Value::Ulong(value) => format!("ulong {value:#x}"),
        Value::Binary(bytes) => format!("binary {bytes:02x?}"),
        Value::String(text) => format!("{text:?}"),
        Value::Symbol(name) => format!("symbol {name}"),
        Value::List(compound) | Value::Map(compound) => {
            let is_list = inside.is_at_list();
            inside = Cursor::new(compound.bytes, compound.position);
            let mut values: Vec<_> = (0..compound.count).map(|_| plain(&mut inside)).collect();
            assert!(inside.at_end() && Items::new(compound).next().is_ok());
            while is_list && values.last().is_some_and(|last| last == "null") {
                values.pop();
            }
            let [open, close] = if is_list { ['[', ']'] } else { ['{', '}'] };
            format!("{open}{}{close}", values.join(", "))
        }
        Value::Signed(_)
        | Value::Long(_)
        | Value::Float(_)
        | Value::Double(_)
        | Value::Char(_)
        | Value::Timestamp(_)
        | Value::Decimal
        | Value::Uuid(_)
        | Value::Array
        | Value::Described
        | Value::Invalid(_) => panic!("no command has this, at {start}"),
    }
}

/// The values of a command.
fn values_of(bytes: &[u8]) -> String {
    let mut cursor = Cursor::new(bytes, 0);
    let values = plain(&mut cursor);
    assert!(cursor.at_end());
    values
}

fn ours(contents: impl Fn(&mut Values)) -> String {
    let frame = write::frame(FrameKind::Amqp, 0, 65_536, contents).unwrap();
    values_of(&frame[8..])
}

fn attach(role: Role) -> OurAttach<'static> {
    OurAttach {
        name: "link",
        handle: 1,
        role,
        is_sent_settled: false,
        source: None,
        selector: None,
        target: None,
        max_message_size: None,
    }
}

/// `by_default` are the places where we write what holds anyway if nothing stands there, and the library writes nothing: our text there, and
/// the library's.
#[track_caller]
fn same(name: &str, contents: impl Fn(&mut Values), by_default: &[(&str, &str)]) {
    let path =
        Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/amqp/library-commands.json");
    let bytes = hex(json_of(&path)[name].as_str().unwrap());
    let mut ours = ours(contents);
    for (written, left_out) in by_default {
        assert_eq!(ours.matches(written).count(), 1, "{name}: {written}");
        ours = ours.replace(written, left_out);
    }
    assert_eq!(ours, values_of(&bytes), "{name}");
}

#[test]
fn our_connection_and_session_are_those_of_the_library() {
    same("sasl-init", |to| write::sasl_init(to, "MSSBCBS"), &[]);
    let open = OurOpen {
        container: "container",
        host: "host.example",
        max_frame_size: 65_536,
        channel_max: 1,
        idle_time_out: 60_000,
    };
    same("open", |to| open.write(to), &[]);
    let begin = OurBegin {
        next_outgoing_id: 1,
        incoming_window: 2_048,
        outgoing_window: 3,
        handle_max: 1,
    };
    same("begin", |to| begin.write(to), &[]);
    same("end", write::end, &[]);
    same("close", write::close, &[]);
}

#[test]
fn our_links_are_those_of_the_library() {
    // The receiver settles first.
    let first = "ubyte 0, ulong 0x28";
    let receiver = OurAttach {
        source: Some("hub/ConsumerGroups/group/Partitions/0"),
        selector: Some("amqp.annotation.x-opt-sequence-number >= '7'"),
        max_message_size: Some(2 << 20),
        ..attach(Role::Receiver)
    };
    same(
        "attach-receiver",
        |to| receiver.write(to),
        &[(first, "null, ulong 0x28")],
    );
    let sender = OurAttach {
        is_sent_settled: true,
        source: Some("reply"),
        target: Some("$cbs"),
        ..attach(Role::Sender)
    };
    same(
        "attach-sender",
        |to| sender.write(to),
        &[(first, "null, ulong 0x28")],
    );
    same("detach", |to| write::detach(to, 1), &[]);
}

#[test]
fn what_we_send_on_a_link_is_that_of_the_library() {
    let flow = OurFlow {
        next_incoming_id: Some(4),
        incoming_window: 2_048,
        next_outgoing_id: 1,
        outgoing_window: 3,
        link: Some(OurLinkFlow {
            handle: 1,
            delivery_count: 5,
            credit: 6,
            drain: false,
        }),
    };
    same("flow", |to| flow.write(to), &[(", null, false]", "]")]);
    same("transfer", |to| write::transfer(to, 1, 2, |_| ()), &[]);
    same("accept", |to| write::accept(to, 3, 9), &[]);
}
