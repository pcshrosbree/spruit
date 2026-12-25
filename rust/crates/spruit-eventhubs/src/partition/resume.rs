//! Finds the place at which a read goes on from a checkpoint that names an event (ITEM-19, "A checkpoint *after* an event").
//!
//! The files either hold that event, or have not come as far, or have gone past it. A file that cannot be read can hide which
//! of the three it is.

use std::fmt;

use super::files_error::{FilesError, Group, Mismatch, copied};
use super::search::Place;
use super::{FilesRead, Gap, GapReason, Ready};
use crate::ReadError;
use crate::event::error::EventFault;
use crate::event::position::EventPosition;

/// The event that a checkpoint names, with all three fields by which it is known again (invariant 5).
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

/// The fault that decides, of those in files that can hold the event: the first one in the list of the first group (ITEM-19).
#[derive(Default)]
struct Faults(Option<(Group, usize, FilesError)>);

/// What a file has for the event that is looked for.
enum Found {
    /// An event with its number.
    Same,
    /// A later event, and whether it is the first of its file.
    Later { is_first: bool },
    /// Neither.
    Nothing,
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

impl Faults {
    /// To be called in the order of the list.
    fn add(&mut self, index: usize, error: FilesError) {
        let group = error.group();
        if self.0.as_ref().is_none_or(|(least, ..)| group < *least) {
            self.0 = Some((group, index, error));
        }
    }
}

impl<'f> FilesRead<'f> {
    pub(super) fn resume(&mut self, resume: Resume) -> Result<Ready, FilesError> {
        if let Side::After {
            merge_time: Some(time),
        } = resume.side
        {
            self.read.start_at_merge_time(time);
        }
        let number = resume.event.position.sequence_number;
        let mut from = self.last_file_that_begins_up_to(number)?;
        let mut faults = Faults::default();
        loop {
            let opened = match from.take() {
                Some(place) => Ok(Some(place)),
                None => self.open_next(),
            };
            // The file that was opened last, or could not be.
            let index = self.next.saturating_sub(1);
            let mut place = match opened {
                Ok(Some(place)) => place,
                Ok(None) => return self.resume_behind_the_files(&resume, faults),
                Err(error) => {
                    faults.add(index, error.passed_over()?);
                    continue;
                }
            };
            let mut falls = None;
            match place.look_for(number, &mut falls) {
                Ok(Found::Same) => {
                    // The event is not in another file, so a fault of one does not count.
                    return match falls {
                        Some(error) => Err(FilesError::Read(error)),
                        None => self.resume_at(place, resume),
                    };
                }
                Ok(Found::Later { is_first }) => {
                    if let Some(error) = falls {
                        faults.add(index, error.into());
                    }
                    return self.resume_without_the_event(place, is_first, &resume, faults);
                }
                Ok(Found::Nothing) => {
                    if let Some(error) = falls {
                        faults.add(index, error.into());
                    }
                }
                Err(error) => {
                    // The fall comes first in the file.
                    let error = FilesError::from(error).passed_over()?;
                    faults.add(index, falls.map_or(error, FilesError::from));
                }
            }
        }
    }

    /// The files hold an event with the checkpoint's number.
    fn resume_at(&mut self, place: Place<'f>, resume: Resume) -> Result<Ready, FilesError> {
        let Some(event) = place.event() else {
            return Ok(Ready::default());
        };
        let position = EventPosition::of(event).map_err(|fault| place.unusable(event, fault))?;
        if position != resume.event.position || event.offset() != resume.event.offset {
            // Copied only now: an offset can be nearly as long as a block.
            let found = Reference {
                position,
                offset: copied(event.offset())?,
            };
            return Ok(Ready {
                gap: Some(Gap {
                    reason: GapReason::PositionMismatch,
                    last_known: resume.last_known(),
                    next_found: None,
                }),
                error: Some(FilesError::PositionMismatch(Box::new(Mismatch {
                    expected: resume.event,
                    found,
                }))),
                ..Ready::default()
            });
        }
        match resume.side {
            Side::After { .. } => self.begin_after(place),
            Side::At => self.begin_at(place),
        }
    }

    /// The files have gone past the checkpoint's event, and the one at `place` is the first later one.
    fn resume_without_the_event(
        &mut self,
        place: Place<'f>,
        is_first: bool,
        resume: &Resume,
        faults: Faults,
    ) -> Result<Ready, FilesError> {
        let is_followed = place
            .event()
            .is_some_and(|event| resume.is_followed_by(event.sequence_number()));
        let reason = match faults.0 {
            None if is_followed && is_first => None,
            None => Some(GapReason::FilesPositionMissing),
            // No number fits between the two events, so none can be missing, whatever those files hold.
            Some((Group::CannotBeRead, ..)) if is_followed => None,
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

    /// The files end without the checkpoint's event or a later one. If all of them can be read, they only trail.
    fn resume_behind_the_files(
        &mut self,
        resume: &Resume,
        faults: Faults,
    ) -> Result<Ready, FilesError> {
        let Some(fault) = faults.0 else {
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

    /// Goes past the files that cannot be read, or ends the read with the error of the one that decides.
    fn go_past(
        &mut self,
        (group, index, error): (Group, usize, FilesError),
        resume: &Resume,
    ) -> Result<GapReason, FilesError> {
        if group == Group::CannotBeRead && resume.past_unreadable {
            return Ok(GapReason::FileUnreadable);
        }
        self.next = index.saturating_add(1);
        Err(error)
    }
}

impl Place<'_> {
    /// Goes to the first event with this number or a later one, from the first one of this block to the end of the file. The
    /// first number that does not rise goes into `falls`, and the search goes on: if the event comes behind it, no other file
    /// can hold it.
    fn look_for(&mut self, number: i64, falls: &mut Option<ReadError>) -> Result<Found, ReadError> {
        let mut last = None;
        loop {
            let mut found = None;
            for (place, event) in self.stored().events().enumerate() {
                let next = event.sequence_number();
                if falls.is_none() && last.is_some_and(|last| next <= last) {
                    let fault = EventFault::SequenceNumberNotRising;
                    *falls = Some(self.unusable_at(place, event, fault));
                }
                if next >= number {
                    found = Some((place, next, last.is_none()));
                    break;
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
