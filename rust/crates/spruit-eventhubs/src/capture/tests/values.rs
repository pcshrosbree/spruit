//! Numbers, lengths, text and unions.

use proptest::prelude::*;

use super::{MORE, long, sized};
use crate::capture::cursor::Cursor;
use crate::capture::error::DecodeError;

/// Nine bytes that all go on, and what follows them.
fn after_nine_bytes(first_nine: u8, rest: &[u8]) -> Vec<u8> {
    [[first_nine; 9].as_slice(), rest].concat()
}

#[test]
fn a_tenth_byte_may_hold_one_bit() {
    let input = after_nine_bytes(0xff, &[1]);
    assert_eq!(Cursor::new(&input).read_long("long"), Ok(i64::MIN));
}

#[test]
fn a_tenth_byte_may_hold_nothing() {
    let input = after_nine_bytes(MORE, &[0]);
    assert_eq!(Cursor::new(&input).read_long("long"), Ok(0));
}

#[test]
fn a_tenth_byte_that_holds_more_is_refused() {
    let input = after_nine_bytes(0xff, &[2]);
    let refused = Err(DecodeError::VarintOverflow { offset: 0 });
    assert_eq!(Cursor::new(&input).read_long("long"), refused);
}

/// The tenth byte says that an eleventh follows. That is refused at once, whether or not there is one.
#[test]
fn a_long_that_goes_on_after_ten_bytes_is_refused() {
    for rest in [[MORE].as_slice(), &[MORE, 0]] {
        let input = after_nine_bytes(MORE, rest);
        let refused = Err(DecodeError::VarintOverflow { offset: 0 });
        assert_eq!(Cursor::new(&input).read_long("long"), refused);
    }
}

#[test]
fn a_long_may_be_longer_than_it_need_be() {
    assert_eq!(Cursor::new(&[0x82, 0x00]).read_long("long"), Ok(1));
}

#[test]
fn a_long_that_is_cut_short_is_refused_at_its_start() {
    let refused = Err(DecodeError::Truncated {
        offset: 0,
        end: 2,
        what: "long",
    });
    assert_eq!(Cursor::new(&[MORE, MORE]).read_long("long"), refused);
}

#[test]
fn a_double_keeps_its_bits() {
    let signalling = 0x7ff0_0000_0000_0001_u64;
    let read = Cursor::new(&signalling.to_le_bytes()).read_double("double");
    assert_eq!(read.map(f64::to_bits), Ok(signalling));
}

#[test]
fn a_double_that_is_cut_short_is_refused() {
    let refused = Err(DecodeError::Truncated {
        offset: 0,
        end: 7,
        what: "double",
    });
    assert_eq!(Cursor::new(&[0; 7]).read_double("double"), refused);
}

#[test]
fn a_negative_length_is_refused() {
    let refused = Err(DecodeError::NegativeLength {
        offset: 0,
        value: -1,
        what: "bytes",
    });
    assert_eq!(Cursor::new(&long(-1)).read_bytes("bytes"), refused);
}

#[test]
fn a_length_may_reach_the_end() {
    let input = sized(b"abc");
    let whole: Result<&[u8], _> = Ok(b"abc");
    assert_eq!(Cursor::new(&input).read_bytes("bytes"), whole);
}

/// The second length would be 0 if it were cut to 32 bits.
#[test]
fn a_length_past_the_end_is_refused() {
    for length in [1, 1_u64 << 32] {
        let input = long(length.cast_signed());
        let refused = Err(DecodeError::LengthExceedsInput {
            offset: 0,
            length,
            available: 0,
            what: "bytes",
        });
        assert_eq!(Cursor::new(&input).read_bytes("bytes"), refused);
    }
}

#[test]
fn text_beyond_ascii_is_read() {
    let input = sized("é".as_bytes());
    assert_eq!(Cursor::new(&input).read_str("text"), Ok("é"));
}

#[test]
fn text_that_is_not_utf8_is_refused_at_its_start() {
    let refused = Err(DecodeError::InvalidUtf8 {
        offset: 1,
        what: "text",
    });
    assert_eq!(Cursor::new(&sized(&[b'a', 0xff])).read_str("text"), refused);
}

const BRANCHES: [char; 3] = ['a', 'b', 'c'];

#[test]
fn a_union_index_names_its_branch() {
    for (index, branch) in [(0, 'a'), (1, 'b'), (2, 'c')] {
        let input = long(index);
        let read = Cursor::new(&input).read_union(&BRANCHES, "union");
        assert_eq!(read, Ok(branch));
    }
}

/// The last two would be 1 if they were cut to 32 bits.
#[test]
fn a_union_index_that_names_no_branch_is_refused() {
    for index in [-1, 3, (1 << 32) + 1, i64::MIN + 1] {
        let refused = Err(DecodeError::UnionIndexOutOfRange {
            offset: 0,
            index,
            branches: BRANCHES.len(),
            what: "union",
        });
        let input = long(index);
        let read = Cursor::new(&input).read_union(&BRANCHES, "union");
        assert_eq!(read, refused);
    }
}

/// The place of a fault counts from the start of the input, not from the last read.
#[test]
fn a_fault_is_placed_from_the_start_of_the_input() {
    let input = [long(0), after_nine_bytes(0xff, &[2])].concat();
    let mut cursor = Cursor::new(&input);
    assert_eq!(cursor.read_long("long"), Ok(0));
    let refused = Err(DecodeError::VarintOverflow { offset: 1 });
    assert_eq!(cursor.read_long("long"), refused);
}

/// The bytes there start at place 5. Those of another place must not be given out for the ones asked for.
#[test]
fn nothing_is_read_from_a_place_before_the_bytes_that_are_there() {
    assert_eq!(Cursor::in_part(&[2, 4], 5, 0, 5).read_long("long"), Ok(1));
    assert_eq!(Cursor::in_part(&[2, 4], 5, 0, 6).read_long("long"), Ok(2));
    let refused = Cursor::in_part(&[2, 4], 5, 0, 4).read_long("long");
    assert!(
        matches!(
            refused,
            Err(DecodeError::Truncated {
                end: 7,
                what: "long",
                ..
            })
        ),
        "{refused:?}"
    );
}

/// The input ends at place 10, and the bytes there at 7. The second cursor starts behind them.
#[test]
fn the_bytes_left_are_those_up_to_the_inputs_end() {
    assert_eq!(Cursor::in_part(&[0; 2], 5, 3, 6).remaining(), 4);
    assert_eq!(Cursor::in_part(&[0; 2], 5, 3, 8).remaining(), 2);
}

/// The input stays as it was.
#[test]
fn an_input_cannot_be_narrowed_to_more_than_it_has() {
    let mut cursor = Cursor::new(&[0; 8]);
    let refused = DecodeError::Truncated {
        offset: 0,
        end: 8,
        what: "block",
    };
    assert_eq!(cursor.narrow(9, "block").unwrap_err(), refused);
    assert_eq!(cursor.remaining(), 8);
}

/// The eighth byte is there, but after the end of the narrowed input.
#[test]
fn a_double_cannot_reach_past_the_end_of_a_narrowed_input() {
    let mut cursor = Cursor::new(&[0; 8]);
    assert!(cursor.narrow(7, "block").is_ok());
    let refused = Err(DecodeError::Truncated {
        offset: 0,
        end: 7,
        what: "double",
    });
    assert_eq!(cursor.read_double("double"), refused);
}

proptest! {
    /// Every `long` is read back as it was written.
    ///
    /// **What this proves:** the reader undoes the encoding, and reads no byte too many.
    ///
    /// **Why random inputs matter:** a mistake in one group of seven bits shows only for values that
    /// use that group, and hand-picked values use few of them.
    ///
    /// **Parameters:** `value`: any `long`. `shift`: 0 to 63 bits, by which it is made smaller, so that
    /// every length of the encoding comes up.
    #[test]
    fn a_long_is_read_back(value: i64, shift in 0_u32..64) {
        let value = value >> shift;
        let input = [long(value), vec![MORE]].concat();
        let mut cursor = Cursor::new(&input);
        prop_assert_eq!(cursor.read_long("long"), Ok(value));
        prop_assert_eq!(cursor.remaining(), 1);
    }
}
