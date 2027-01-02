//! The search for the event of a checkpoint, step by step (ITEM-19, "A checkpoint *after* an event").
//!
//! It goes back from the last file to one that begins early enough, and from there forward. If requests have failed on the way, a later file that answers after all can rule out
//! what the search has met. So it asks for those again before it says that the event is missing (decision 0134, whose steps the code names).

use super::{Found, Match, Met, Reference, Resume};
use crate::ReadError;
use crate::event::error::EventFault;
use crate::event::position::EventPosition;
use crate::partition::by_steps::{Search, Wants, before};
use crate::partition::files_error::{FilesError, Group, copied};
use crate::partition::search::Place;
use crate::partition::search::not_heard::NotHeard;

/// Which file is early enough for the event, by its first one.
#[derive(Clone, Copy)]
enum Early {
    ByItsNumber,
    ByItsTimeToo,
}

/// The file that is early enough by its number is where the event should be. If it begins too late for that, it can still hold the event, but otherwise nothing in it counts
/// yet, and neither does a probable match. So the search looks for an exact one in that file alone, and then goes back once more.
enum Way {
    Back(Early),
    /// It looks in one file alone, and this is what it meets there.
    Alone(Met),
    Forward,
    /// The first look hasn't found the event. This asks the files that failed in it, from the last one back (step 1).
    AsksForTheFirstLook,
    /// The search would end badly. This asks the later files that haven't answered (step 4).
    AsksBeforeTheEnd(BadEnd),
}

/// What the search would end with, if no later file changes that.
#[derive(Clone, Copy)]
struct BadEnd {
    /// The fault that decides, with its file. `None` for a gap item.
    fault: Option<(Group, usize)>,
    /// The last file that the search has come to on its way forward.
    at: usize,
}

/// See the module.
pub(in crate::partition) struct LookUp {
    event: Reference,
    /// The number of an event behind which nothing can be missing.
    next: Option<i64>,
    files: usize,
    /// The file that is open, or was the last one.
    at: usize,
    way: Way,
    /// The first look goes by the number alone (decision 0097, point 1). It isn't over yet.
    is_first_look: bool,
    /// The last file that is early enough by its number.
    by_number: Option<usize>,
    /// Where the way forward begins, once that is known.
    from: Option<usize>,
    /// The number of the event before, in this file.
    last: Option<i64>,
    not_heard: NotHeard,
    /// What the files have shown that count.
    pub(in crate::partition) met: Met,
}

impl LookUp {
    /// For a list of so many files.
    pub(in crate::partition) fn begins(
        resume: &Resume,
        files: usize,
    ) -> (Self, Wants<Option<Found>>) {
        let mut search = Self {
            // clone: the search and what follows from it each need the event.
            event: resume.event.clone(),
            next: resume.next_number(),
            files,
            at: files,
            way: Way::Back(Early::ByItsNumber),
            is_first_look: true,
            by_number: None,
            from: None,
            last: None,
            not_heard: NotHeard::default(),
            met: Met::default(),
        };
        let wants = search.goes_back(Early::ByItsNumber);
        (search, wants)
    }

    fn goes_back(&mut self, early: Early) -> Wants<Option<Found>> {
        self.way = Way::Back(early);
        self.last = None;
        while let Some(wants) = before(&mut self.at) {
            // Step 2. One that has failed again is passed over.
            if self.not_heard.asks_on_the_way_back(self.at) {
                return wants;
            }
        }
        // No file is early enough.
        self.from = Some(0);
        self.first_look_is_over()
    }

    /// The first look hasn't found the event, or there was none any more.
    fn first_look_is_over(&mut self) -> Wants<Option<Found>> {
        if std::mem::take(&mut self.is_first_look) {
            self.way = Way::AsksForTheFirstLook;
            self.at = self.files;
            return self.asks_for_the_first_look();
        }
        self.goes_on_with_the_second_look()
    }

    fn asks_for_the_first_look(&mut self) -> Wants<Option<Found>> {
        self.last = None;
        match self.not_heard.next_on_the_way_back(self.at) {
            Some(file) => {
                self.at = file;
                Wants::File(file)
            }
            None => self.goes_on_with_the_second_look(),
        }
    }

    fn goes_on_with_the_second_look(&mut self) -> Wants<Option<Found>> {
        if let Some(from) = self.from {
            return self.goes_forward_from(from);
        }
        self.at = self.by_number.unwrap_or(0);
        self.goes_back(Early::ByItsTimeToo)
    }

    fn goes_forward_from(&mut self, file: usize) -> Wants<Option<Found>> {
        self.begins_forward(file);
        self.needs(file)
    }

    /// Nothing that the search has met in other files counts.
    fn begins_forward(&mut self, file: usize) {
        self.way = Way::Forward;
        self.from = Some(file);
        self.last = None;
        self.met = Met::default();
    }

    /// This is the next file on the way forward. One that hasn't answered in its turn is passed over (step 3).
    fn needs(&mut self, mut file: usize) -> Wants<Option<Found>> {
        self.last = None;
        while file < self.files {
            self.at = file;
            if self.not_heard.asks_on_the_way_forward(file) {
                return Wants::File(file);
            }
            file = file.saturating_add(1);
        }
        self.ends(None, None)
    }

    /// The file says with its first event where it belongs. `None` if the search looks for the event in it.
    fn begins_with(&mut self, place: &Place<'_>) -> Option<Wants<Option<Found>>> {
        let first = place.first()?;
        let can_follow = self.event.can_follow(first);
        let has_its_number = first.sequence_number() <= self.event.position.sequence_number;
        // Of the files that had not answered, this can be the last one that is early enough. Or it is that one, and the first look still lacks some of its blocks.
        let is_last_by_number = has_its_number
            && (Some(self.at) > self.by_number
                || Some(self.at) == self.by_number && self.not_heard.lacks(self.at));
        let looks_here = match self.way {
            Way::Back(Early::ByItsNumber) => has_its_number || self.at == 0,
            // No file comes before the first one. So that one counts at once, however it begins.
            Way::Back(Early::ByItsTimeToo) => can_follow || self.at == 0,
            Way::AsksForTheFirstLook => has_its_number,
            Way::AsksBeforeTheEnd(_) => can_follow || is_last_by_number,
            Way::Alone(_) => return None,
            Way::Forward => {
                if self.from == Some(self.at) || !(can_follow || is_last_by_number) {
                    return None;
                }
                true
            }
        };
        self.not_heard.hears(self.at);
        if !looks_here {
            return Some(match self.way {
                Way::Back(early) => self.goes_back(early),
                Way::AsksBeforeTheEnd(end) => self.asks_before_the_end(end),
                Way::AsksForTheFirstLook | Way::Alone(_) | Way::Forward => {
                    self.asks_for_the_first_look()
                }
            });
        }
        if is_last_by_number {
            self.by_number = Some(self.at);
        }
        if matches!(self.way, Way::AsksForTheFirstLook) {
            // The second look begins at this file.
            self.from = None;
        }
        if can_follow || self.at == 0 {
            self.begins_forward(self.at);
        } else {
            self.way = Way::Alone(Met::default());
            self.met = Met::default();
        }
        None
    }

    /// The way forward is over: with what it has found at the place, or with the files.
    fn ends(&mut self, found: Option<Found>, place: Option<&Place<'_>>) -> Wants<Option<Found>> {
        if self.not_heard.is_empty() || self.is_good(found.as_ref(), place) {
            return Wants::Nothing(found);
        }
        let end = BadEnd {
            fault: (self.met.fault.as_ref()).map(|(group, file, _)| (*group, *file)),
            at: self.at,
        };
        if (self.not_heard).has_a_turn_behind(self.at, self.by_number) {
            self.way = Way::AsksBeforeTheEnd(end);
            return self.asks_before_the_end(end);
        }
        self.failed_by(end)
            .map_or(Wants::Nothing(found), Wants::Failed)
    }

    /// The file whose failed request ends the read, if the search would end so. A failed request is a fault like others that end every resume.
    fn failed_by(&self, end: BadEnd) -> Option<usize> {
        let from = self.from.unwrap_or(0);
        let file = (self.not_heard).first_needed(from, end.at, self.by_number)?;
        end.fault
            .is_none_or(|fault| (Group::Refused, file) < fault)
            .then_some(file)
    }

    fn asks_before_the_end(&mut self, end: BadEnd) -> Wants<Option<Found>> {
        self.last = None;
        if let Some(file) = self.not_heard.next_turn(self.at, self.by_number) {
            self.at = file;
            return Wants::File(file);
        }
        // None has changed the end. If it isn't a failed request, its file has to be open again.
        self.failed_by(end).map_or_else(
            || self.goes_forward_from(self.from.unwrap_or(0)),
            Wants::Failed,
        )
    }

    /// Whether the read begins without a fault, and without a gap item that says that the event is missing. No answer of a later file is needed for that.
    fn is_good(&self, found: Option<&Found>, place: Option<&Place<'_>>) -> bool {
        let event = place.and_then(Place::event);
        if matches!(found, Some(Found::Same)) {
            let matched = event.and_then(|event| self.event.matched_by(event));
            return matched.is_some() && !self.met.has_fallen;
        }
        let fault = self.met.fault.as_ref().map(|(group, ..)| *group);
        let needs_an_answer = (self
            .not_heard
            .first_needed(self.from.unwrap_or(0), self.at, None))
        .is_some_and(|file| file <= self.at);
        if needs_an_answer
            || self.met.another_history.is_some()
            || fault.is_some_and(|group| group != Group::CannotBeRead)
        {
            return false;
        }
        match found {
            Some(Found::Later { is_first: true }) => event.is_some_and(|event| {
                self.next == Some(event.sequence_number()) && EventPosition::of(event).is_ok()
            }),
            Some(_) => false,
            None => fault.is_none(),
        }
    }

    /// The open file is over, or can't be read on from here.
    fn goes_on_behind_the_file(&mut self) -> Wants<Option<Found>> {
        match self.way {
            Way::Back(early) => self.goes_back(early),
            Way::AsksForTheFirstLook => self.asks_for_the_first_look(),
            Way::AsksBeforeTheEnd(end) => self.asks_before_the_end(end),
            Way::Alone(_) => self.first_look_is_over(),
            Way::Forward if self.is_first_look && !self.not_heard.is_empty() => {
                self.first_look_is_over()
            }
            Way::Forward => {
                self.is_first_look = false;
                self.needs(self.at.saturating_add(1))
            }
        }
    }
}

impl Search for LookUp {
    /// The place is at it. `None` if the files have neither the event nor a later one.
    type Found = Option<Found>;

    fn has_read(&mut self, place: &mut Place<'_>) -> Result<Wants<Self::Found>, FilesError> {
        if place.first().is_none() {
            return Ok(Wants::Block);
        }
        if self.last.is_none()
            && let Some(wants) = self.begins_with(place)
        {
            return Ok(wants);
        }
        self.not_heard.hears(self.at);
        let looks_alone =
            matches!(self.way, Way::Alone(_)) || self.is_first_look && !self.not_heard.is_empty();
        let met = if let Way::Alone(met) = &mut self.way {
            met
        } else {
            &mut self.met
        };
        let found = match place.look_in(&self.event, self.at, &mut self.last, met) {
            Ok(Some(found)) => found,
            // The first look needs no more of a file in which a number doesn't rise.
            Ok(None) if met.has_fallen && looks_alone => return Ok(self.first_look_is_over()),
            Ok(None) => return Ok(Wants::Block),
            Err(error) => return self.has_failed(error.into()),
        };
        place.needs_its_event();
        let matched = || place.event().and_then(|event| self.event.matched_by(event));
        // A probable match is none in the first look, if a file that hasn't answered can hold the event itself.
        let is_first_look = self.is_first_look && !self.not_heard.is_empty();
        let is_the_event = if let Way::Alone(met) = &self.way {
            !met.has_fallen && matched() == Some(Match::Exact)
        } else {
            !self.met.has_fallen
                && matched().is_some_and(|one| one == Match::Exact || !is_first_look)
        };
        if matches!(found, Found::Same) && is_the_event {
            return Ok(Wants::Nothing(Some(found)));
        }
        if looks_alone {
            return Ok(self.first_look_is_over());
        }
        Ok(self.ends(Some(found), Some(place)))
    }

    fn file_is_over(&mut self) -> Wants<Self::Found> {
        self.not_heard.hears(self.at);
        self.goes_on_behind_the_file()
    }

    /// It counts only on the way forward: if the search needs the file, it comes to it again.
    fn has_failed(&mut self, error: FilesError) -> Result<Wants<Self::Found>, FilesError> {
        let error = error.passed_over()?;
        self.not_heard.hears(self.at);
        if matches!(self.way, Way::Forward) {
            self.met.fault(self.at, error);
        }
        Ok(self.goes_on_behind_the_file())
    }

    fn is_not_heard(&mut self) -> Result<Option<Wants<Self::Found>>, FilesError> {
        self.not_heard.fails(self.at)?;
        Ok(Some(
            // The first look needs no more of a file in which a number doesn't rise. So this is the second one, and the file has its turn (step 3).
            if matches!(self.way, Way::Forward) && (!self.is_first_look || self.met.has_fallen) {
                self.is_first_look = false;
                self.needs(self.at)
            } else {
                self.goes_on_behind_the_file()
            },
        ))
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
