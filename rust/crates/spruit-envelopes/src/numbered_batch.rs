//! The events that go out together.

use std::error::Error;
use std::fmt;
use std::pin::pin;

use crate::Property;
use crate::added::Added;
use crate::details::EnvelopeDetails;
use crate::event_numbering::EventNumbering;
use crate::not_known::NotKnown;
use crate::refusal::EnvelopeRefusal;
use crate::runs::{Beginning, Called, Numbers};
use crate::send_outcome::SendOutcome;
use crate::write::WrittenEnvelope;

/// A batch whose events get numbers. [`EventNumbering::begin_batch`] makes it.
///
/// It stands beside the client's own batch, which holds the events themselves. If it goes out of scope without a send, its numbers are given
/// again, so throw the client's batch away too.
///
/// A send uses the batch up. So this doesn't compile:
///
/// ```compile_fail,E0382
/// # use spruit_envelopes::{EnvelopeDetails, EventNumbering};
/// # async fn both() -> Result<(), Box<dyn std::error::Error + Send + Sync>> {
/// # let mut numbering = EventNumbering::new("3");
/// # let details = EnvelopeDetails { event_type: "a", source: "b", ..EnvelopeDetails::default() };
/// let mut batch = numbering.begin_batch()?;
/// let outcome = batch.send(async || Ok::<(), String>(())).await?;
/// let added = batch.add(&details, [], |_| true);
/// # Ok(())
/// # }
/// ```
///
/// And this compiles:
///
/// ```
/// # use spruit_envelopes::{EnvelopeDetails, EventNumbering};
/// # async fn both() -> Result<(), Box<dyn std::error::Error + Send + Sync>> {
/// # let mut numbering = EventNumbering::new("3");
/// # let details = EnvelopeDetails { event_type: "a", source: "b", ..EnvelopeDetails::default() };
/// let mut batch = numbering.begin_batch()?;
/// let added = batch.add(&details, [], |_| true);
/// let outcome = batch.send(async || Ok::<(), String>(())).await?;
/// # Ok(())
/// # }
/// ```
pub struct NumberedBatch<'n> {
    numbering: &'n mut EventNumbering,
    numbers: Numbers,
    /// What the run's first event says about earlier runs.
    ended: Option<String>,
    /// Whether the program's add function was called and hasn't returned. If it panics, this stays so.
    is_lost: bool,
}

impl<'n> NumberedBatch<'n> {
    pub(crate) fn new(numbering: &'n mut EventNumbering, beginning: Beginning) -> Self {
        Self {
            numbering,
            numbers: beginning.numbers,
            ended: beginning.ended,
            is_lost: false,
        }
    }

    /// Gives an event the next number, and lets the program put it into the client's batch.
    ///
    /// `take` gets the event's fields as application properties, and all of them have to be set on the message. It then answers whether the
    /// event is in the client's batch now. It has to be right about that: a wrong answer leads to a number that is missing or is there twice.
    ///
    /// - [`Added::InBatch`]: the event is in the batch and has used the number.
    /// - [`Added::NoRoom`]: the event has used no number. Either `take` said that there was no room, or the run has no number left, and `take`
    ///   wasn't called. If the batch has an event, send it, and add this one to the next batch. If it has none, this event is too large for
    ///   the client. If `take` said that there was no room, a smaller event can still fit.
    ///
    /// # What the message has to have
    ///
    /// This looks only at what it is told, and nobody notices if the message differs. Readers then can't rely on the event.
    ///
    /// - **The content type** of the message has to be the same as [`EnvelopeDetails::content_type`]. If one has none, so has the other.
    /// - **The program's own application properties** have to be the same as `own_properties`. A program that sets none gives `[]`. Of the
    ///   values, only that of `content-type` counts here. Every other one can be [`Property::NotText`].
    ///
    /// # Errors
    ///
    /// [`EnvelopeRefusal`] if the event can't have these fields. It says which one is wrong, and why. `take` wasn't called, and the event has
    /// used no number. The batch goes on without it.
    ///
    /// # Panics
    ///
    /// - If `take` panics, the panic goes on to the caller. Nobody knows then whether the event is in the client's batch. So the numbered batch is
    ///   lost and uses no numbers. Throw the client's batch away too, and begin a new one.
    /// - If the batch is lost in this way and the program has caught the panic, a further call panics.
    pub fn add<'e>(
        &mut self,
        details: &EnvelopeDetails<'e>,
        own_properties: impl IntoIterator<Item = (&'e str, Property<'e>)>,
        take: impl FnOnce(&WrittenEnvelope<'_>) -> bool,
    ) -> Result<Added, EnvelopeRefusal<'e>> {
        self.check_not_lost();
        let EventNumbering {
            runs,
            sources,
            attributes,
            ..
        } = &mut *self.numbering;
        let place = (!runs.is_full(self.numbers)).then(|| self.numbers.next(self.ended.as_deref()));
        let Some(written) =
            WrittenEnvelope::look_and_write(details, own_properties, place, attributes)?
        else {
            return Ok(Added::NoRoom);
        };
        // All that needs memory comes before the call. Between the answer and the end of this function, nothing can fail.
        let prepared = sources.prepare(details.source);
        self.is_lost = true;
        let is_in_the_batch = take(&written);
        self.is_lost = false;
        if !is_in_the_batch {
            return Ok(Added::NoRoom);
        }
        self.numbers = self.numbers.with_next();
        sources.note_added(prepared);
        Ok(Added::InBatch)
    }

    /// Sends the batch with the program's function, and learns from it how the send ended.
    ///
    /// `send` sends the client's batch to the partition. It is called once at most. It isn't called if the batch has no event. The result is
    /// then [`SendOutcome::NothingSent`].
    ///
    /// If the hub has confirmed the batch, let `send` end with `Ok`. The result is then [`SendOutcome::Confirmed`]. With every other end, nobody
    /// knows what the hub has. The run is then over, and the next batch begins a new one.
    ///
    /// **To try again, do it inside `send`,** as often as you like, always with the same events. After [`NotKnown`], don't send the client's
    /// batch once more. Its run is over, and the next run's first event says so.
    ///
    /// # Errors
    ///
    /// [`NotKnown`] if `send` ended with an error. To pass it on, pass it on as it is, or put it into an error of your own. A caller can then
    /// tell it from an error that came before anything was sent.
    ///
    /// # If the future is dropped
    ///
    /// A dropped future gives no answer. If `send` wasn't called yet, nothing has changed, and the next batch gives the same numbers again. If it
    /// was called and hadn't ended, the events are *not known* and the run is over. The caller can't see which of the two it was, so it has
    /// to treat the events as *not known*. That holds for a time limit around this call too.
    ///
    /// # Panics
    ///
    /// - If `send` panics, the events are *not known* and the run is over. The panic goes on to the caller.
    /// - If the batch is lost, since the function that added an event has panicked, the future panics when it is polled. `send` isn't called.
    pub async fn send<E>(
        self,
        send: impl AsyncFnOnce() -> Result<(), E>,
    ) -> Result<SendOutcome, NotKnown>
    where
        E: Into<Box<dyn Error + Send + Sync>>,
    {
        self.check_not_lost();
        if self.numbers.is_empty() {
            return Ok(SendOutcome::NothingSent);
        }
        let EventNumbering { runs, sources, .. } = self.numbering;
        runs.note_called(self.numbers, Called::Batch);
        sources.note_called();
        // The future is dropped only at the end of this function. If that panics, the end of the send has been noted already.
        let sending = pin!(send());
        match sending.await {
            Ok(()) => {
                runs.note_confirmed(self.numbers);
                Ok(SendOutcome::Confirmed)
            }
            Err(error) => Err(NotKnown::new(error)),
        }
    }

    /// The compiler can't see that a program goes on with a batch after it has caught the panic of its own function (COUNT-12).
    fn check_not_lost(&self) {
        assert!(
            !self.is_lost,
            "this batch is lost, since the function that added an event has panicked: begin a new batch"
        );
    }
}

/// The name alone. The events are the program's, and a log should not get them by accident.
impl fmt::Debug for NumberedBatch<'_> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("NumberedBatch").finish_non_exhaustive()
    }
}
