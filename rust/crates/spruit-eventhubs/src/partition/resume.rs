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

/// How an event of the files matches that of a checkpoint (ITEM-18).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Match {
    Exact,
    /// Only the offset differs. It is probably the same event (decision 0098).
    Probable,
}

impl Resume {
    /// The last event that is known to have come before a break. An event that is still to come is none.
    fn last_known(&self) -> Option<EventPosition> {
        match self.side {
            Side::After { .. } => Some(self.event.position),
            Side::At => None,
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
        let [late, own] = [position, self.position].map(|at| at.enqueued_time.unix_milliseconds());
        (late.saturating_sub(own) > ANOTHER_HISTORY).then_some(position)
    }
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
        if let Side::After {
            merge_time: Some(time),
        } = resume.side
        {
            self.read.start_at_merge_time(time);
        }
        let number = resume.event.position.sequence_number;
        let is_lower = |first: StoredEvent<'_>| first.sequence_number() <= number;
        let mut from = self.last_file_that_begins(self.files.len(), is_lower)?;
        // By its number, this file is where the event should be. If it begins too late for that, it can still hold the event, but
        // otherwise nothing in it counts yet, and neither does a probable match.
        if let Some(mut place) = from.take_if(|place| {
            place
                .event()
                .is_some_and(|first| !resume.event.can_follow(first))
        }) {
            let index = self.next.saturating_sub(1);
            if place.holds(&resume.event)? {
                return self.begin_on(place, resume.side);
            }
            from = self.last_file_that_begins(index, |first| resume.event.can_follow(first))?;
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
                Ok(None) => return self.resume_behind_the_files(resume, met),
                Err(error) => {
                    met.fault(index, error.passed_over()?);
                    continue;
                }
            };
            match place.look_for(&resume.event, index, &mut met) {
                Ok(Found::Same) => return self.resume_at(place, resume, met),
                Ok(Found::Later { is_first }) => {
                    return self.resume_without_the_event(place, is_first, resume, met);
                }
                Ok(Found::Nothing) => {}
                Err(error) => met.fault(index, FilesError::from(error).passed_over()?),
            }
        }
    }

    fn begin_on(&mut self, place: Place<'f>, side: Side) -> Result<Ready, FilesError> {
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
            self.unproven = (matched == Match::Probable).then(|| Gap {
                reason: GapReason::PositionUnproven,
                last_known: resume.last_known(),
                next_found: None,
            });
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
