//! Which numbers a batch gets, and what each end of a send does to them (COUNT-1 to COUNT-11).

use std::collections::VecDeque;

use crate::RunName;
use crate::earlier_runs::{self, Before, EarlierRun};
use crate::ended::RUNS;
use crate::run_name_error::RunNameError;
use crate::write::Place;

/// The greatest number that an event can have (ENV-1).
const GREATEST: i64 = i64::MAX;

/// What the program's send function was called for.
#[derive(Clone, Copy, PartialEq, Eq)]
pub(crate) enum Called {
    Batch,
    ClosingEvent,
}

/// A run that goes on.
struct OpenRun {
    name: RunName,
    /// The last number that was confirmed, from 1 on. It is below the greatest one, since a full run has ended.
    confirmed: i64,
}

/// The numbers of one batch, or of one closing event, which counts as a batch of one event. Until the send function is called, only the
/// batch has them, and [`Runs`] doesn't know of them.
#[derive(Clone, Copy)]
pub(crate) struct Numbers {
    run: RunName,
    /// The number before the first one, or 0.
    confirmed: i64,
    /// The last number that was used, or `confirmed` if none was. So it is never below that.
    last: i64,
}

impl Numbers {
    pub(crate) fn after(run: RunName, confirmed: i64) -> Self {
        Self {
            run,
            confirmed,
            last: confirmed,
        }
    }

    pub(crate) fn is_empty(self) -> bool {
        self.last == self.confirmed
    }

    /// The numbers with one more. The caller has made sure that the run isn't full.
    pub(crate) fn with_next(self) -> Self {
        Self {
            last: self.last.saturating_add(1),
            ..self
        }
    }

    /// The place of the next event. Only this makes a [`Place`], so its number is always above its confirmed one, and is 1 at least.
    pub(crate) fn next(self, ended: Option<&str>) -> Place<'_> {
        let Self {
            run,
            confirmed,
            last: number,
        } = self.with_next();
        Place {
            run,
            number,
            confirmed,
            ended,
        }
    }
}

/// What a batch gets when it begins.
pub(crate) struct Beginning {
    pub(crate) numbers: Numbers,
    /// What the run's first event says about earlier runs. It is there only if the batch begins the run.
    pub(crate) ended: Option<String>,
}

/// What the object remembers of its runs (COUNT-1).
pub(crate) struct Runs {
    open: Option<OpenRun>,
    /// The runs that the next new one has to name, in the order in which they ended. There are none while a run is open: its first event was
    /// confirmed. There are never more than [`RUNS`], for which there is room from the start.
    earlier: VecDeque<EarlierRun>,
    /// Whether there were more than these.
    before: Before,
    last_called: Option<Called>,
    /// The number after which a run is full. Always [`GREATEST`], but for a test that wants a full run after a few events.
    greatest: i64,
}

impl Runs {
    pub(crate) fn new() -> Self {
        Self {
            open: None,
            earlier: VecDeque::with_capacity(RUNS),
            before: Before::Nothing,
            last_called: None,
            greatest: GREATEST,
        }
    }

    /// For the shared lists, whose runs are full after a few events.
    #[cfg(test)]
    pub(crate) fn set_greatest(&mut self, greatest: i64) {
        self.greatest = greatest;
    }

    /// The numbers for the next batch: those of the open run, or of a new one. It changes nothing.
    ///
    /// `draw` gives the name of a new run, and is called only for one. If it gives the name of a run that has to be named, the source is
    /// broken, and this is an error too: a reader refuses an event that names its own run or one run twice.
    ///
    /// It allocates only for a new run that has to name others.
    pub(crate) fn begin(
        &mut self,
        draw: impl FnOnce() -> Result<RunName, RunNameError>,
    ) -> Result<Beginning, RunNameError> {
        if let Some(open) = &self.open {
            return Ok(Beginning {
                numbers: Numbers::after(open.name, open.confirmed),
                ended: None,
            });
        }
        let run = draw()?;
        if self.earlier.iter().any(|earlier| earlier.run == run) {
            return Err(RunNameError::for_a_repeated_name());
        }
        Ok(Beginning {
            numbers: Numbers::after(run, 0),
            ended: earlier_runs::text(self.earlier.make_contiguous(), self.before),
        })
    }

    /// Whether no number is left after these.
    pub(crate) fn is_full(&self, numbers: Numbers) -> bool {
        numbers.last >= self.greatest
    }

    /// Whether a closing event has something to close (COUNT-9).
    pub(crate) fn has_something_to_close(&self) -> bool {
        self.last_called == Some(Called::Batch)
    }

    /// To be called just before the send function is called for these numbers, which aren't empty.
    ///
    /// The run then counts as ended and *not known*, until [`Self::note_confirmed`] says otherwise. So whatever ends the call, nothing has to be
    /// done: an error, a panic, or a future that is dropped or forgotten. It doesn't allocate.
    pub(crate) fn note_called(&mut self, numbers: Numbers, called: Called) {
        self.last_called = Some(called);
        self.open = None;
        self.add_earlier(EarlierRun {
            run: numbers.run,
            confirmed: numbers.confirmed,
            last: numbers.last,
        });
    }

    /// The send function has ended well, for the numbers for which it was called last.
    pub(crate) fn note_confirmed(&mut self, numbers: Numbers) {
        // These are the run itself, and those that its first event has named.
        self.earlier.clear();
        self.before = Before::Nothing;
        if self.last_called == Some(Called::ClosingEvent) || self.is_full(numbers) {
            self.add_earlier(EarlierRun {
                run: numbers.run,
                confirmed: numbers.last,
                last: numbers.last,
            });
        } else {
            self.open = Some(OpenRun {
                name: numbers.run,
                confirmed: numbers.last,
            });
        }
    }

    fn add_earlier(&mut self, run: EarlierRun) {
        if self.earlier.len() >= RUNS {
            self.earlier.pop_front();
            self.before = Before::More;
        }
        self.earlier.push_back(run);
    }
}

#[cfg(test)]
#[allow(clippy::unwrap_used, reason = "a test reports failure by panicking")]
mod tests;
