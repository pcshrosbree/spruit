//! The parts of an event by which two events are compared.

use super::fields::Fields;
use super::value::Value;

/// Whether a value of the event was dropped (EVENT-14).
#[derive(Clone, Copy, PartialEq, Eq)]
pub(in crate::check) enum Dropped {
    /// Whoever read the event says that it has all its values.
    Nothing,
    /// A value was dropped, or nobody says whether one was. Two such events can differ without a sign.
    SomethingOrUnknown,
}

/// All that is in an event but its run, its number, and what the hub gave it: the sequence number, the enqueued time and the offset.
///
/// It borrows everything. It has no default, so it can't be made with a part left out: two events that differ in a forgotten part would
/// look the same, and one of them would vanish. It has no `Debug`, so that no text of an event gets into a log by accident.
#[derive(Clone, Copy)]
pub(in crate::check) struct Content<'e> {
    /// The partition key of the common view, and not the field `partitionkey` that the sender wrote.
    pub(in crate::check) partition_key: Option<&'e str>,
    pub(in crate::check) fields: Fields<'e>,
    /// All application properties, those with the run and the number too, in any order.
    pub(in crate::check) properties: &'e [(&'e str, Value<'e>)],
    /// All annotations of the common view, in any order.
    pub(in crate::check) annotations: &'e [(&'e str, Value<'e>)],
    /// `None` is no body, which is not the same as an empty one.
    pub(in crate::check) body: Option<&'e [u8]>,
    pub(in crate::check) dropped: Dropped,
}
