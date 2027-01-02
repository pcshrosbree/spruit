//! Finds the place at which a read goes on from a checkpoint that names an event (ITEM-19, "A checkpoint *after* an event").
//!
//! The files either hold that event, or have not come as far, or have gone past it. A file that cannot be read can hide which
//! of the three it is. And the files can hold another history of the partition, whose numbers begin again (decision 0097).

pub(super) mod look_up;

use std::fmt;

use self::look_up::LookUp;
use super::begun::Begun;
use super::by_steps::Over;
use super::files_error::{FilesError, Group, Mismatch, copied};
#[cfg(feature = "storage")]
use super::known_events::KnownEvent;
use super::search::Place;
use super::sought::Sought;
use super::{FilesRead, Gap, GapReason};
use crate::capture::batch::Event as StoredEvent;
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
#[derive(Debug, Clone, PartialEq, Eq)]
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
pub(super) struct Met {
    /// The fault that decides, of those in files that can hold the event: the first one in the list of the first group (ITEM-19).
    fault: Option<(Group, usize, FilesError)>,
    /// A number inside a file did not rise. The search is over then, and the files behind it can only give the error.
    has_fallen: bool,
    /// The first event that shows another history. One is enough, and its offset can be large.
    another_history: Option<Reference>,
}

/// What a file has for the event that is looked for.
pub(super) enum Found {
    /// An event with its number.
    Same,
    /// A later event, and whether it is the first of its file.
    Later { is_first: bool },
}

/// Where the search for an event has ended.
pub(super) enum Ended<'f> {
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
    LaterOne(KnownEvent),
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
    /// What a read of the hub has to know of it.
    #[cfg(feature = "storage")]
    pub(super) fn known(&self) -> KnownEvent {
        (self.position).map_or(KnownEvent::Number(self.number), KnownEvent::Event)
    }

    /// The read goes on with it.
    pub(super) fn begins(self) -> Begun<'f> {
        Begun::at(self.place)
    }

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

    /// The read goes on by this event, which matches that of the checkpoint.
    fn begins_at<'f>(&self, place: Place<'f>, matched: Match) -> Result<Begun<'f>, FilesError> {
        Ok(Begun {
            unproven: (matched == Match::Probable).then(|| self.unproven()),
            ..Begun::on(self.side, place)?
        })
    }

    /// Whether nothing can be missing between the checkpoint and an event with this number. If the checkpoint's event is still
    /// to come, it is missing itself.
    fn is_followed_by(&self, number: i64) -> bool {
        self.next_number() == Some(number)
    }

    /// That number. `None` if there is none.
    fn next_number(&self) -> Option<i64> {
        match self.side {
            Side::After { .. } => self.event.position.sequence_number.checked_add(1),
            Side::At => None,
        }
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
pub(super) fn is_much_later(one: EventPosition, other: EventPosition) -> bool {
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
    pub(super) fn resume(&mut self, resume: &Resume) -> Result<Begun<'f>, FilesError> {
        self.sought.takes_the_merge_time(resume.side);
        let found = self.looks_up(resume)?;
        self.sought.resumes(found, resume)
    }

    /// Goes to the first event with this one's number or a greater one.
    fn looks_up(&mut self, resume: &Resume) -> Result<(Ended<'f>, Met), FilesError> {
        Ok(ended(self.runs(LookUp::begins(resume, self.files.len()))?))
    }
}

/// What follows from a search for the event of a checkpoint.
impl Sought {
    pub(super) fn takes_the_merge_time(&mut self, side: Side) {
        if let Side::After {
            merge_time: Some(time),
        } = side
        {
            self.merge_time = Some(time);
        }
    }

    /// For a read of files alone.
    pub(super) fn resumes<'f>(
        &mut self,
        (ended, met): (Ended<'f>, Met),
        resume: &Resume,
    ) -> Result<Begun<'f>, FilesError> {
        match ended {
            Ended::AtItsNumber(place) => self.resume_at(place, resume, met),
            Ended::Behind { place, is_first } => {
                self.resume_without_the_event(place, is_first, resume, met)
            }
            Ended::WithTheFiles => self.resume_behind_the_files(resume, met),
        }
    }

    /// The read ends with the error of a damaged file that can hold the event.
    #[cfg(feature = "storage")]
    pub(super) fn is_hidden_by<'f>(&mut self, Hiding((index, error)): Hiding) -> Begun<'f> {
        self.next = index.saturating_add(1);
        Begun::failed(error)
    }

    /// For a read that can ask the hub for the event too. If the files settle it by themselves, this says what follows from that.
    #[cfg(feature = "storage")]
    pub(super) fn settles_the_checkpoint<'f>(
        &mut self,
        (ended, met): (Ended<'f>, Met),
        resume: &Resume,
    ) -> Result<(AtTheCheckpoint<'f>, Option<Begun<'f>>), FilesError> {
        let place = match ended {
            Ended::AtItsNumber(place) => {
                self.last_event_in = self.next.checked_sub(1);
                let begun = self.resume_at(place, resume, met)?;
                return Ok((AtTheCheckpoint::Settled, Some(begun)));
            }
            Ended::Behind { place, is_first } => Some((place, is_first)),
            Ended::WithTheFiles => None,
        };
        let hidden_by = self.end_at_a_fault(met.fault)?.map(Hiding);
        if let Some(event) = met.another_history {
            let begun = disagreeing(resume, event)?;
            return Ok((AtTheCheckpoint::Settled, Some(begun)));
        }
        let behind = place.map(|(place, is_first)| EventBehind::of(place, is_first, resume));
        let found = AtTheCheckpoint::WithoutIt {
            behind: behind.transpose()?.flatten().map(Box::new),
            hidden_by,
        };
        Ok((found, None))
    }

    /// Whether the files hold an event that the hub has given. If they do, the read goes on there.
    #[cfg(feature = "storage")]
    pub(super) fn has_the_hubs_event<'f>(
        &mut self,
        (ended, met): (Ended<'f>, Met),
        resume: &Resume,
    ) -> Result<(InTheFiles, Option<Begun<'f>>), FilesError> {
        let (place, is_first) = match ended {
            Ended::AtItsNumber(place) => {
                let event = place.event();
                let matched = event.and_then(|event| resume.event.matched_by(event));
                if let Some(matched) = matched.filter(|_| !met.has_fallen) {
                    let begun = resume.begins_at(place, matched)?;
                    return Ok((InTheFiles::TheSame, Some(begun)));
                }
                let is_whole = event.is_some_and(|event| EventPosition::of(event).is_ok());
                self.end_at_a_fault(met.fault)?;
                // A mismatch needs all three fields of both (ITEM-18).
                let found = if is_whole {
                    InTheFiles::AnotherOne
                } else {
                    InTheFiles::Nothing
                };
                return Ok((found, None));
            }
            Ended::Behind { place, is_first } => (Some(place), is_first),
            Ended::WithTheFiles => (None, false),
        };
        // The hub has the event, so it doesn't matter if a damaged file could have held it too.
        self.end_at_a_fault(met.fault)?;
        let behind = place.map(|place| EventBehind::of(place, is_first, resume));
        let Some(behind) = behind.transpose()?.flatten() else {
            return Ok((InTheFiles::Nothing, None));
        };
        // An event that is much older is none behind this one, whatever its number is (decision 0177, point 2).
        if behind.is_old || met.another_history.is_some() {
            return Ok((InTheFiles::Nothing, None));
        }
        Ok((InTheFiles::LaterOne(behind.known()), None))
    }

    /// The files hold an event with the checkpoint's number.
    fn resume_at<'f>(
        &mut self,
        place: Place<'f>,
        resume: &Resume,
        met: Met,
    ) -> Result<Begun<'f>, FilesError> {
        let Some(event) = place.event() else {
            return Ok(Begun::default());
        };
        let matched = resume.event.matched_by(event);
        if let Some(matched) = matched.filter(|_| !met.has_fallen) {
            return resume.begins_at(place, matched);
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
    fn resume_without_the_event<'f>(
        &mut self,
        place: Place<'f>,
        is_first: bool,
        resume: &Resume,
        met: Met,
    ) -> Result<Begun<'f>, FilesError> {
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
        Ok(Begun {
            gap: reason.map(|reason| Gap {
                reason,
                last_known: resume.last_known(),
                next_found,
            }),
            ..Begun::at(place)
        })
    }

    /// The files end without the checkpoint's event or a later one. If all of them can be read, and nothing shows another history,
    /// they only trail.
    fn resume_behind_the_files<'f>(
        &mut self,
        resume: &Resume,
        met: Met,
    ) -> Result<Begun<'f>, FilesError> {
        let fault = self.end_at_a_fault(met.fault)?;
        if let Some(event) = met.another_history {
            return disagreeing(resume, event);
        }
        let Some(fault) = fault else {
            return Ok(Begun::default());
        };
        let reason = self.go_past(fault, resume)?;
        self.next = self.files;
        Ok(Begun {
            gap: Some(Gap {
                reason,
                last_known: resume.last_known(),
                next_found: None,
            }),
            ..Begun::default()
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

/// Where the search has ended, with what it has met.
pub(super) fn ended<'f>(over: Over<'f, LookUp>) -> (Ended<'f>, Met) {
    let ended = match (over.found, over.place) {
        (Some(Found::Same), Some(place)) => Ended::AtItsNumber(place),
        (Some(Found::Later { is_first }), Some(place)) => Ended::Behind { place, is_first },
        (None, _) | (_, None) => Ended::WithTheFiles,
    };
    (ended, over.search.met)
}

/// What comes out if the files disagree with the checkpoint: another event under its event's number, or another history.
fn disagreeing<'f>(resume: &Resume, found: Reference) -> Result<Begun<'f>, FilesError> {
    let expected = Reference {
        position: resume.event.position,
        offset: copied(&resume.event.offset)?,
    };
    Ok(Begun {
        gap: Some(Gap {
            reason: GapReason::PositionMismatch,
            last_known: resume.last_known(),
            next_found: None,
        }),
        error: Some(FilesError::PositionMismatch(Box::new(Mismatch {
            expected,
            found,
        }))),
        ..Begun::default()
    })
}
