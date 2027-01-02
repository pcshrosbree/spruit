//! Decodes single values. The type codes are those of the AMQP 1.0 standard, part 1, section 1.6.

use std::fmt;

use super::items::Items;
use super::message_error::{MessageError, MessageFault};
use super::value::{Compound, Value};

/// Announces a descriptor and, behind that, the value it belongs to.
const DESCRIPTOR: u8 = 0x00;
const EMPTY_LIST: u8 = 0x45;
const SHORT_LIST: u8 = 0xc0;
const LONG_LIST: u8 = 0xd0;
const SHORT_MAP: u8 = 0xc1;
const LONG_MAP: u8 = 0xd1;
const SHORT_ARRAY: u8 = 0xe0;
const LONG_ARRAY: u8 = 0xf0;
const SHORT_SYMBOL: u8 = 0xa3;
const LONG_SYMBOL: u8 = 0xb3;

/// How many bytes the count takes, by the form of the list or map. They are part of the size that stands before them.
const SHORT_COUNT: usize = 1;
const LONG_COUNT: usize = 4;

/// Walks over a message or a part of it, without allocating. No read goes past the end.
///
/// There are two kinds of fault. Without a known end of a value, nothing behind it can be found either: that is an error.
/// Bad contents between known ends spoil that value alone, which is then [`Value::Invalid`].
#[derive(Clone)]
pub(super) struct Cursor<'m> {
    data: &'m [u8],
    /// The bytes of the message before `data`.
    before: usize,
    /// The place in `data`. It never lies behind its end.
    next: usize,
}

/// Without the bytes: they are the program's data, or a hub sent them.
impl fmt::Debug for Cursor<'_> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("Cursor")
            .field("position", &self.position())
            .finish_non_exhaustive()
    }
}

impl<'m> Cursor<'m> {
    /// Starts at the first byte of `data`, which is at `position` in the message.
    pub(super) fn new(data: &'m [u8], position: usize) -> Self {
        Self {
            data,
            before: position,
            next: 0,
        }
    }

    /// Where the next value starts in the message.
    pub(super) fn position(&self) -> usize {
        self.before.saturating_add(self.next)
    }

    pub(super) fn at_end(&self) -> bool {
        self.rest().is_empty()
    }

    fn rest(&self) -> &'m [u8] {
        self.data.get(self.next..).unwrap_or_default()
    }

    /// The type code of the next value. `None` at the end.
    pub(super) fn code(&self) -> Option<u8> {
        self.rest().first().copied()
    }

    /// Calls `each` with every symbol of the next value, which is an array of them, one alone, or null.
    pub(super) fn read_symbols(
        &mut self,
        mut each: impl FnMut(&'m str),
    ) -> Result<(), MessageError> {
        let start = self.position();
        let count_size = match self.code() {
            Some(SHORT_ARRAY) => SHORT_COUNT,
            Some(LONG_ARRAY) => LONG_COUNT,
            _ => {
                let value = self.read()?;
                if let Value::Symbol(name) = value {
                    each(name);
                } else if let Value::Invalid(fault) = value {
                    return Err(fault.at(start));
                } else if value != Value::Null {
                    return Err(MessageFault::WrongType.at(start));
                }
                return Ok(());
            }
        };
        self.byte(start)?;
        let array = self
            .compound(count_size, start)?
            .map_err(|fault| fault.at(start))?;
        let mut inside = Self::new(array.bytes, array.position);
        // One type code stands for all of them.
        let code = inside.byte(start)?;
        for _ in 0..array.count {
            let name = match code {
                SHORT_SYMBOL => symbol(inside.short_bytes(start)?),
                LONG_SYMBOL => symbol(inside.long_bytes(start)?),
                _ => return Err(MessageFault::WrongType.at(start)),
            };
            let Value::Symbol(name) = name else {
                return Err(MessageFault::InvalidValue.at(start));
            };
            each(name);
        }
        if inside.at_end() {
            Ok(())
        } else {
            Err(MessageFault::BytesLeftOver.at(inside.position()))
        }
    }

    /// Looks only at the type code of the next value, so this can be a list whose count is wrong.
    pub(super) fn is_at_list(&self) -> bool {
        matches!(self.rest(), [EMPTY_LIST | SHORT_LIST | LONG_LIST, ..])
    }

    /// Steps over the byte that announces a descriptor. `false` if there is none, and then nothing has moved.
    pub(super) fn take_descriptor(&mut self) -> bool {
        let found = matches!(self.rest(), [DESCRIPTOR, ..]);
        if found {
            self.next = self.next.saturating_add(1);
        }
        found
    }

    /// The next value. A described one is stepped over as a whole.
    pub(super) fn read(&mut self) -> Result<Value<'m>, MessageError> {
        if !self.take_descriptor() {
            return self.read_plain();
        }
        // Both halves can be described values again, to any depth. A recursion could be driven to the end of the stack, so this
        // keeps the number of values that are still due. It ends, since no round leaves the place where it was.
        let mut left: usize = 2;
        while left > 0 {
            if self.take_descriptor() {
                left = left.saturating_add(1);
            } else {
                self.read_plain()?;
                left = left.saturating_sub(1);
            }
        }
        Ok(Value::Described)
    }

    /// The entries of the next value, which has to be a map, for a message that is known to be broken. Neither the size nor
    /// the count is held against the bytes, so the sound entries at the front can still be had.
    pub(super) fn open_map(mut self) -> Result<Items<'m>, MessageError> {
        let start = self.position();
        let (size, count_size) = match self.byte(start)? {
            SHORT_MAP => (usize::from(self.byte(start)?), SHORT_COUNT),
            LONG_MAP => (self.length(start)?, LONG_COUNT),
            _ => return Err(MessageFault::WrongType.at(start)),
        };
        let Some(size) = size.checked_sub(count_size) else {
            return Err(MessageFault::InvalidCount.at(start));
        };
        let count = if count_size == SHORT_COUNT {
            u32::from(self.byte(start)?)
        } else {
            u32::from_be_bytes(self.array(start)?)
        };
        let rest = self.rest();
        let of = |bytes| Compound {
            bytes,
            position: self.position(),
            count,
        };
        Ok(match rest.get(..size) {
            Some(whole) => Items::new(of(whole)),
            None => Items::cut_off(of(rest)),
        })
    }

    /// The next value, if no descriptor announces itself.
    fn read_plain(&mut self) -> Result<Value<'m>, MessageError> {
        let start = self.position();
        Ok(match self.byte(start)? {
            0x40 => Value::Null,
            0x41 => Value::Boolean(true),
            0x42 => Value::Boolean(false),
            0x56 => match self.byte(start)? {
                0 => Value::Boolean(false),
                1 => Value::Boolean(true),
                _ => Value::Invalid(MessageFault::InvalidValue),
            },
            0x43 => Value::Unsigned(0),
            0x50 | 0x52 => Value::Unsigned(u32::from(self.byte(start)?)),
            0x60 => Value::Unsigned(u32::from(u16::from_be_bytes(self.array(start)?))),
            0x70 => Value::Unsigned(u32::from_be_bytes(self.array(start)?)),
            0x44 => Value::Ulong(0),
            0x53 => Value::Ulong(u64::from(self.byte(start)?)),
            0x80 => Value::Ulong(u64::from_be_bytes(self.array(start)?)),
            0x51 | 0x54 => Value::Signed(i32::from(self.byte(start)?.cast_signed())),
            0x61 => Value::Signed(i32::from(i16::from_be_bytes(self.array(start)?))),
            0x71 => Value::Signed(i32::from_be_bytes(self.array(start)?)),
            0x55 => Value::Long(i64::from(self.byte(start)?.cast_signed())),
            0x81 => Value::Long(i64::from_be_bytes(self.array(start)?)),
            0x72 => Value::Float(u32::from_be_bytes(self.array(start)?)),
            0x82 => Value::Double(u64::from_be_bytes(self.array(start)?)),
            0x73 => Value::Char(u32::from_be_bytes(self.array(start)?)),
            0x83 => Value::Timestamp(i64::from_be_bytes(self.array(start)?)),
            0x74 => self.skip(4, start, Value::Decimal)?,
            0x84 => self.skip(8, start, Value::Decimal)?,
            0x94 => self.skip(16, start, Value::Decimal)?,
            0x98 => Value::Uuid(self.array(start)?),
            0xa0 => Value::Binary(self.short_bytes(start)?),
            0xb0 => Value::Binary(self.long_bytes(start)?),
            0xa1 => text(self.short_bytes(start)?),
            0xb1 => text(self.long_bytes(start)?),
            SHORT_SYMBOL => symbol(self.short_bytes(start)?),
            LONG_SYMBOL => symbol(self.long_bytes(start)?),
            EMPTY_LIST => Value::List(Compound {
                bytes: &[],
                position: self.position(),
                count: 0,
            }),
            SHORT_LIST => self
                .compound(SHORT_COUNT, start)?
                .map_or_else(Value::Invalid, Value::List),
            LONG_LIST => self
                .compound(LONG_COUNT, start)?
                .map_or_else(Value::Invalid, Value::List),
            SHORT_MAP => map(self.compound(SHORT_COUNT, start)?),
            LONG_MAP => map(self.compound(LONG_COUNT, start)?),
            SHORT_ARRAY => {
                self.short_bytes(start)?;
                Value::Array
            }
            LONG_ARRAY => {
                self.long_bytes(start)?;
                Value::Array
            }
            _ => return Err(MessageFault::UnknownType.at(start)),
        })
    }

    /// The contents of a list or a map in the form with this `count_size`. An outer error means that its end is unknown, an
    /// inner one that only its count is wrong.
    fn compound(
        &mut self,
        count_size: usize,
        start: usize,
    ) -> Result<Result<Compound<'m>, MessageFault>, MessageError> {
        let inside = if count_size == SHORT_COUNT {
            self.short_bytes(start)?
        } else {
            self.long_bytes(start)?
        };
        let Some((count, bytes)) = inside.split_at_checked(count_size) else {
            return Ok(Err(MessageFault::InvalidCount));
        };
        let count = count.iter().fold(0_u32, |number, byte| {
            (number << u8::BITS) | u32::from(*byte)
        });
        // No value is shorter than a byte. From here on, a count is safe to reserve memory by.
        if as_length(count) > bytes.len() {
            return Ok(Err(MessageFault::InvalidCount));
        }
        Ok(Ok(Compound {
            bytes,
            position: self.position().saturating_sub(bytes.len()),
            count,
        }))
    }

    fn skip(
        &mut self,
        count: usize,
        start: usize,
        value: Value<'m>,
    ) -> Result<Value<'m>, MessageError> {
        self.take(count, start).map(|_| value)
    }

    /// Bytes whose length has one byte.
    fn short_bytes(&mut self, start: usize) -> Result<&'m [u8], MessageError> {
        let length = usize::from(self.byte(start)?);
        self.take(length, start)
    }

    /// Bytes whose length has four bytes.
    fn long_bytes(&mut self, start: usize) -> Result<&'m [u8], MessageError> {
        let length = self.length(start)?;
        self.take(length, start)
    }

    fn length(&mut self, start: usize) -> Result<usize, MessageError> {
        self.array(start)
            .map(|bytes| as_length(u32::from_be_bytes(bytes)))
    }

    fn byte(&mut self, start: usize) -> Result<u8, MessageError> {
        self.array(start).map(|[byte]| byte)
    }

    fn array<const N: usize>(&mut self, start: usize) -> Result<[u8; N], MessageError> {
        self.take(N, start)?
            .try_into()
            .map_err(|_| MessageFault::Truncated.at(start))
    }

    /// The next `count` bytes. An error names `start`, where their value begins.
    fn take(&mut self, count: usize, start: usize) -> Result<&'m [u8], MessageError> {
        let (taken, _) = self
            .rest()
            .split_at_checked(count)
            .ok_or(MessageFault::Truncated.at(start))?;
        self.next = self.next.saturating_add(count);
        Ok(taken)
    }
}

/// A length as this machine counts. One that does not fit is longer than any message.
fn as_length(number: u32) -> usize {
    usize::try_from(number).unwrap_or(usize::MAX)
}

fn text(bytes: &[u8]) -> Value<'_> {
    std::str::from_utf8(bytes).map_or(Value::Invalid(MessageFault::InvalidValue), Value::String)
}

fn symbol(bytes: &[u8]) -> Value<'_> {
    match std::str::from_utf8(bytes) {
        Ok(name) if name.is_ascii() => Value::Symbol(name),
        _ => Value::Invalid(MessageFault::InvalidValue),
    }
}

fn map(found: Result<Compound<'_>, MessageFault>) -> Value<'_> {
    match found {
        Ok(compound) if compound.count.is_multiple_of(2) => Value::Map(compound),
        Ok(_) => Value::Invalid(MessageFault::InvalidCount),
        Err(fault) => Value::Invalid(fault),
    }
}
