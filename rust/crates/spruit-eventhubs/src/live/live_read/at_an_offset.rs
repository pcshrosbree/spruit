//! What a read does at a start at or after an offset, until the hub has given the event that is meant (ITEM-19, decisions 0055 and 0119).
//!
//! Nobody can say that one offset comes before another. So the hub is opened there, and its first event alone is looked at. If it is the one, it becomes the
//! event with which the read compares the first one that comes, as at a checkpoint, and that is this one itself. If not, the read ends.

use std::fmt;
use std::time::Duration;

use tokio::time::Instant;

use super::{LiveRead, LiveReadError, Trouble, copy_of};
use crate::event::position::EventPosition;
use crate::live::hub::{EndingKind, HubOffset, HubPartition, Place};
use crate::live::hub_question::HubQuestion;
use crate::live::hub_tries::HubAccess;
use crate::live::reader::{LiveError, event_of, number_and_offset_of};
use crate::live::steps::{LiveStart, LiveSteps};
use crate::partition::Start;
use crate::partition::first_checkpoint::FirstCheckpoint;
use crate::partition::known_events::KnownEvent;
use crate::partition::resume::{Reference, Side};
use crate::retry::clock::passes;

/// An event that is named by its offset. The text can be anything that the program gives, so there is no `Debug`.
pub(crate) struct OffsetStart {
    offset: String,
    /// Only an event with this number too is the one that is meant.
    sequence_number: Option<i64>,
    is_behind: bool,
    /// When the hub was first to be opened. From then on, the answer time runs for the whole look (decision 0067, point 2).
    since: Option<Instant>,
}

impl OffsetStart {
    /// The read begins with the event.
    pub(crate) fn at(offset: String, sequence_number: Option<i64>) -> Self {
        Self {
            offset,
            sequence_number,
            is_behind: false,
            since: None,
        }
    }

    /// The read begins right behind it.
    pub(crate) fn after(offset: String, sequence_number: Option<i64>) -> Self {
        Self {
            is_behind: true,
            ..Self::at(offset, sequence_number)
        }
    }

    /// The same start, as one that a read of files has too.
    pub(crate) fn start(&self) -> Start {
        // clone: whoever asks keeps it, and the hub is asked for it too.
        let (offset, sequence_number) = (self.offset.clone(), self.sequence_number);
        if self.is_behind {
            Start::AfterOffset {
                offset,
                sequence_number,
            }
        } else {
            Start::AtOffset {
                offset,
                sequence_number,
            }
        }
    }
}

/// The hub's first event at the offset, for whoever has files too.
pub(crate) enum FirstAtTheOffset {
    /// It is the one that is meant. The read of the hub goes on with it.
    TheOne { event: Reference, side: Side },
    /// The read of the hub is over.
    AnotherOne(OtherEvent),
}

/// An event of the hub that isn't the one that is meant.
pub(crate) struct OtherEvent {
    pub(crate) known: KnownEvent,
    /// `None` if any of its three fields can't be used.
    pub(crate) event: Option<Reference>,
}

impl OtherEvent {
    /// # Errors
    ///
    /// There is no memory for a copy of its offset.
    fn of(number: i64, message: &[u8]) -> Result<Self, LiveReadError> {
        let (known, event) = match event_of(message) {
            Ok(event) => (KnownEvent::Event(event.position), Some(event)),
            Err(error @ LiveError::Memory(_)) => return Err(error.into()),
            // Its offset can't be used, but it says where the event is.
            Err(LiveError::Event {
                sequence_number: Some(sequence_number),
                enqueued_time: Some(enqueued_time),
                ..
            }) => {
                let place = EventPosition {
                    sequence_number,
                    enqueued_time,
                };
                (KnownEvent::Event(place), None)
            }
            Err(LiveError::Event { .. }) => (KnownEvent::Number(number), None),
        };
        Ok(Self { known, event })
    }
}

/// What the hub has said to an offset that no event of its own fits.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum HubsWord {
    /// It gave another event. If that one has the offset, this is its number.
    AnotherEvent { with_the_offset: Option<i64> },
    /// It was open, and gave nothing.
    Nothing,
    /// It refused the offset.
    Refused,
    /// It wasn't asked, since the text can't be put to it.
    NotAsked,
}

impl fmt::Display for HubsWord {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::AnotherEvent {
                with_the_offset: Some(number),
            } => write!(
                f,
                "the hub's event with this offset has the sequence number {number}"
            ),
            Self::AnotherEvent {
                with_the_offset: None,
            } => f.write_str("the hub gave another event"),
            Self::Nothing => f.write_str("the hub gave no event in time"),
            Self::Refused => f.write_str("the hub refused it"),
            Self::NotAsked => {
                f.write_str("the hub was not asked, since no such text can be put to it")
            }
        }
    }
}

impl<P: HubPartition + HubQuestion> LiveRead<P>
where
    P::Receiver: 'static,
{
    /// The read starts at or after an offset (ITEM-19). The rest is as at [`Self::new`], and `answer_time` is also the time for the whole look.
    pub(crate) fn at_an_offset(
        partition: P,
        start: OffsetStart,
        max_map_entries: u64,
        answer_time: Duration,
        access: HubAccess,
    ) -> Self {
        let from = LiveStart::Earliest;
        let mut read = Self::new(partition, from, max_map_entries, answer_time, access);
        read.first_checkpoint = FirstCheckpoint::of(start.start());
        if let Some(offset) = HubOffset::of(&start.offset) {
            read.place = Place::AtOffset(offset);
            read.sought_offset = Some(start);
        } else {
            read.fails(LiveReadError::OffsetNotFound(HubsWord::NotAsked));
        }
        read
    }

    /// Comes back once the hub has given its first event at the offset, or the read has ended. If the future is dropped, nothing is lost, and the time runs on.
    pub(crate) async fn meets_the_offset(&mut self) {
        while self.sought_offset.is_some() {
            self.goes_on().await;
        }
    }

    /// Takes what the hub has given at the offset. `None` if nothing has come.
    pub(crate) fn take_first_at_the_offset(&mut self) -> Option<FirstAtTheOffset> {
        self.first_at_the_offset.take()
    }

    /// Does the next thing that brings the look on, until its time is over. If the future is dropped, nothing is lost, and the time runs on.
    pub(super) async fn looks_for_the_offset(&mut self) {
        let Some(start) = &mut self.sought_offset else {
            return;
        };
        let since = *start.since.get_or_insert_with(Instant::now);
        let answer_time = self.answer_time;
        let is_over = tokio::select! {
            // An event that is there counts, however late the program looks.
            biased;
            () = self.goes_on_at_the_link() => false,
            () = passes(since, answer_time) => true,
        };
        if is_over {
            // Nobody may read "not found" where nobody could ask.
            let trouble = self.trouble();
            // Nor does anybody know what would have come of the try.
            self.tries.is_given_up();
            self.fails(match trouble {
                None => LiveReadError::OffsetNotFound(HubsWord::Nothing),
                Some(trouble) => LiveReadError::NotReached {
                    time: answer_time,
                    trouble,
                },
            });
        }
    }

    /// The hub's first event has come. Whether it is the one that is meant. Then the read goes on with it, as one from a checkpoint that names it.
    pub(super) fn finds_the_offset(&mut self, message: &[u8]) -> Result<(), LiveReadError> {
        let Some(start) = self.sought_offset.take() else {
            return Ok(());
        };
        let (number, offset) = number_and_offset_of(message);
        let has_another_number =
            (start.sequence_number.zip(number)).is_some_and(|(wanted, number)| wanted != number);
        let has_the_offset = offset.map(|offset| offset == start.offset);
        // Another event is another one, also if its time can't be used. Without a number, nobody could say later which one it was.
        if let Some(number) = number
            && (has_another_number || has_the_offset == Some(false))
        {
            self.first_at_the_offset = Some(FirstAtTheOffset::AnotherOne(OtherEvent::of(
                number, message,
            )?));
            let with_the_offset = has_the_offset.and_then(|has_it| has_it.then_some(number));
            let word = HubsWord::AnotherEvent { with_the_offset };
            return Err(LiveReadError::OffsetNotFound(word));
        }
        // If a field can't be used, nobody can tell whether it is the one, or compare it later. Its own error says so.
        let event = event_of(message)?;
        let side = if start.is_behind {
            (self.first_checkpoint.is_behind_a_copy_of(&event)).map_err(LiveError::from)?;
            // The program hasn't had it.
            Side::After { merge_time: None }
        } else {
            Side::At
        };
        self.kept.named = Some(copy_of(&event)?);
        self.first_at_the_offset = Some(FirstAtTheOffset::TheOne {
            event: copy_of(&event)?,
            side,
        });
        let start = LiveStart::Event { event, side };
        self.place = start.place();
        self.steps = LiveSteps::new(start);
        Ok(())
    }

    /// The hub refuses the offset, as one from before its second region, or it doesn't fit into a request to this hub. Whether that is what has happened.
    pub(super) fn refuses_the_offset(&mut self, kind: EndingKind) -> bool {
        let word = if kind == EndingKind::PlaceRefused {
            HubsWord::Refused
        } else if kind == EndingKind::OffsetTooLong {
            HubsWord::NotAsked
        } else {
            return false;
        };
        let is_so = self.sought_offset.is_some();
        if is_so {
            if word == HubsWord::NotAsked {
                self.tries.is_given_up();
            }
            self.fails(LiveReadError::OffsetNotFound(word));
        }
        is_so
    }
}

/// The hub couldn't be reached at the end of the time.
pub(super) fn not_reached(time: Duration, trouble: Trouble) -> String {
    format!(
        "the read could not start at the offset: the hub could not be reached for {} seconds; the last trouble: {trouble}",
        time.as_secs_f64()
    )
}
