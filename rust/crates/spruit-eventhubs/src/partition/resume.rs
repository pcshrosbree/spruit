//! Finds the place at which a read goes on from a checkpoint that names an event (ITEM-19, "A checkpoint *after* an event").
//!
//! The files either hold that event, or have not come as far, or have gone past it. A file that cannot be read can hide which
//! of the three it is. And the files can hold another history of the partition, whose numbers begin again (decision 0097).

use std::fmt;

use super::files_error::{FilesError, Group, Mismatch, copied};
use super::search::Place;
use super::{FilesRead, Gap, GapReason, Ready};
use crate::ReadError;
use crate::capture::batch::Event as StoredEvent;
use crate::event::error::EventFault;
use crate::event::position::{EventPosition, enqueued_time};

/// The event that a checkpoint names, with the three fields that are compared (ITEM-18).
#[derive(Clone, PartialEq, Eq)]
pub(crate) struct Reference {
    pub(crate) position: EventPosition,
    pub(crate) offset: String,
}

/// Without the offset: in a file, it can be any text.
impl fmt::Debug for Reference {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("Reference")
            .field("position", &self.position)
            .finish_non_exhaustive()
    }
}

/// Where the checkpoint is, seen from its event.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Side {
    /// The event does not come out again. The merge time is that of the checkpoint (MERGE-3), or `None` if the program has not
    /// had the event. For an older checkpoint that lacks it, though the program has had the event, whoever reads the
    /// checkpoint gives the event's own time (MERGE-4).
    After { merge_time: Option<i64> },
    /// The event is still to come.
    At,
}

/// A checkpoint that names an event, and what the program has chosen for it.
#[derive(Debug, Clone)]
pub(crate) struct Resume {
    pub(crate) event: Reference,
    pub(crate) side: Side,
    /// Whether the read goes past files that cannot be read and can hold the event, with a gap item (decision 0076).
    pub(crate) past_unreadable: bool,
}

/// An event with a lower number than the checkpoint's shows another history if it is later by more milliseconds than this
/// (decision 0097).
const ANOTHER_HISTORY: i64 = 10_000;

/// What the search has met on its way to the checkpoint's event. If it comes to that event, none of it counts.
#[derive(Default)]
struct Met {
    /// The fault that decides, of those in files that can hold the event: the first one in the list of the first group (ITEM-19).
    fault: Option<(Group, usize, FilesError)>,
    /// A number inside a file did not rise. The search is over then, and the files behind it can only give the error.
    has_fallen: bool,
    /// The first event that shows another history. One is enough, and its offset can be large.
    another_history: Option<Reference>,
}

/// What a file has for the event that is looked for.
enum Found {
    /// An event with its number.
    Same,
    /// A later event, and whether it is the first of its file.
    Later { is_first: bool },
    /// Neither.
    Nothing,
}

/// Where the search for an event has ended.
enum Ended<'f> {
    /// At an event with its number.
    AtItsNumber(Place<'f>),
    /// At the first later one, and whether that is the first of its file.
    Behind {
        place: Place<'f>,
        is_first: bool,
    },
    WithTheFiles,
}

/// What the files have for the event of a checkpoint, before the hub is asked.
#[cfg(feature = "storage")]
pub(super) enum AtTheCheckpoint<'f> {
    /// The event itself or probably, or another event under its number, or another history.
    Settled,
    WithoutIt {
        /// The first event with a greater number.
        behind: Option<Box<EventBehind<'f>>>,
        /// The first file that can hold the event and can't be read. The read can do without it if the hub has the event.
        hidden_by: Option<Hiding>,
    },
}

/// What the files have under the number of an event that the hub has given.
#[cfg(feature = "storage")]
#[derive(Debug)]
pub(super) enum InTheFiles {
    /// The same event, or probably the same.
    TheSame,
    AnotherOne,
    /// Nothing that says anything about it.
    Nothing,
    /// The same, but they hold this later event.
    LaterOne(Later),
}

/// An event of the files behind the one that the hub has given.
#[cfg(feature = "storage")]
#[derive(Debug)]
pub(super) struct Later {
    pub(super) number: i64,
    /// Why it can't be used, if its time can't be.
    pub(super) place: Result<EventPosition, FilesError>,
}

/// A damaged file, by its place in the list.
#[cfg(feature = "storage")]
pub(super) struct Hiding((usize, FilesError));

/// The files' first event behind that of a checkpoint.
#[cfg(feature = "storage")]
pub(super) struct EventBehind<'f> {
    place: Place<'f>,
    pub(super) number: i64,
    /// `None` if its time can't be used.
    pub(super) position: Option<EventPosition>,
    /// `None` if any of its three fields can't be used.
    pub(super) event: Option<Reference>,
    /// It is more than ten seconds earlier than the checkpoint's event, so it is from another history (decision 0177, point 2).
    pub(super) is_old: bool,
    /// Nothing can be missing between the two: it has the next number and begins its file, and the program has had the checkpoint's event.
    pub(super) follows: bool,
}

#[cfg(feature = "storage")]
impl<'f> EventBehind<'f> {
    fn of(place: Place<'f>, is_first: bool, resume: &Resume) -> Result<Option<Self>, FilesError> {
        let Some(event) = place.event() else {
            return Ok(None);
        };
        let number = event.sequence_number();
        // The error for an old one names all of it. So one that lacks a field isn't taken for old.
        let whole = match EventPosition::of(event) {
            Ok(position) => Some(Reference {
                position,
                offset: copied(event.offset())?,
            }),
            Err(_) => None,
        };
        let is_old =
            (whole.as_ref()).is_some_and(|whole| resume.event.is_much_later_than(whole.position));
        Ok(Some(Self {
            number,
            position: place.position(),
            event: whole,
            is_old,
            follows: is_first && resume.is_followed_by(number),
            place,
        }))
    }
}

/// How an event of the files matches that of a checkpoint (ITEM-18).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Match {
    Exact,
    /// Only the offset differs. It is probably the same event (decision 0098).
    Probable,
}

impl Resume {
    /// The last event that is known to have come before a break. An event that is still to come is none.
    pub(super) fn last_known(&self) -> Option<EventPosition> {
        match self.side {
            Side::After { .. } => Some(self.event.position),
            Side::At => None,
        }
    }

    /// The gap item for a probable match.
    pub(super) fn unproven(&self) -> Gap {
        Gap {
            reason: GapReason::PositionUnproven,
            last_known: self.last_known(),
            next_found: None,
        }
    }

    /// Whether nothing can be missing between the checkpoint and an event with this number. If the checkpoint's event is still
    /// to come, it is missing itself.
    fn is_followed_by(&self, number: i64) -> bool {
        matches!(self.side, Side::After { .. })
            && self.event.position.sequence_number.checked_add(1) == Some(number)
    }
}

impl Reference {
    /// `None` if it is another event, or if its time or offset cannot be used.
    fn matched_by(&self, event: StoredEvent<'_>) -> Option<Match> {
        let is_exact = event.offset() == self.offset;
        (EventPosition::of(event) == Ok(self.position)).then_some(if is_exact {
            Match::Exact
        } else {
            Match::Probable
        })
    }

    /// Whether a file that begins with this event can come before the one with the event of the reference. A first event without
    /// a usable time counts by its number alone.
    fn can_follow(&self, first: StoredEvent<'_>) -> bool {
        first.sequence_number() <= self.position.sequence_number
            && enqueued_time(first).is_none_or(|time| time <= self.position.enqueued_time)
    }

    /// Where this event is, which has a lower number, if it shows another history.
    fn is_followed_too_late_by(&self, event: StoredEvent<'_>) -> Option<EventPosition> {
        let position = EventPosition::of(event).ok()?;
        is_much_later(position, self.position).then_some(position)
    }

    /// Whether that event is from another history, though its number is higher.
    #[cfg(feature = "storage")]
    fn is_much_later_than(&self, event: EventPosition) -> bool {
        is_much_later(self.position, event)
    }
}

/// Within one history, an event with a lower number isn't so much later.
fn is_much_later(one: EventPosition, other: EventPosition) -> bool {
    let [one, other] = [one, other].map(|at| at.enqueued_time.unix_milliseconds());
    one.saturating_sub(other) > ANOTHER_HISTORY
}

impl Met {
    /// To be called in the order of the list.
    fn fault(&mut self, index: usize, error: FilesError) {
        let group = error.group();
        if self.fault.as_ref().is_none_or(|(least, ..)| group < *least) {
            self.fault = Some((group, index, error));
        }
    }
}

impl<'f> FilesRead<'f> {
    pub(super) fn resume(&mut self, resume: &Resume) -> Result<Ready, FilesError> {
        self.takes_the_merge_time(resume.side);
        let (ended, met) = self.look_up(&resume.event)?;
        match ended {
            Ended::AtItsNumber(place) => self.resume_at(place, resume, met),
            Ended::Behind { place, is_first } => {
                self.resume_without_the_event(place, is_first, resume, met)
            }
            Ended::WithTheFiles => self.resume_behind_the_files(resume, met),
        }
    }

    fn takes_the_merge_time(&mut self, side: Side) {
        if let Side::After {
            merge_time: Some(time),
        } = side
        {
            self.read.start_at_merge_time(time);
        }
    }

    /// Looks for the event of a checkpoint, for a read that can ask the hub for it too (decision 0177). If the files settle it by themselves, the next item is
    /// what follows from that.
    #[cfg(feature = "storage")]
    pub(super) fn looks_for_the_checkpoint(
        &mut self,
        resume: &Resume,
    ) -> Result<AtTheCheckpoint<'f>, FilesError> {
        self.start = None;
        self.takes_the_merge_time(resume.side);
        let found = self.settles_the_checkpoint(resume);
        found.map_err(|error| self.described(error))
    }

    #[cfg(feature = "storage")]
    fn settles_the_checkpoint(
        &mut self,
        resume: &Resume,
    ) -> Result<AtTheCheckpoint<'f>, FilesError> {
        let (ended, met) = self.look_up(&resume.event)?;
        let place = match ended {
            Ended::AtItsNumber(place) => {
                self.last_event_in = self.next.checked_sub(1);
                self.ready = self.resume_at(place, resume, met)?;
                return Ok(AtTheCheckpoint::Settled);
            }
            Ended::Behind { place, is_first } => Some((place, is_first)),
            Ended::WithTheFiles => None,
        };
        let hidden_by = self.end_at_a_fault(met.fault)?.map(Hiding);
        if let Some(event) = met.another_history {
            self.ready = disagreeing(resume, event)?;
            return Ok(AtTheCheckpoint::Settled);
        }
        let behind = place.map(|(place, is_first)| EventBehind::of(place, is_first, resume));
        Ok(AtTheCheckpoint::WithoutIt {
            behind: behind.transpose()?.flatten().map(Box::new),
            hidden_by,
        })
    }

    /// Begins with an event that the hub has given, or right behind it, if the files hold it too (decision 0055, point 11). Then the next item is what comes from
    /// there on. This read of the files is over otherwise.
    #[cfg(feature = "storage")]
    pub(super) fn begins_where_the_hub_does(
        &mut self,
        event: Reference,
        side: Side,
    ) -> Result<InTheFiles, FilesError> {
        self.start = None;
        let resume = Resume {
            event,
            side,
            past_unreadable: false,
        };
        let found = self.looks_for_the_hubs_event(&resume);
        found.map_err(|error| self.described(error))
    }

    #[cfg(feature = "storage")]
    fn looks_for_the_hubs_event(&mut self, resume: &Resume) -> Result<InTheFiles, FilesError> {
        let (ended, met) = self.look_up(&resume.event)?;
        let (place, is_first) = match ended {
            Ended::AtItsNumber(place) => {
                let event = place.event();
                let matched = event.and_then(|event| resume.event.matched_by(event));
                if let Some(matched) = matched.filter(|_| !met.has_fallen) {
                    self.unproven = (matched == Match::Probable).then(|| resume.unproven());
                    self.ready = self.begin_on(place, resume.side)?;
                    return Ok(InTheFiles::TheSame);
                }
                let is_whole = event.is_some_and(|event| EventPosition::of(event).is_ok());
                self.end_at_a_fault(met.fault)?;
                // A mismatch needs all three fields of both (ITEM-18).
                return Ok(if is_whole {
                    InTheFiles::AnotherOne
                } else {
                    InTheFiles::Nothing
                });
            }
            Ended::Behind { place, is_first } => (Some(place), is_first),
            Ended::WithTheFiles => (None, false),
        };
        // The hub has the event, so it doesn't matter if a damaged file could have held it too.
        self.end_at_a_fault(met.fault)?;
        let behind = place.map(|place| EventBehind::of(place, is_first, resume));
        let Some(behind) = behind.transpose()?.flatten() else {
            return Ok(InTheFiles::Nothing);
        };
        // An event that is much older is none behind this one, whatever its number is (decision 0177, point 2).
        if behind.is_old || met.another_history.is_some() {
            return Ok(InTheFiles::Nothing);
        }
        let place = match behind.position {
            Some(position) => Ok(position),
            None => match self.has_no_time(&behind) {
                Some(error) => Err(error),
                None => return Ok(InTheFiles::Nothing),
            },
        };
        Ok(InTheFiles::LaterOne(Later {
            number: behind.number,
            place,
        }))
    }

    /// The read goes on with this event. The next item is its block, or its own error.
    #[cfg(feature = "storage")]
    pub(super) fn goes_on_with(&mut self, behind: EventBehind<'f>) -> Result<(), FilesError> {
        let begun = self.begin_at(behind.place);
        self.ready = begun.map_err(|error| self.described(error))?;
        Ok(())
    }

    /// The error for the time of this event. This read of the files is over.
    #[cfg(feature = "storage")]
    pub(super) fn has_no_time(&mut self, behind: &EventBehind<'f>) -> Option<FilesError> {
        let fault = EventFault::EnqueuedTimeUnusable;
        let error = behind.place.unusable(behind.place.event()?, fault);
        Some(self.described(FilesError::from(error)))
    }

    /// The error of the file that can hold the checkpoint's event and can't be read. This read of the files is over.
    #[cfg(feature = "storage")]
    pub(super) fn is_hidden(&mut self, Hiding((index, error)): Hiding) -> FilesError {
        self.next = index.saturating_add(1);
        self.described(error)
    }

    /// Goes to the first event with this one's number or a greater one.
    fn look_up(&mut self, event: &Reference) -> Result<(Ended<'f>, Met), FilesError> {
        let number = event.position.sequence_number;
        let is_lower = |first: StoredEvent<'_>| first.sequence_number() <= number;
        let mut from = self.last_file_that_begins(self.files.len(), is_lower)?;
        // By its number, this file is where the event should be. If it begins too late for that, it can still hold the event, but
        // otherwise nothing in it counts yet, and neither does a probable match.
        if let Some(mut place) =
            from.take_if(|place| place.event().is_some_and(|first| !event.can_follow(first)))
        {
            let index = self.next.saturating_sub(1);
            if place.holds(event)? {
                return Ok((Ended::AtItsNumber(place), Met::default()));
            }
            from = self.last_file_that_begins(index, |first| event.can_follow(first))?;
        }
        let mut met = Met::default();
        loop {
            let opened = match from.take() {
                Some(place) => Ok(Some(place)),
                None => self.open_next(),
            };
            // The file that was opened last, or could not be.
            let index = self.next.saturating_sub(1);
            let mut place = match opened {
                Ok(Some(place)) => place,
                Ok(None) => return Ok((Ended::WithTheFiles, met)),
                Err(error) => {
                    met.fault(index, error.passed_over()?);
                    continue;
                }
            };
            match place.look_for(event, index, &mut met) {
                Ok(Found::Same) => return Ok((Ended::AtItsNumber(place), met)),
                Ok(Found::Later { is_first }) => {
                    return Ok((Ended::Behind { place, is_first }, met));
                }
                Ok(Found::Nothing) => {}
                Err(error) => met.fault(index, FilesError::from(error).passed_over()?),
            }
        }
    }

    pub(super) fn begin_on(&mut self, place: Place<'f>, side: Side) -> Result<Ready, FilesError> {
        match side {
            Side::After { .. } => self.begin_after(place),
            Side::At => self.begin_at(place),
        }
    }

    /// The files hold an event with the checkpoint's number.
    fn resume_at(
        &mut self,
        place: Place<'f>,
        resume: &Resume,
        met: Met,
    ) -> Result<Ready, FilesError> {
        let Some(event) = place.event() else {
            return Ok(Ready::default());
        };
        let matched = resume.event.matched_by(event);
        if let Some(matched) = matched.filter(|_| !met.has_fallen) {
            self.unproven = (matched == Match::Probable).then(|| resume.unproven());
            return self.begin_on(place, resume.side);
        }
        self.end_at_a_fault(met.fault)?;
        let position = EventPosition::of(event).map_err(|fault| place.unusable(event, fault))?;
        // Copied only now: an offset can be nearly as long as a block.
        let found = Reference {
            position,
            offset: copied(event.offset())?,
        };
        disagreeing(resume, found)
    }

    /// The files have gone past the checkpoint's event, and the one at `place` is the first later one.
    fn resume_without_the_event(
        &mut self,
        place: Place<'f>,
        is_first: bool,
        resume: &Resume,
        met: Met,
    ) -> Result<Ready, FilesError> {
        let fault = self.end_at_a_fault(met.fault)?;
        if let Some(event) = met.another_history {
            return disagreeing(resume, event);
        }
        // No number fits between the two events, so none can be missing, whatever the files hold that cannot be read.
        let is_followed = is_first
            && place
                .event()
                .is_some_and(|event| resume.is_followed_by(event.sequence_number()));
        let reason = match fault {
            _ if is_followed => None,
            None => Some(GapReason::FilesPositionMissing),
            Some(fault) => Some(self.go_past(fault, resume)?),
        };
        let next_found = place.position();
        let mut ready = self.begin_at(place)?;
        ready.gap = reason.map(|reason| Gap {
            reason,
            last_known: resume.last_known(),
            next_found,
        });
        Ok(ready)
    }

    /// The files end without the checkpoint's event or a later one. If all of them can be read, and nothing shows another history,
    /// they only trail.
    fn resume_behind_the_files(&mut self, resume: &Resume, met: Met) -> Result<Ready, FilesError> {
        let fault = self.end_at_a_fault(met.fault)?;
        if let Some(event) = met.another_history {
            return disagreeing(resume, event);
        }
        let Some(fault) = fault else {
            return Ok(Ready::default());
        };
        let reason = self.go_past(fault, resume)?;
        self.next = self.files.len();
        Ok(Ready {
            gap: Some(Gap {
                reason,
                last_known: resume.last_known(),
                next_found: None,
            }),
            ..Ready::default()
        })
    }

    /// Ends the read if a fault ends every resume. Otherwise this gives the one of a file that the read can go past.
    fn end_at_a_fault(
        &mut self,
        fault: Option<(Group, usize, FilesError)>,
    ) -> Result<Option<(usize, FilesError)>, FilesError> {
        match fault {
            None => Ok(None),
            Some((Group::CannotBeRead, index, error)) => Ok(Some((index, error))),
            Some((Group::ChangedOrGone | Group::Refused, index, error)) => {
                self.next = index.saturating_add(1);
                Err(error)
            }
        }
    }

    /// Goes past the files that cannot be read, or ends the read with the error of the first one.
    fn go_past(
        &mut self,
        (index, error): (usize, FilesError),
        resume: &Resume,
    ) -> Result<GapReason, FilesError> {
        if resume.past_unreadable {
            return Ok(GapReason::FileUnreadable);
        }
        self.next = index.saturating_add(1);
        Err(error)
    }
}

/// What comes out if the files disagree with the checkpoint: another event under its event's number, or another history.
fn disagreeing(resume: &Resume, found: Reference) -> Result<Ready, FilesError> {
    let expected = Reference {
        position: resume.event.position,
        offset: copied(&resume.event.offset)?,
    };
    Ok(Ready {
        gap: Some(Gap {
            reason: GapReason::PositionMismatch,
            last_known: resume.last_known(),
            next_found: None,
        }),
        error: Some(FilesError::PositionMismatch(Box::new(Mismatch {
            expected,
            found,
        }))),
        ..Ready::default()
    })
}

impl Place<'_> {
    /// Whether this file has the event, by an exact match, looked for from the first one of this block on. Nothing else in the file
    /// counts, and no fault. If the event is there, the place is at it.
    fn holds(&mut self, event: &Reference) -> Result<bool, FilesError> {
        let mut met = Met::default();
        let found = match self.look_for(event, 0, &mut met) {
            Ok(found) => found,
            Err(error) => {
                FilesError::from(error).passed_over()?;
                return Ok(false);
            }
        };
        let is_same = matches!(found, Found::Same) && !met.has_fallen;
        Ok(is_same && self.event().and_then(|found| event.matched_by(found)) == Some(Match::Exact))
    }

    /// Goes to the first event with the number of the checkpoint's or a later one, from the first one of this block to the end of
    /// the file. If a number does not rise before it, the search is over, but the file still says whether the files behind it count.
    fn look_for(
        &mut self,
        checkpoint: &Reference,
        index: usize,
        met: &mut Met,
    ) -> Result<Found, ReadError> {
        let number = checkpoint.position.sequence_number;
        let mut last = None;
        loop {
            let mut found = None;
            for (place, event) in self.stored().events().enumerate() {
                let next = event.sequence_number();
                if !met.has_fallen && last.is_some_and(|last| next <= last) {
                    met.has_fallen = true;
                    let fault = EventFault::SequenceNumberNotRising;
                    met.fault(index, self.unusable_at(place, event, fault).into());
                }
                if next >= number {
                    found = Some((place, next, last.is_none()));
                    break;
                }
                if met.another_history.is_none()
                    && let Some(position) = checkpoint.is_followed_too_late_by(event)
                {
                    met.another_history = Some(Reference {
                        position,
                        offset: copied(event.offset())?,
                    });
                }
                last = Some(next);
            }
            if let Some((place, next, is_first)) = found {
                self.go_to_event(place);
                return Ok(if next == number {
                    Found::Same
                } else {
                    Found::Later { is_first }
                });
            }
            if !self.read_block()? {
                return Ok(Found::Nothing);
            }
        }
    }
}
