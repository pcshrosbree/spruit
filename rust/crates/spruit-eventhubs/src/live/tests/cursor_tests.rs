//! Single values, and what is in a list or a map.

use super::super::cursor::Cursor;
use super::super::items::Items;
use super::super::message_error::MessageFault;
use super::super::value::{Compound, Value};
use super::bytes::{NULL, TRUE, hex, list, long_compound, map, string};

/// Reads the one value that these bytes are.
#[track_caller]
fn only(input: &[u8]) -> Value<'_> {
    let mut cursor = Cursor::new(input, 0);
    let value = cursor.read().unwrap();
    assert!(cursor.at_end(), "{input:02x?} has bytes left over");
    value
}

#[track_caller]
fn refuse(input: &[u8], fault: MessageFault, position: usize) {
    assert_eq!(
        Cursor::new(input, 0).read(),
        Err(fault.at(position)),
        "{input:02x?}"
    );
}

/// Every type code of the standard, with a value and the most telling bytes that it can have.
fn every_form() -> [(&'static str, Value<'static>); 45] {
    let uuid = std::array::from_fn(|place| u8::try_from(place).unwrap());
    [
        ("40", Value::Null),
        ("41", Value::Boolean(true)),
        ("42", Value::Boolean(false)),
        ("56 00", Value::Boolean(false)),
        ("56 01", Value::Boolean(true)),
        ("50 ff", Value::Unsigned(255)),
        ("60 ff01", Value::Unsigned(0xff01)),
        ("70 ffffff01", Value::Unsigned(0xffff_ff01)),
        ("52 ff", Value::Unsigned(255)),
        ("43", Value::Unsigned(0)),
        ("80 ffffffffffffff01", Value::Ulong(0xffff_ffff_ffff_ff01)),
        ("53 ff", Value::Ulong(255)),
        ("44", Value::Ulong(0)),
        ("51 ff", Value::Signed(-1)),
        ("61 ff01", Value::Signed(-255)),
        ("71 ffffff01", Value::Signed(-255)),
        ("54 80", Value::Signed(-128)),
        ("81 ffffffffffffff01", Value::Long(-255)),
        ("55 80", Value::Long(-128)),
        ("72 7fc00001", Value::Float(0x7fc0_0001)),
        ("82 7ff8000000000001", Value::Double(0x7ff8_0000_0000_0001)),
        ("73 0001f600", Value::Char(0x1_f600)),
        ("83 ffffffffffffff01", Value::Timestamp(-255)),
        ("74 00000001", Value::Decimal),
        ("84 0000000000000001", Value::Decimal),
        ("94 00000000000000000000000000000001", Value::Decimal),
        ("98 000102030405060708090a0b0c0d0e0f", Value::Uuid(uuid)),
        ("a0 00", Value::Binary(&[])),
        ("a0 02 01ff", Value::Binary(&[1, 0xff])),
        ("b0 00000002 01ff", Value::Binary(&[1, 0xff])),
        ("a1 00", Value::String("")),
        ("a1 02 c3a9", Value::String("\u{e9}")),
        ("b1 00000002 c3a9", Value::String("\u{e9}")),
        ("a3 02 6162", Value::Symbol("ab")),
        ("b3 00000002 6162", Value::Symbol("ab")),
        ("45", Value::List(inside(&[], 1, 0))),
        ("c0 01 00", Value::List(inside(&[], 3, 0))),
        ("c0 03 02 4142", Value::List(inside(&[0x41, 0x42], 3, 2))),
        (
            "d0 00000006 00000002 4142",
            Value::List(inside(&[0x41, 0x42], 9, 2)),
        ),
        ("c1 01 00", Value::Map(inside(&[], 3, 0))),
        ("c1 03 02 4142", Value::Map(inside(&[0x41, 0x42], 3, 2))),
        (
            "d1 00000006 00000002 4142",
            Value::Map(inside(&[0x41, 0x42], 9, 2)),
        ),
        ("e0 03 01 50 01", Value::Array),
        ("f0 00000006 00000001 50 01", Value::Array),
        ("00 53 01 40", Value::Described),
    ]
}

#[test]
fn each_form_of_a_value_is_read() {
    for (digits, expected) in every_form() {
        assert_eq!(only(&hex(digits)), expected, "{digits}");
    }
}

fn inside(bytes: &[u8], position: usize, count: u32) -> Compound<'_> {
    Compound {
        bytes,
        position,
        count,
    }
}

/// The standard has 39 type codes, and 0 announces a descriptor. The other 216 bytes mean nothing.
#[test]
fn a_byte_that_names_no_type_is_refused() {
    let known: Vec<u8> = every_form()
        .iter()
        .map(|(digits, _)| hex(digits)[0])
        .collect();
    let distinct: std::collections::BTreeSet<_> = known.iter().collect();
    assert_eq!(distinct.len(), 40);
    for code in (0..=u8::MAX).filter(|code| !known.contains(code)) {
        let mut input = [0; 33];
        input[0] = code;
        refuse(&input, MessageFault::UnknownType, 0);
    }
}

#[test]
fn a_value_with_wrong_contents_does_not_hide_the_next_one() {
    use MessageFault::{InvalidCount, InvalidValue};
    let cases = [
        ("56 02", InvalidValue),
        ("a1 01 ff", InvalidValue),
        ("b1 00000001 ff", InvalidValue),
        ("a3 01 ff", InvalidValue),
        ("a3 02 c3a9", InvalidValue),
        ("b3 00000002 c3a9", InvalidValue),
        ("c0 02 02 41", InvalidCount),
        ("d0 00000005 00000002 41", InvalidCount),
        ("d0 00000004 ffffffff", InvalidCount),
        ("c1 02 01 41", InvalidCount),
        ("c1 02 02 41", InvalidCount),
        ("c0 00", InvalidCount),
        ("d1 00000003 000000", InvalidCount),
    ];
    for (digits, fault) in cases {
        let input = [hex(digits).as_slice(), TRUE].concat();
        let mut cursor = Cursor::new(&input, 0);
        assert_eq!(cursor.read(), Ok(Value::Invalid(fault)), "{digits}");
        assert_eq!(cursor.read(), Ok(Value::Boolean(true)), "{digits}");
        assert!(cursor.at_end(), "{digits}");
    }
}

/// No beginning of a value is a value itself.
#[test]
fn a_value_that_is_cut_anywhere_is_refused() {
    for (digits, value) in every_form() {
        let whole = hex(digits);
        for length in 0..whole.len() {
            // The parts of a described value have places of their own.
            let start = if value == Value::Described {
                [0, 1, 1, 3][length]
            } else {
                0
            };
            refuse(&whole[..length], MessageFault::Truncated, start);
        }
    }
}

/// The largest length that four bytes can say, and the largest that is positive as a signed number.
#[test]
fn a_length_beyond_the_input_is_refused() {
    for code in [0xb0, 0xb1, 0xb3, 0xd0, 0xd1, 0xf0] {
        for length in [u32::MAX, 0x7fff_ffff] {
            let input = [&[code], length.to_be_bytes().as_slice(), &[0]].concat();
            refuse(&input, MessageFault::Truncated, 0);
        }
    }
}

/// The descriptor has a descriptor too, and so has what it describes.
#[test]
fn a_described_value_ends_where_its_value_ends() {
    let input = hex("00  00 53 01 a1 01 61  00 53 02 c0 03 02 41 42  41");
    let mut cursor = Cursor::new(&input, 0);
    assert_eq!(cursor.read(), Ok(Value::Described));
    assert_eq!(cursor.read(), Ok(Value::Boolean(true)));
    assert!(cursor.at_end());
}

/// Reading these one inside the other would need the stack for each, and end the process.
#[test]
fn descriptors_without_end_are_refused() {
    let length = 20 * 1024 * 1024;
    refuse(&vec![0; length], MessageFault::Truncated, length);
}

#[test]
fn a_fault_inside_a_described_value_counts_only_if_it_hides_the_end() {
    assert_eq!(only(&hex("00 53 01 a1 01 ff")), Value::Described);
    assert_eq!(only(&hex("00 53 01 c1 02 01 41")), Value::Described);
    refuse(&hex("00 53 01 a1 02 61"), MessageFault::Truncated, 3);
    refuse(&hex("00 53 01"), MessageFault::Truncated, 3);
    refuse(&hex("00 53 01 01"), MessageFault::UnknownType, 3);
}

fn items_of(input: &[u8]) -> Items<'_> {
    let (Value::List(compound) | Value::Map(compound)) = only(input) else {
        panic!("{input:02x?} is no list and no map");
    };
    Items::new(compound)
}

#[test]
fn a_repeated_key_is_not_merged() {
    let values: [&[u8]; 4] = [&string("a"), TRUE, &string("a"), NULL];
    let key = Value::String("a");
    for input in [map(&values), long_compound(0xd1, &values)] {
        let mut items = items_of(&input);
        assert_eq!(items.next_entry(), Ok(Some((key, Value::Boolean(true)))));
        assert_eq!(items.next_entry(), Ok(Some((key, Value::Null))));
        assert_eq!(items.next_entry(), Ok(None));
    }
}

#[test]
fn a_list_without_values_gives_none() {
    for input in [hex("45"), list(&[])] {
        assert_eq!(items_of(&input).next(), Ok(None));
    }
}

#[test]
fn bytes_after_the_last_value_are_refused() {
    let input = hex("c0 03 01 41 42");
    let mut items = items_of(&input);
    assert_eq!(items.next(), Ok(Some(Value::Boolean(true))));
    assert_eq!(items.next(), Err(MessageFault::BytesLeftOver.at(4)));
}

/// It would fit into the message.
#[test]
fn a_value_that_runs_out_of_its_list_is_refused() {
    let input = [hex("c0 04 01 a1 05 61").as_slice(), b"bcdef"].concat();
    let Ok(Value::List(compound)) = Cursor::new(&input, 0).read() else {
        panic!("the list itself is sound");
    };
    assert_eq!(
        Items::new(compound).next(),
        Err(MessageFault::Truncated.at(3))
    );
}
