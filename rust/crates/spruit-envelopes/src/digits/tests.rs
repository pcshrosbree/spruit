//! The two forms of a number, and hexadecimal digits.

use crate::digits;

#[test]
fn a_padded_number_has_twenty_digits() {
    assert_eq!(digits::padded("00000000000000000000"), Some(0));
    assert_eq!(digits::padded("00000000000000000042"), Some(42));
    assert_eq!(digits::padded("09223372036854775807"), Some(i64::MAX));
    for text in [
        "",
        "42",
        "0000000000000000042",
        "000000000000000000042",
        "09223372036854775808",
        "99999999999999999999",
        "+0000000000000000042",
        "-0000000000000000042",
        " 0000000000000000042",
        "0000000000000000004\n",
        "0000000000000000004:",
        "000000000000000000\u{664}",
    ] {
        assert_eq!(digits::padded(text), None, "{text:?}");
    }
}

#[test]
fn a_plain_number_has_no_leading_zero() {
    assert_eq!(digits::plain("0"), Some(0));
    assert_eq!(digits::plain("10"), Some(10));
    assert_eq!(digits::plain("9223372036854775807"), Some(i64::MAX));
    for text in [
        "",
        "00",
        "01",
        "+1",
        "-1",
        " 1",
        "1 ",
        "a",
        "9223372036854775808",
    ] {
        assert_eq!(digits::plain(text), None, "{text:?}");
    }
}

#[test]
fn hexadecimal_digits_are_small() {
    assert_eq!(
        digits::small_hexadecimal("0123456789abcdef"),
        Some(0x0123_4567_89ab_cdef)
    );
    assert_eq!(digits::small_hexadecimal(&"f".repeat(32)), Some(u128::MAX));
    for text in ["A", "F", "g", "/", ":", "`", "+1", " 1", "\u{661}"] {
        assert_eq!(digits::small_hexadecimal(text), None, "{text:?}");
    }
}

#[test]
fn a_written_number_has_twenty_digits() {
    for (number, text) in [
        (0, "00000000000000000000"),
        (42, "00000000000000000042"),
        (i64::MAX, "09223372036854775807"),
    ] {
        assert_eq!(digits::to_padded(number).as_str(), text);
        assert_eq!(digits::padded(text), Some(number));
    }
}

#[test]
fn written_hexadecimal_digits_are_small_and_the_lowest_ones() {
    let value = 0x0123_4567_89ab_cdef;
    assert_eq!(
        digits::to_small_hexadecimal::<16>(value).as_str(),
        "0123456789abcdef"
    );
    assert_eq!(
        digits::to_small_hexadecimal::<8>(value).as_str(),
        "89abcdef"
    );
    assert_eq!(
        digits::to_small_hexadecimal::<18>(value).as_str(),
        "000123456789abcdef"
    );
    assert_eq!(
        digits::to_small_hexadecimal::<32>(u128::MAX).as_str(),
        "f".repeat(32)
    );
}
