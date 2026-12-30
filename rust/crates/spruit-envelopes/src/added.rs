//! Whether an event is in the batch.

/// What [`NumberedBatch::add`](crate::NumberedBatch::add) did with an event that has no mistake.
///
/// The compiler warns if a program doesn't look at it, since an event without room would then be lost silently. With that warning as an
/// error, this doesn't compile:
///
/// ```compile_fail
/// #![deny(unused_must_use)]
/// # use spruit_envelopes::{Added, EnvelopeDetails, EventNumbering};
/// # fn main() -> Result<(), Box<dyn std::error::Error + Send + Sync>> {
/// # let mut numbering = EventNumbering::new("3");
/// # let details = EnvelopeDetails { event_type: "a", source: "b", ..EnvelopeDetails::default() };
/// let mut batch = numbering.begin_batch()?;
/// batch.add(&details, [], |_| true)?;
/// # Ok(())
/// # }
/// ```
///
/// And this compiles:
///
/// ```
/// #![deny(unused_must_use)]
/// # use spruit_envelopes::{Added, EnvelopeDetails, EventNumbering};
/// # fn main() -> Result<(), Box<dyn std::error::Error + Send + Sync>> {
/// # let mut numbering = EventNumbering::new("3");
/// # let details = EnvelopeDetails { event_type: "a", source: "b", ..EnvelopeDetails::default() };
/// let mut batch = numbering.begin_batch()?;
/// if batch.add(&details, [], |_| true)? == Added::NoRoom {
///     println!("it goes into the next batch");
/// }
/// # Ok(())
/// # }
/// ```
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[must_use = "an event that found no room isn't in the batch and has no number: send the batch, and add it to the next one"]
pub enum Added {
    /// The event is in the client's batch and has used its number.
    InBatch,
    /// The event isn't in the batch and has used no number. Either the program's function said that there was no room, or the run has no number
    /// left, and the function wasn't called.
    ///
    /// If the batch has an event, send it, and add this one to the next batch. If it has none, this event is too large for the client.
    NoRoom,
}
