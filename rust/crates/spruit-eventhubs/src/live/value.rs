//! One value of AMQP 1.0.

use std::fmt;

use super::message_error::MessageFault;

/// A value as the message has it. Text and bytes are borrowed from the message. Types that the event model treats alike
/// are one kind here.
#[derive(Clone, Copy, PartialEq)]
pub(super) enum Value<'m> {
    Null,
    Boolean(bool),
    /// A `ubyte`, a `ushort` or a `uint`.
    Unsigned(u32),
    Ulong(u64),
    /// A `byte`, a `short` or an `int`.
    Signed(i32),
    Long(i64),
    /// The bits of a `float`. As a number, a NaN could lose some of them on the way.
    Float(u32),
    /// The bits of a `double`.
    Double(u64),
    /// The number as sent. Whether it is a character is for the event model to say (EVENT-9).
    Char(u32),
    /// Milliseconds since 1970.
    Timestamp(i64),
    /// A decimal number of any of the three sizes. No event has one.
    Decimal,
    Uuid([u8; 16]),
    Binary(&'m [u8]),
    String(&'m str),
    Symbol(&'m str),
    List(Compound<'m>),
    Map(Compound<'m>),
    /// Its contents have not been checked.
    Array,
    /// A value with a descriptor. Neither has been checked, only where they end.
    Described,
    /// Bad contents, with the rule that they break. What follows the value is unharmed.
    Invalid(MessageFault),
}

/// The kind of value alone: what is in it is the program's data, or a hub sent it.
impl fmt::Debug for Value<'_> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        let kind = match self {
            Self::Null => "Null",
            Self::Boolean(_) => "Boolean",
            Self::Unsigned(_) => "Unsigned",
            Self::Ulong(_) => "Ulong",
            Self::Signed(_) => "Signed",
            Self::Long(_) => "Long",
            Self::Float(_) => "Float",
            Self::Double(_) => "Double",
            Self::Char(_) => "Char",
            Self::Timestamp(_) => "Timestamp",
            Self::Decimal => "Decimal",
            Self::Uuid(_) => "Uuid",
            Self::Binary(_) => "Binary",
            Self::String(_) => "String",
            Self::Symbol(_) => "Symbol",
            Self::List(_) => "List",
            Self::Map(_) => "Map",
            Self::Array => "Array",
            Self::Described => "Described",
            Self::Invalid(fault) => return f.debug_tuple("Invalid").field(fault).finish(),
        };
        f.write_str(kind)
    }
}

/// What is inside a list or a map. Whether these are values shows only when they are read.
#[derive(Clone, Copy, PartialEq, Eq)]
pub(super) struct Compound<'m> {
    pub(super) bytes: &'m [u8],
    /// Where the bytes start in the message.
    pub(super) position: usize,
    /// How many values it says that it has. In a map, each key and each value is one.
    pub(super) count: u32,
}

/// Without the bytes, as for a [`Value`].
impl fmt::Debug for Compound<'_> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("Compound")
            .field("position", &self.position)
            .field("count", &self.count)
            .finish_non_exhaustive()
    }
}
