//! An event with a number.

use std::fmt;

use crate::ended::Statement;
use crate::{CloudEventFields, RunName};

/// The identifier, the run and the number of an event whose check value is right.
///
/// The check value finds damage. It doesn't show who sent the event, since anybody can make a right one.
#[derive(Clone, Copy)]
pub struct NumberedEvent<'e> {
    pub(crate) fields: CloudEventFields<'e>,
    pub(crate) run: RunName,
    pub(crate) number: i64,
    pub(crate) partition_key: Option<&'e str>,
    pub(crate) is_closing: bool,
    /// Every number of the run up to this one was confirmed when the event was first sent, or 0. It is always below `number`.
    pub(crate) confirmed: i64,
    /// What the event says about earlier runs. Only an event with number 1 has it.
    pub(crate) ended: Option<Statement<'e>>,
}

impl<'e> NumberedEvent<'e> {
    /// The type, the source and the identifier.
    #[must_use]
    pub fn fields(&self) -> CloudEventFields<'e> {
        self.fields
    }

    /// The run that the number belongs to. Each run counts for itself.
    #[must_use]
    pub fn run(&self) -> RunName {
        self.run
    }

    /// The event's number in its run, from 1 on.
    #[must_use]
    pub fn number(&self) -> i64 {
        self.number
    }

    /// The key that the sender gave the event in the field `partitionkey`. It is never empty. The sender chose it, so escape it before
    /// you print it.
    #[must_use]
    pub fn partition_key(&self) -> Option<&'e str> {
        self.partition_key
    }

    /// Whether the event closes its run: the sender says that no event with a higher number follows.
    #[must_use]
    pub fn is_closing(&self) -> bool {
        self.is_closing
    }
}

// Two events are equal if a program gets the same from them. It gets neither the confirmed number nor the statement.
impl PartialEq for NumberedEvent<'_> {
    fn eq(&self, other: &Self) -> bool {
        // A new field has to be named here.
        let Self {
            fields,
            run,
            number,
            partition_key,
            is_closing,
            confirmed: _,
            ended: _,
        } = self;
        *fields == other.fields
            && *run == other.run
            && *number == other.number
            && *partition_key == other.partition_key
            && *is_closing == other.is_closing
    }
}

impl Eq for NumberedEvent<'_> {}

/// The run, the number, and whether the event closes the run. The rest is the event's contents, which a log should not get by accident.
impl fmt::Debug for NumberedEvent<'_> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("NumberedEvent")
            .field("run", &self.run)
            .field("number", &self.number)
            .field("is_closing", &self.is_closing)
            .finish_non_exhaustive()
    }
}
