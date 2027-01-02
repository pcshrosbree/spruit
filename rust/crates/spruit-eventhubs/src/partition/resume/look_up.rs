//! The search for the event of a checkpoint, step by step (ITEM-19, "A checkpoint *after* an event").
//!
//! It goes back from the last file to one that begins early enough, and from there forward.

use super::{Found, Match, Met, Reference};
use crate::ReadError;
use crate::event::error::EventFault;
use crate::partition::by_steps::{Search, Wants, before};
use crate::partition::files_error::{FilesError, copied};
use crate::partition::search::Place;

/// Which file is early enough for the event, by its first one.
#[derive(Clone, Copy)]
enum Early {
    ByItsNumber,
    ByItsTimeToo,
}

/// The file that is early enough by its number is where the event should be. If it begins too late for that, it can still hold the event, but otherwise nothing in it counts
/// yet, and neither does a probable match. So the search looks for an exact one in that file alone, and then goes back once more.
pub(in crate::partition) struct LookUp {
    event: Reference,
    files: usize,
    /// The file that is open, or was the last one.
    at: usize,
    /// As long as it goes back.
    back: Option<Early>,
    /// What it meets while it looks in one file alone.
    alone: Option<Met>,
    /// The number of the event before, in this file.
    last: Option<i64>,
    /// What the files have shown that count.
    pub(in crate::partition) met: Met,
}

impl LookUp {
    /// For a list of so many files.
    pub(in crate::partition) fn begins(
        event: Reference,
        files: usize,
    ) -> (Self, Wants<Option<Found>>) {
        let mut search = Self {
            event,
            files,
            at: files,
            back: Some(Early::ByItsNumber),
            alone: None,
            last: None,
            met: Met::default(),
        };
        let wants = search.goes_back();
        (search, wants)
    }

    fn goes_back_once_more(&mut self) -> Wants<Option<Found>> {
        self.back = Some(Early::ByItsTimeToo);
        self.goes_back()
    }

    fn goes_back(&mut self) -> Wants<Option<Found>> {
        before(&mut self.at).unwrap_or_else(|| {
            // No file is early enough.
            self.back = None;
            self.goes_on_at(0)
        })
    }

    fn goes_on_at(&mut self, file: usize) -> Wants<Option<Found>> {
        if file >= self.files {
            return Wants::Nothing(None);
        }
        self.at = file;
        self.last = None;
        Wants::File(file)
    }
}

impl Search for LookUp {
    /// The place is at it. `None` if the files have neither the event nor a later one.
    type Found = Option<Found>;

    fn has_read(&mut self, place: &mut Place<'_>) -> Result<Wants<Self::Found>, FilesError> {
        let Some(first) = place.first() else {
            return Ok(Wants::Block);
        };
        if let Some(early) = self.back {
            let can_follow = self.event.can_follow(first);
            let is_early = match early {
                Early::ByItsNumber => {
                    first.sequence_number() <= self.event.position.sequence_number
                }
                Early::ByItsTimeToo => can_follow,
            };
            if !is_early && self.at > 0 {
                return Ok(self.goes_back());
            }
            self.back = None;
            self.last = None;
            // No file comes before the first one. So that one counts at once, however it begins.
            self.alone = (self.at > 0 && !can_follow).then(Met::default);
        }
        let met = self.alone.as_mut().unwrap_or(&mut self.met);
        let found = match place.look_in(&self.event, self.at, &mut self.last, met) {
            Ok(Some(found)) => found,
            Ok(None) => return Ok(Wants::Block),
            Err(error) => return self.has_failed(error.into()),
        };
        let Some(met) = self.alone.take() else {
            return Ok(Wants::Nothing(Some(found)));
        };
        let is_exact =
            || place.event().and_then(|found| self.event.matched_by(found)) == Some(Match::Exact);
        if matches!(found, Found::Same) && !met.has_fallen && is_exact() {
            return Ok(Wants::Nothing(Some(found)));
        }
        Ok(self.goes_back_once_more())
    }

    fn file_is_over(&mut self) -> Wants<Self::Found> {
        if self.back.is_some() {
            self.goes_back()
        } else if self.alone.take().is_some() {
            self.goes_back_once_more()
        } else {
            self.goes_on_at(self.at.saturating_add(1))
        }
    }

    /// It counts only on the way forward: if the search needs the file, it comes to it again.
    fn has_failed(&mut self, error: FilesError) -> Result<Wants<Self::Found>, FilesError> {
        let error = error.passed_over()?;
        if self.back.is_none() && self.alone.is_none() {
            self.met.fault(self.at, error);
        }
        Ok(self.file_is_over())
    }
}

impl Place<'_> {
    /// Goes to the first event of this block with the number of the checkpoint's or a later one. If a number doesn't rise before it, the search is over, but the file still says
    /// whether the files behind it count. `last` is the number of the event before, in this file.
    fn look_in(
        &mut self,
        checkpoint: &Reference,
        index: usize,
        last: &mut Option<i64>,
        met: &mut Met,
    ) -> Result<Option<Found>, ReadError> {
        let number = checkpoint.position.sequence_number;
        let mut found = None;
        for (place, event) in self.stored().events().enumerate() {
            let next = event.sequence_number();
            if !met.has_fallen && last.is_some_and(|last| next <= last) {
                met.has_fallen = true;
                let fault = EventFault::SequenceNumberNotRising;
                met.fault(index, self.unusable_at(place, event, fault).into());
            }
            if next >= number {
                let is_first = last.is_none();
                let what = if next == number {
                    Found::Same
                } else {
                    Found::Later { is_first }
                };
                found = Some((place, what));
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
            *last = Some(next);
        }
        Ok(found.map(|(place, what)| {
            self.go_to_event(place);
            what
        }))
    }
}
