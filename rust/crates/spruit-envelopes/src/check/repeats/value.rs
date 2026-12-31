//! The value of an application property or an annotation.

/// One of the five kinds that the common view has (EVENT-8).
///
/// It has no `Debug`, so that no text of an event gets into a log by accident.
#[derive(Clone, Copy)]
pub(in crate::check) enum Value<'e> {
    Null,
    String(&'e str),
    Long(i64),
    /// It counts by its 64 bits, also for a NaN.
    Double(f64),
    Bytes(&'e [u8]),
}
