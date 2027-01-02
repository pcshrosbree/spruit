//! The start at a sequence number: from the last file back to one that begins early enough, and from there forward.
//!
//! If requests have failed on the way, a later file that answers after all can rule out what the search has met. So before it ends badly, it asks each of those once more
//! (decision 0134). In a read of files and hub, the hub has a say in the start unless the event with that number is found. So there, the search also asks them before it
//! ends with a later event (decision 0201).

use super::not_heard::NotHeard;
use crate::event::position::EventPosition;
use crate::partition::by_steps::{Search, Wants, before};
use crate::partition::files_error::FilesError;
#[cfg(feature = "storage")]
use crate::partition::search::LastInTheFiles;
use crate::partition::search::Place;

/// Whether an event with that number or a greater one is there. The place is at the first one then.
pub(in crate::partition) enum Due {
    Found {
        /// No file begins with that number or a lower one. So the start can be before the earliest event.
        is_before_all: bool,
    },
    NotYet,
}

#[derive(Debug, Clone, Copy)]
enum Way {
    Back,
    Forward,
    /// It would end badly, and asks the later files that haven't answered.
    AsksAgain(Bad),
}

/// What a search would end with that a later file can still change.
#[derive(Debug, Clone, Copy)]
enum Bad {
    /// The start can be before the earliest event. Or the hub would be asked for the start.
    Open,
    /// A file's fault, or that of the event with which the read would begin.
    Fault,
    /// The way forward needs this file, and it hasn't answered in its turn.
    NotHeard(usize),
}

pub(in crate::partition) struct AtNumber {
    number: i64,
    /// Another origin can hold the event too. So no gap item is due yet, and only the event with the number itself settles the start.
    is_beside_a_hub: bool,
    files: usize,
    /// The file that is open, or was the last one.
    at: usize,
    way: Way,
    /// The file where the way forward begins.
    from: usize,
    is_before_all: bool,
    /// The number of the event before, in this file.
    last: Option<i64>,
    not_heard: NotHeard,
    /// The last event that it has passed over on the way forward.
    #[cfg(feature = "storage")]
    pub(in crate::partition) passed: Option<LastInTheFiles>,
}

impl AtNumber {
    /// For a list of so many files.
    pub(in crate::partition) fn begins(number: i64, files: usize) -> (Self, Wants<Due>) {
        Self::begins_by(number, files, false)
    }

    /// The same for a read that asks the hub if the files don't hold the event with this number.
    #[cfg(feature = "storage")]
    pub(in crate::partition) fn begins_beside_a_hub(
        number: i64,
        files: usize,
    ) -> (Self, Wants<Due>) {
        Self::begins_by(number, files, true)
    }

    fn begins_by(number: i64, files: usize, is_beside_a_hub: bool) -> (Self, Wants<Due>) {
        let mut search = Self {
            number,
            is_beside_a_hub,
            files,
            at: files,
            way: Way::Back,
            from: 0,
            is_before_all: false,
            last: None,
            not_heard: NotHeard::default(),
            #[cfg(feature = "storage")]
            passed: None,
        };
        let wants = search.goes_back();
        (search, wants)
    }

    fn goes_back(&mut self) -> Wants<Due> {
        before(&mut self.at).unwrap_or_else(|| {
            self.is_before_all = true;
            self.goes_forward_from(0)
        })
    }

    fn goes_forward_from(&mut self, file: usize) -> Wants<Due> {
        self.begins_forward(file);
        self.needs(file)
    }

    /// Nothing that the search has met in other files counts.
    fn begins_forward(&mut self, file: usize) {
        self.way = Way::Forward;
        self.from = file;
        self.last = None;
        #[cfg(feature = "storage")]
        {
            self.passed = None;
        }
    }

    /// This is the next file on the way forward.
    fn needs(&mut self, file: usize) -> Wants<Due> {
        if file >= self.files {
            return Wants::Nothing(Due::NotYet);
        }
        self.at = file;
        self.last = None;
        if self.not_heard.asks_on_the_way_forward(file) {
            Wants::File(file)
        } else {
            self.would_end_with(Bad::NotHeard(file))
        }
    }

    fn would_end_with(&mut self, bad: Bad) -> Wants<Due> {
        self.way = Way::AsksAgain(bad);
        self.asks_the_next_one(bad)
    }

    /// Asks the next later file that hasn't answered and has its turn still.
    fn asks_the_next_one(&mut self, bad: Bad) -> Wants<Due> {
        self.last = None;
        if let Some(file) = self.not_heard.next_turn(self.at, None) {
            self.at = file;
            return Wants::File(file);
        }
        // None has changed it. A fault goes before those of later files. A gap item, or a question to the hub, needs an answer from each.
        match bad {
            Bad::NotHeard(file) => Wants::Failed(file),
            Bad::Open => (self.not_heard.first_needed(self.from, self.from, None))
                .map_or_else(|| self.goes_forward_from(self.from), Wants::Failed),
            // Its file has to be open again.
            Bad::Fault => self.goes_forward_from(self.from),
        }
    }

    /// The search has come to an event that is due.
    fn finds(&mut self, place: &Place<'_>) -> Wants<Due> {
        let is_before_all = self.is_before_all;
        let bad = self.badness_of(place);
        if let Some(bad) = bad
            && self.not_heard.has_a_turn_behind(self.at, None)
        {
            return self.would_end_with(bad);
        }
        match self.not_heard.first_needed(self.from, self.at, None) {
            Some(file) if matches!(bad, Some(Bad::Open)) => Wants::Failed(file),
            _ => Wants::Nothing(Due::Found { is_before_all }),
        }
    }

    /// Why the search can't end yet with the event at this place, if a later file hasn't answered.
    fn badness_of(&self, place: &Place<'_>) -> Option<Bad> {
        let event = place.event();
        let is_usable = event.is_some_and(|event| EventPosition::of(event).is_ok());
        let is_it = event.is_some_and(|event| event.sequence_number() == self.number);
        if self.is_beside_a_hub {
            // The hub has not been asked, so no gap item stands before the event's fault.
            return match (is_usable, is_it) {
                (false, _) => Some(Bad::Fault),
                (true, false) => Some(Bad::Open),
                (true, true) => None,
            };
        }
        if self.is_before_all {
            Some(Bad::Open)
        } else {
            (!is_usable).then_some(Bad::Fault)
        }
    }
}

impl Search for AtNumber {
    type Found = Due;

    fn has_read(&mut self, place: &mut Place<'_>) -> Result<Wants<Due>, FilesError> {
        let number = self.number;
        // Only the first event of a file says whether it is early enough.
        if self.last.is_none() {
            let Some(first) = place.first() else {
                return Ok(Wants::Block);
            };
            if first.sequence_number() <= number {
                // No earlier file counts. On the way forward, this is one that hadn't answered before.
                self.is_before_all = false;
                self.begins_forward(self.at);
            } else {
                match self.way {
                    Way::Back if self.at > 0 => return Ok(self.goes_back()),
                    Way::Back => {
                        self.is_before_all = true;
                        self.begins_forward(0);
                    }
                    Way::AsksAgain(bad) => {
                        self.not_heard.hears(self.at);
                        return Ok(self.asks_the_next_one(bad));
                    }
                    Way::Forward => {}
                }
            }
            self.not_heard.hears(self.at);
        }
        let due = place.first_due(&mut self.last, &|event| {
            Ok(event.sequence_number() >= number)
        });
        match due {
            Ok(Some(due)) => {
                place.go_to_event(due);
                Ok(self.finds(place))
            }
            Ok(None) => {
                #[cfg(feature = "storage")]
                if let Some(event) = place.stored().events().last() {
                    LastInTheFiles::replaces(&mut self.passed, event)?;
                }
                Ok(Wants::Block)
            }
            Err(error) => self.has_failed(error.into()),
        }
    }

    fn file_is_over(&mut self) -> Wants<Due> {
        self.not_heard.hears(self.at);
        match self.way {
            Way::Back => self.goes_back(),
            Way::Forward => self.needs(self.at.saturating_add(1)),
            Way::AsksAgain(bad) => self.asks_the_next_one(bad),
        }
    }

    /// On the way back, a fault doesn't count: if the file is needed, the search comes to it again.
    fn has_failed(&mut self, error: FilesError) -> Result<Wants<Due>, FilesError> {
        let error = error.passed_over()?;
        self.not_heard.hears(self.at);
        match self.way {
            Way::Back => Ok(self.goes_back()),
            Way::AsksAgain(bad) => Ok(self.asks_the_next_one(bad)),
            Way::Forward if self.not_heard.has_a_turn_behind(self.at, None) => {
                Ok(self.would_end_with(Bad::Fault))
            }
            Way::Forward => Err(error),
        }
    }

    fn is_not_heard(&mut self) -> Result<Option<Wants<Due>>, FilesError> {
        self.not_heard.fails(self.at)?;
        self.last = None;
        Ok(Some(match self.way {
            Way::Back => self.goes_back(),
            Way::Forward => self.needs(self.at),
            Way::AsksAgain(bad) => self.asks_the_next_one(bad),
        }))
    }
}
