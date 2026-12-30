//! The object that counts the events of one partition.

use std::error::Error;
use std::fmt;
use std::pin::pin;

use crate::attribute_storage::AttributeStorage;
use crate::closing_event::ClosingEvent;
use crate::end_run_error::EndRunError;
use crate::not_known::NotKnown;
use crate::numbered_batch::NumberedBatch;
use crate::run_name::RunName;
use crate::run_name_error::RunNameError;
use crate::runs::{Beginning, Called, Runs};
use crate::send_outcome::SendOutcome;
use crate::sources::Sources;

/// Gives numbers to the events that a program sends to one partition, and remembers which of them the hub has confirmed.
///
/// Make one for each partition to which your program sends, and keep it for as long as the program runs. The program sends by itself, with
/// any client. This object calls the program's functions and does no input or output of its own.
///
/// For each batch, call [`begin_batch`](Self::begin_batch), then [`NumberedBatch::add`] for each event, and then [`NumberedBatch::send`].
/// To end in good order, call [`end_run`](Self::end_run). The numbers follow the rules COUNT-1 to COUNT-12 of the [page on counting].
///
/// # What a program has to do right
///
/// This object doesn't see what is sent, so nobody notices these mistakes until a reader reports a loss that never was, or misses one:
///
/// - **Send each batch to this partition by its id,** and without a key for the hub. The hub could otherwise spread one run over several
///   partitions.
/// - **Keep one object for each partition.** A new object knows nothing of the runs of an earlier one.
/// - **Send the events that were added, and no others,** with the content type and the properties that `add` was told.
/// - **Throw the client's batch away if the numbered batch isn't sent.** Its events have numbers that the next batch gives again.
///
/// # One batch at a time
///
/// An open batch borrows the object. So a second one doesn't compile while the first is still used:
///
/// ```compile_fail,E0499
/// # use spruit_envelopes::{EventNumbering, RunNameError};
/// # fn main() -> Result<(), RunNameError> {
/// let mut numbering = EventNumbering::new("3");
/// let first = numbering.begin_batch()?;
/// let second = numbering.begin_batch()?;
/// drop(first);
/// drop(second);
/// # Ok(())
/// # }
/// ```
///
/// This compiles, since the first batch has ended:
///
/// ```
/// # use spruit_envelopes::{EventNumbering, RunNameError};
/// # fn main() -> Result<(), RunNameError> {
/// let mut numbering = EventNumbering::new("3");
/// let first = numbering.begin_batch()?;
/// drop(first);
/// let second = numbering.begin_batch()?;
/// drop(second);
/// # Ok(())
/// # }
/// ```
///
/// [page on counting]: https://github.com/pcshrosbree/spruit/blob/main/spec/counting.md
pub struct EventNumbering {
    partition_id: String,
    pub(crate) runs: Runs,
    pub(crate) sources: Sources,
    pub(crate) attributes: AttributeStorage,
}

impl EventNumbering {
    /// An object for the partition with this id. It has sent nothing yet.
    #[must_use]
    pub fn new(partition_id: impl Into<String>) -> Self {
        Self {
            partition_id: partition_id.into(),
            runs: Runs::new(),
            sources: Sources::default(),
            attributes: AttributeStorage::default(),
        }
    }

    /// The partition's id, as it was given to [`new`](Self::new). Send each batch to this partition.
    #[must_use]
    pub fn partition_id(&self) -> &str {
        &self.partition_id
    }

    /// Begins a batch. It ends when it is sent or goes out of scope. If it isn't sent, nothing has changed.
    ///
    /// If no run is open, the batch begins a new one, and this takes 128 random bits for the run's name. They come from the operating system,
    /// through the crate [`getrandom`]. The system can let the call wait until it has enough randomness, which can happen while a machine starts. A
    /// program can give `getrandom` another source. Whoever does that has to make sure that it is cryptographically secure.
    ///
    /// # Errors
    ///
    /// [`RunNameError`] if the batch would begin a new run and there was no usable name for it: the system gave no random bits, or they are the
    /// name of an earlier run that the new one has to name. Nothing has changed then, and the program can try again. While a run is open,
    /// this doesn't fail.
    ///
    /// [`getrandom`]: https://docs.rs/getrandom
    pub fn begin_batch(&mut self) -> Result<NumberedBatch<'_>, RunNameError> {
        self.begin_batch_with(RunName::random)
    }

    /// The same with another source of names. The closure is there for the tests: they need a source that fails, and names that they know.
    /// `no_name_tests` and the shared lists use it.
    pub(crate) fn begin_batch_with(
        &mut self,
        draw: impl FnOnce() -> Result<RunName, RunNameError>,
    ) -> Result<NumberedBatch<'_>, RunNameError> {
        let beginning = self.runs.begin(draw)?;
        Ok(NumberedBatch::new(self, beginning))
    }

    /// Ends the run with a closing event, which tells a reader that no higher number follows. Call it when the program stops sending to this
    /// partition for a while, or for good.
    ///
    /// `send` gets the event and sends it to the partition. It is called once at most. It isn't called if there is nothing to close: no batch was
    /// sent yet, or the last thing sent was a closing event, however that ended. The result is then [`SendOutcome::NothingSent`].
    ///
    /// If the hub has confirmed the event, let `send` end with `Ok`. The result is then [`SendOutcome::Confirmed`]. To try again, do it inside
    /// `send`, as often as you like. After this call, the run is over, and the next batch begins a new one.
    ///
    /// If the last batch was *not known*, its run is over already. The closing event is then the first one of a new run, and says how the
    /// earlier one ended. For that run's name, this takes random bits as [`begin_batch`](Self::begin_batch) does, and can wait for them.
    ///
    /// # Errors
    ///
    /// - [`EndRunError::NoRunName`] if the event would begin a new run and there was no usable name for it: the system gave no random bits, or
    ///   they are the name of an earlier run that the new one has to name. Nothing was sent and nothing has changed, so the program can try
    ///   again.
    /// - [`EndRunError::NotKnown`] if `send` ended with an error. Nobody knows whether the hub has the event. The run is over all the same.
    ///
    /// To pass the error on, pass it on as it is, or put it into an error of your own. It says which of the two it was.
    ///
    /// # If the future is dropped
    ///
    /// A dropped future gives no answer. If `send` wasn't called yet, nothing has changed. If it was called and hadn't ended, the event is
    /// *not known* and the run is over. The caller can't see which of the two it was, so it has to treat the event as *not known*. That holds
    /// for a time limit around this call too.
    ///
    /// # Panics
    ///
    /// Only if `send` panics. The event is then *not known* and the run is over, and the panic goes on to the caller.
    ///
    /// # Examples
    ///
    /// ```
    /// use spruit_envelopes::{EndRunError, EventNumbering, SendOutcome};
    ///
    /// # async fn send_to(partition: &str, body: &[u8], content_type: &str, properties: Vec<(String, String)>) -> Result<(), String> { Ok(()) }
    /// async fn stop(numbering: &mut EventNumbering) -> Result<(), EndRunError> {
    ///     let partition = numbering.partition_id().to_owned();
    ///     let outcome = numbering
    ///         .end_run(async |event| {
    ///             let properties = event.envelope.iter();
    ///             let properties = properties.map(|(name, text)| (name.into(), text.into()));
    ///             send_to(&partition, event.body, event.content_type, properties.collect()).await
    ///         })
    ///         .await?;
    ///     match outcome {
    ///         SendOutcome::NothingSent => println!("there was nothing to close"),
    ///         SendOutcome::Confirmed => println!("closed"),
    ///     }
    ///     Ok(())
    /// }
    /// ```
    pub async fn end_run<E>(
        &mut self,
        send: impl AsyncFnOnce(ClosingEvent<'_>) -> Result<(), E>,
    ) -> Result<SendOutcome, EndRunError>
    where
        E: Into<Box<dyn Error + Send + Sync>>,
    {
        self.end_run_with(RunName::random, send).await
    }

    /// The same with another source of names, for the same tests as in [`Self::begin_batch_with`].
    pub(crate) async fn end_run_with<E>(
        &mut self,
        draw: impl FnOnce() -> Result<RunName, RunNameError>,
        send: impl AsyncFnOnce(ClosingEvent<'_>) -> Result<(), E>,
    ) -> Result<SendOutcome, EndRunError>
    where
        E: Into<Box<dyn Error + Send + Sync>>,
    {
        if !self.runs.has_something_to_close() {
            return Ok(SendOutcome::NothingSent);
        }
        let Beginning { numbers, ended } = self.runs.begin(draw).map_err(EndRunError::NoRunName)?;
        // A run that is open or new isn't full, so there is a next number.
        let event = ClosingEvent::new(self.sources.sent(), numbers.next(ended.as_deref()));
        let numbers = numbers.with_next();
        self.runs.note_called(numbers, Called::ClosingEvent);
        // The future is dropped only at the end of this function. If that panics, the end of the send has been noted already.
        let sending = pin!(send(event));
        match sending.await {
            Ok(()) => {
                self.runs.note_confirmed(numbers);
                Ok(SendOutcome::Confirmed)
            }
            Err(error) => Err(EndRunError::NotKnown(NotKnown::new(error))),
        }
    }
}

/// The name alone. The partition's id and a `source` are the program's, and a log should not get them by accident.
impl fmt::Debug for EventNumbering {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("EventNumbering").finish_non_exhaustive()
    }
}

#[cfg(test)]
#[allow(
    clippy::unwrap_used,
    clippy::panic,
    clippy::panic_in_result_fn,
    clippy::unreachable,
    clippy::indexing_slicing,
    clippy::arithmetic_side_effects,
    reason = "a test reports failure by panicking"
)]
mod tests;
