//! A property's value.

use std::hash::{Hash, Hasher};

/// The value of a property or an annotation. Every value that a program gets has one of these five types.
///
/// Two values are equal if they have the same type and the same contents. Two doubles are equal if their 64 bits are, so a
/// NaN equals itself, and 0 is not equal to -0.
#[derive(Debug, Clone, Copy)]
pub enum PropertyValue<'b> {
    /// A signed 64-bit integer.
    Long(i64),
    /// A 64-bit floating-point number.
    Double(f64),
    /// Text.
    String(&'b str),
    /// Bytes.
    Bytes(&'b [u8]),
    /// Null: the key is there, and has no value.
    Null,
}

impl PartialEq for PropertyValue<'_> {
    fn eq(&self, other: &Self) -> bool {
        match (self, other) {
            (Self::Long(one), Self::Long(other)) => one == other,
            (Self::Double(one), Self::Double(other)) => one.to_bits() == other.to_bits(),
            (Self::String(one), Self::String(other)) => one == other,
            (Self::Bytes(one), Self::Bytes(other)) => one == other,
            (Self::Null, Self::Null) => true,
            _ => false,
        }
    }
}

impl Eq for PropertyValue<'_> {}

impl Hash for PropertyValue<'_> {
    fn hash<H: Hasher>(&self, state: &mut H) {
        std::mem::discriminant(self).hash(state);
        match self {
            Self::Long(value) => value.hash(state),
            Self::Double(value) => value.to_bits().hash(state),
            Self::String(value) => value.hash(state),
            Self::Bytes(value) => value.hash(state),
            Self::Null => {}
        }
    }
}
