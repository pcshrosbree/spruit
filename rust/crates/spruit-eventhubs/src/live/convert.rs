//! Gives a value of a live message the type that Capture would store it with (EVENT-9, EVENT-11, EVENT-13).

use std::fmt::{self, Write as _};

use super::value::Value;
use crate::capture::PropertyValue;
use crate::capture::batch::BatchError;
use crate::event::time;

/// What an annotation or a field has in place of a time before the year 1.
const EARLIEST: &str = "0001-01-01T00:00:00.0000000Z";

// The parts of a 32-bit and of a 64-bit floating-point number.
const FLOAT_SIGN: u32 = 0x8000_0000;
const FLOAT_FRACTION: u32 = 0x007f_ffff;
const DOUBLE_EXPONENT: u64 = 0x7ff0_0000_0000_0000;
/// The sign moves by the difference of the two sizes, the fraction by that of the two fractions.
const SIGN_SHIFT: u32 = 32;
const FRACTION_SHIFT: u32 = 29;

/// Where a value stands. Some rules depend on it.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum Place {
    /// Among the application properties. A time before the year 1 is lost here.
    Property,
    /// Among the annotations, or in a field of the properties section other than the two ids.
    Annotation,
    /// The message id or the correlation id from the properties section. Numbers and bytes become text (EVENT-11).
    Id,
}

/// More than any text that is made here needs, but for the bytes of an id.
const MADE: usize = 40;

/// The stored form of a value, or `None` if it has none and is dropped. A text that is made here is written into `made`,
/// which is emptied first. It is an error if there is no memory for that.
pub(super) fn convert<'v>(
    value: Value<'v>,
    place: Place,
    made: &'v mut String,
) -> Result<Option<PropertyValue<'v>>, BatchError> {
    let needed = if let (Place::Id, Value::Binary(bytes)) = (place, value) {
        // Two digits for each.
        bytes.len().saturating_mul(2)
    } else {
        MADE
    };
    made.clear();
    made.try_reserve(needed)
        .map_err(|_| BatchError::Allocation(needed))?;
    Ok(converted(value, place, made))
}

/// The same, with the memory that it needs in `made`.
fn converted<'v>(
    value: Value<'v>,
    place: Place,
    made: &'v mut String,
) -> Option<PropertyValue<'v>> {
    let written = match (place, value) {
        (_, Value::Null) => return Some(PropertyValue::Null),
        (_, Value::String(text) | Value::Symbol(text)) => return Some(PropertyValue::String(text)),
        (Place::Id, Value::Signed(number)) => write!(made, "{number}"),
        (Place::Id, Value::Long(number)) => write!(made, "{number}"),
        (Place::Id, Value::Unsigned(number)) => write!(made, "{number}"),
        (Place::Id, Value::Ulong(number)) => write!(made, "{number}"),
        (Place::Id, Value::Binary(bytes)) => {
            bytes.iter().try_for_each(|byte| write!(made, "{byte:02X}"))
        }
        (_, Value::Binary(bytes)) => return Some(PropertyValue::Bytes(bytes)),
        (_, Value::Boolean(is_true)) => return Some(PropertyValue::Long(is_true.into())),
        (_, Value::Signed(number)) => return Some(PropertyValue::Long(number.into())),
        (_, Value::Unsigned(number)) => return Some(PropertyValue::Long(number.into())),
        (_, Value::Long(number)) => return Some(PropertyValue::Long(number)),
        (_, Value::Ulong(number)) => return i64::try_from(number).ok().map(PropertyValue::Long),
        (_, Value::Float(bits)) => return Some(PropertyValue::Double(widened(bits))),
        (_, Value::Double(bits)) => return Some(PropertyValue::Double(f64::from_bits(bits))),
        // One unit of UTF-16 is all that Capture stores. Half a pair is no character, so `char` has none.
        (_, Value::Char(number)) => {
            made.push(char::from_u32(u16::try_from(number).ok()?.into())?);
            Ok(())
        }
        (_, Value::Uuid(bytes)) => write_uuid(made, bytes),
        (_, Value::Timestamp(milliseconds)) if time::in_range(milliseconds) => {
            write_time(made, milliseconds)
        }
        (Place::Annotation | Place::Id, Value::Timestamp(..0)) => made.write_str(EARLIEST),
        (
            _,
            Value::Timestamp(_)
            | Value::Decimal
            | Value::List(_)
            | Value::Map(_)
            | Value::Array
            | Value::Described
            | Value::Invalid(_),
        ) => return None,
    };
    // To write into a `String` gives no error. If it did, the value would be dropped and named, not made up.
    written.ok().map(|()| PropertyValue::String(made))
}

/// Makes a `double` of a `float` without a loss. A NaN keeps its sign and its fraction bit for bit, which a conversion by the processor does
/// not promise.
fn widened(bits: u32) -> f64 {
    let number = f32::from_bits(bits);
    if !number.is_nan() {
        return number.into();
    }
    let sign = u64::from(bits & FLOAT_SIGN) << SIGN_SHIFT;
    let fraction = u64::from(bits & FLOAT_FRACTION) << FRACTION_SHIFT;
    f64::from_bits(sign | DOUBLE_EXPONENT | fraction)
}

/// Such as `2026-12-18T03:48:48.6900000Z`. A message has no more than milliseconds, so the last four digits are zeros.
fn write_time(made: &mut String, milliseconds: i64) -> fmt::Result {
    let [year, month, day, hour, minute, second, fraction] = time::date_and_time(milliseconds);
    write!(
        made,
        "{year:04}-{month:02}-{day:02}T{hour:02}:{minute:02}:{second:02}.{fraction:03}0000Z"
    )
}

fn write_uuid(made: &mut String, bytes: [u8; 16]) -> fmt::Result {
    /// The bytes before which a hyphen stands.
    const HYPHENS: [usize; 4] = [4, 6, 8, 10];
    for (place, byte) in bytes.iter().enumerate() {
        if HYPHENS.contains(&place) {
            made.push('-');
        }
        write!(made, "{byte:02x}")?;
    }
    Ok(())
}
