//! The fields of a command, one after another, each with the type that the standard gives it.

use super::super::cursor::Cursor;
use super::super::message_error::{MessageError, MessageFault};
use super::super::value::{Compound, Value};
use super::NAMES;

/// The codes of the types that the event model treats alike, and a command does not.
mod wire {
    pub(super) const NULL: u8 = 0x40;
    pub(super) const UBYTE: u8 = 0x50;
    pub(super) const USHORT: u8 = 0x60;
    pub(super) const UINT: [u8; 3] = [0x43, 0x52, 0x70];
}

/// The fields of a list that have not been read. A field that is null, or that the list leaves out at its end, is `None`.
#[derive(Clone)]
pub(super) struct Fields<'b> {
    cursor: Cursor<'b>,
    left: u32,
}

/// A field that is there.
struct Field<'b> {
    code: u8,
    value: Value<'b>,
    position: usize,
}

/// Which command or value begins here, by its number or its name, and its fields. Afterwards the cursor stands behind it.
pub(super) fn described_list<'b>(
    cursor: &mut Cursor<'b>,
) -> Result<(u64, Fields<'b>), MessageError> {
    let start = cursor.position();
    if !cursor.take_descriptor() {
        return Err(MessageFault::WrongType.at(start));
    }
    let code = code_of(cursor.read()?).ok_or(MessageFault::UnknownCommand.at(start))?;
    let position = cursor.position();
    let value = cursor.read()?;
    if let Value::List(compound) = value {
        Ok((code, Fields::of(compound)))
    } else {
        Err(wrong_type(value, position))
    }
}

/// A value that breaks a rule of its own type is named by that rule.
fn wrong_type(value: Value<'_>, position: usize) -> MessageError {
    let fault = if let Value::Invalid(fault) = value {
        fault
    } else {
        MessageFault::WrongType
    };
    fault.at(position)
}

/// The number that a descriptor is, or that belongs to its name.
pub(super) fn code_of(descriptor: Value<'_>) -> Option<u64> {
    if let Value::Ulong(code) = descriptor {
        Some(code)
    } else if let Value::Symbol(name) = descriptor {
        let known = NAMES.iter().find(|(known, _)| *known == name);
        known.map(|(_, code)| *code)
    } else {
        None
    }
}

impl<'b> Fields<'b> {
    fn of(compound: Compound<'b>) -> Self {
        Self {
            cursor: Cursor::new(compound.bytes, compound.position),
            left: compound.count,
        }
    }

    /// Whether the list has another field. From here on, that one counts as read.
    fn has_next(&mut self) -> bool {
        let left = self.left.checked_sub(1);
        self.left = left.unwrap_or_default();
        left.is_some()
    }

    fn next(&mut self) -> Result<Option<Field<'b>>, MessageError> {
        if !self.has_next() {
            return Ok(None);
        }
        let position = self.cursor.position();
        // At the end of the bytes, the read below says so.
        let code = self.cursor.code().unwrap_or(wire::NULL);
        let value = self.cursor.read()?;
        Ok((value != Value::Null).then_some(Field {
            code,
            value,
            position,
        }))
    }

    /// The next field, if `of` takes it.
    fn next_as<T>(
        &mut self,
        of: impl FnOnce(u8, Value<'b>) -> Option<T>,
    ) -> Result<Option<T>, MessageError> {
        let Some(field) = self.next()? else {
            return Ok(None);
        };
        of(field.code, field.value)
            .map(Some)
            .ok_or_else(|| wrong_type(field.value, field.position))
    }

    pub(super) fn ubyte(&mut self) -> Result<Option<u8>, MessageError> {
        self.next_as(|code, value| {
            if code == wire::UBYTE
                && let Value::Unsigned(number) = value
            {
                u8::try_from(number).ok()
            } else {
                None
            }
        })
    }

    pub(super) fn ushort(&mut self) -> Result<Option<u16>, MessageError> {
        self.next_as(|code, value| {
            if code == wire::USHORT
                && let Value::Unsigned(number) = value
            {
                u16::try_from(number).ok()
            } else {
                None
            }
        })
    }

    pub(super) fn uint(&mut self) -> Result<Option<u32>, MessageError> {
        self.next_as(|code, value| {
            if wire::UINT.contains(&code)
                && let Value::Unsigned(number) = value
            {
                Some(number)
            } else {
                None
            }
        })
    }

    pub(super) fn ulong(&mut self) -> Result<Option<u64>, MessageError> {
        self.next_as(|_, value| {
            if let Value::Ulong(number) = value {
                Some(number)
            } else {
                None
            }
        })
    }

    pub(super) fn boolean(&mut self) -> Result<Option<bool>, MessageError> {
        self.next_as(|_, value| {
            if let Value::Boolean(answer) = value {
                Some(answer)
            } else {
                None
            }
        })
    }

    pub(super) fn string(&mut self) -> Result<Option<&'b str>, MessageError> {
        self.next_as(|_, value| {
            if let Value::String(text) = value {
                Some(text)
            } else {
                None
            }
        })
    }

    pub(super) fn symbol(&mut self) -> Result<Option<&'b str>, MessageError> {
        self.next_as(|_, value| {
            if let Value::Symbol(name) = value {
                Some(name)
            } else {
                None
            }
        })
    }

    pub(super) fn binary(&mut self) -> Result<Option<&'b [u8]>, MessageError> {
        self.next_as(|_, value| {
            if let Value::Binary(bytes) = value {
                Some(bytes)
            } else {
                None
            }
        })
    }

    pub(super) fn map(&mut self) -> Result<Option<Compound<'b>>, MessageError> {
        self.next_as(|_, value| {
            if let Value::Map(entries) = value {
                Some(entries)
            } else {
                None
            }
        })
    }

    /// Calls `each` with every symbol of the next field, which is an array of them or one alone.
    pub(super) fn symbols(&mut self, each: impl FnMut(&'b str)) -> Result<(), MessageError> {
        if self.has_next() {
            self.cursor.read_symbols(each)?;
        }
        Ok(())
    }

    /// The fields of the next field, which is a list with this descriptor.
    pub(super) fn list(&mut self, code: u64) -> Result<Option<Self>, MessageError> {
        if !self.has_next() {
            return Ok(None);
        }
        let start = self.cursor.position();
        if self.cursor.code() == Some(wire::NULL) {
            return self.cursor.read().map(|_| None);
        }
        let (found, fields) = described_list(&mut self.cursor)?;
        if found == code {
            Ok(Some(fields))
        } else {
            Err(MessageFault::WrongType.at(start))
        }
    }

    /// Passes over so many fields, whatever they are.
    pub(super) fn skip(&mut self, count: u32) -> Result<(), MessageError> {
        for _ in 0..count {
            self.next()?;
        }
        Ok(())
    }

    /// The error for a field that has to be there and isn't.
    pub(super) fn missing(&self) -> MessageError {
        MessageFault::MissingField.at(self.cursor.position())
    }

    /// Passes over the fields that Spruit doesn't use. Then no byte of the list may be left.
    pub(super) fn end(mut self) -> Result<(), MessageError> {
        while self.left > 0 {
            self.next()?;
        }
        if self.cursor.at_end() {
            Ok(())
        } else {
            Err(MessageFault::BytesLeftOver.at(self.cursor.position()))
        }
    }
}
