//! What becomes of each kind of value.

use super::super::convert::{Place, convert};
use super::super::message_error::MessageFault;
use super::super::value::{Compound, Value};
use crate::capture::PropertyValue;

const PLACES: [Place; 3] = [Place::Property, Place::Annotation, Place::Id];
/// 0001-01-01T00:00:00.000Z and 9999-12-31T23:59:59.999Z.
const FIRST: i64 = -62_135_596_800_000;
const LAST: i64 = 253_402_300_799_999;

#[track_caller]
fn check(value: Value<'_>, places: &[Place], expected: Option<PropertyValue<'_>>) {
    for place in places {
        // What an earlier value has left behind must not show.
        let mut made = String::from("left over");
        assert_eq!(
            convert(value, *place, &mut made),
            Ok(expected),
            "as {place:?}"
        );
    }
}

#[test]
fn a_value_with_a_stored_type_stays_as_it_is() {
    use PropertyValue::{Bytes, Double, Long, Null, String};
    check(Value::Null, &PLACES, Some(Null));
    check(Value::String("a"), &PLACES, Some(String("a")));
    check(Value::Symbol("a"), &PLACES, Some(String("a")));
    let not_ids = &PLACES[..2];
    check(Value::Binary(&[1, 0xab]), not_ids, Some(Bytes(&[1, 0xab])));
    for number in [i64::MIN, -1, 0, i64::MAX] {
        check(Value::Long(number), not_ids, Some(Long(number)));
    }
    for bits in [0x7ff0_0000_0000_0001, 1 << 63, 0x3ff8_0000_0000_0000] {
        check(
            Value::Double(bits),
            &PLACES,
            Some(Double(f64::from_bits(bits))),
        );
    }
}

#[test]
fn a_smaller_number_becomes_a_long() {
    let not_ids = &PLACES[..2];
    let cases = [
        (Value::Signed(i32::MIN), -2_147_483_648),
        (Value::Unsigned(u32::MAX), 4_294_967_295),
        (Value::Ulong(i64::MAX.cast_unsigned()), i64::MAX),
    ];
    for (value, expected) in cases {
        check(value, not_ids, Some(PropertyValue::Long(expected)));
    }
    // Also as an id: a boolean is neither a number nor bytes, so EVENT-11 leaves it to EVENT-9.
    check(Value::Boolean(true), &PLACES, Some(PropertyValue::Long(1)));
    check(Value::Boolean(false), &PLACES, Some(PropertyValue::Long(0)));
}

/// The example of EVENT-9 among them, and a signalling NaN, which arithmetic can turn into another one.
#[test]
fn a_float_is_widened_without_a_change() {
    let cases = [
        (0x7fc1_2345, 0x7ff8_2468_a000_0000),
        (0x7f80_0001, 0x7ff0_0000_2000_0000),
        (0xffc0_0000, 0xfff8_0000_0000_0000),
        (0x7f80_0000, 0x7ff0_0000_0000_0000),
        (0x8000_0000, 0x8000_0000_0000_0000),
        (0x3fc0_0000, 0x3ff8_0000_0000_0000),
    ];
    for (bits, expected) in cases {
        check(
            Value::Float(bits),
            &PLACES,
            Some(PropertyValue::Double(f64::from_bits(expected))),
        );
    }
}

#[test]
fn a_character_of_one_utf16_unit_becomes_text() {
    let cases = [
        (0x41, "A"),
        (0, "\0"),
        (0xd7ff, "\u{d7ff}"),
        (0xe000, "\u{e000}"),
        (0xffff, "\u{ffff}"),
    ];
    for (number, expected) in cases {
        check(
            Value::Char(number),
            &PLACES,
            Some(PropertyValue::String(expected)),
        );
    }
    // Each has its own line, which is what a failure names.
    check(Value::Char(0xd800), &PLACES, None);
    check(Value::Char(0xdfff), &PLACES, None);
    check(Value::Char(0x1_0000), &PLACES, None);
    check(Value::Char(u32::MAX), &PLACES, None);
}

#[test]
fn a_time_becomes_text_as_far_as_a_date_can_say_it() {
    let lost_before_the_first = &PLACES[1..];
    let cases = [
        (FIRST, "0001-01-01T00:00:00.0000000Z"),
        (-1, "1969-12-31T23:59:59.9990000Z"),
        (0, "1970-01-01T00:00:00.0000000Z"),
        (951_782_400_000, "2000-02-29T00:00:00.0000000Z"),
        (LAST, "9999-12-31T23:59:59.9990000Z"),
    ];
    for (milliseconds, expected) in cases {
        let expected = Some(PropertyValue::String(expected));
        check(Value::Timestamp(milliseconds), &PLACES, expected);
    }
    let first = Some(PropertyValue::String("0001-01-01T00:00:00.0000000Z"));
    check(Value::Timestamp(FIRST - 1), &[Place::Property], None);
    check(Value::Timestamp(FIRST - 1), lost_before_the_first, first);
    check(Value::Timestamp(i64::MIN), &[Place::Property], None);
    check(Value::Timestamp(i64::MIN), lost_before_the_first, first);
    check(Value::Timestamp(LAST + 1), &PLACES, None);
    check(Value::Timestamp(i64::MAX), &PLACES, None);
}

#[test]
fn a_uuid_becomes_lower_case_text() {
    let bytes = 0x0011_2233_4455_6677_8899_aabb_ccdd_eeff_u128.to_be_bytes();
    let expected = PropertyValue::String("00112233-4455-6677-8899-aabbccddeeff");
    check(Value::Uuid(bytes), &PLACES, Some(expected));
}

/// EVENT-11. Also a number that is too large for a `long`.
#[test]
fn an_id_becomes_text_whatever_number_or_bytes_it_was() {
    let cases = [
        (Value::Signed(-7), "-7"),
        (Value::Long(i64::MIN), "-9223372036854775808"),
        (Value::Unsigned(7), "7"),
        (Value::Ulong(u64::MAX), "18446744073709551615"),
        (Value::Binary(&[0x0a, 0xbc]), "0ABC"),
        (Value::Binary(&[]), ""),
    ];
    for (value, expected) in cases {
        check(value, &[Place::Id], Some(PropertyValue::String(expected)));
    }
}

#[test]
fn a_value_that_capture_cannot_store_is_dropped() {
    let compound = Compound {
        bytes: &[],
        position: 0,
        count: 0,
    };
    // Each has its own line, which is what a failure names.
    check(Value::Decimal, &PLACES, None);
    check(Value::List(compound), &PLACES, None);
    check(Value::Map(compound), &PLACES, None);
    check(Value::Array, &PLACES, None);
    check(Value::Described, &PLACES, None);
    check(Value::Invalid(MessageFault::InvalidValue), &PLACES, None);
    check(Value::Invalid(MessageFault::InvalidCount), &PLACES, None);
    check(Value::Ulong(1 << 63), &PLACES[..2], None);
}
