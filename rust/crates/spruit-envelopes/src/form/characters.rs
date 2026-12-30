//! Texts that don't come through Capture and a reader as they were.

/// How a value ends that Capture couldn't convert.
const ERROR_ENDING: &str = " cannot be converted to an Avro type";

/// The lowest and the highest time, which stand for times that Capture couldn't keep.
const TIMES_OUT_OF_RANGE: [&str; 2] =
    ["0001-01-01T00:00:00.0000000", "9999-12-31T23:59:59.9999999"];

/// The first byte of each character above U+FFFF in UTF-8 is this one or a higher one, and no other byte of a text is.
const FIRST_BYTE_ABOVE: u8 = 0xF0;

/// Whether a text has a control character or a noncharacter. A `str` can't hold half of a surrogate pair.
pub(crate) fn has_forbidden(text: &str) -> bool {
    text.chars()
        .any(|character| character.is_control() || is_noncharacter(character))
}

/// The 32 noncharacters in the middle, and the last two of each plane.
fn is_noncharacter(character: char) -> bool {
    matches!(character, '\u{FDD0}'..='\u{FDEF}') || u32::from(character) & 0xFFFE == 0xFFFE
}

pub(crate) fn has_above_the_basic_plane(text: &str) -> bool {
    text.bytes().any(|byte| byte >= FIRST_BYTE_ABOVE)
}

pub(crate) fn reads_as_an_error(text: &str) -> bool {
    text.ends_with(ERROR_ENDING) || TIMES_OUT_OF_RANGE.contains(&text)
}

#[cfg(test)]
mod tests;
