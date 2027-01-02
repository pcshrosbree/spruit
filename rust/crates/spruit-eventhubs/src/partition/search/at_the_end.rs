//! The end of the files: from the last file back, each one to its end.

use crate::event::position::EventPosition;
use crate::partition::by_steps::{Search, Wants, before};
use crate::partition::files_error::{FilesError, Group};
use crate::partition::resume::Reference;
use crate::partition::search::{LastInTheFiles, Place};

/// The fault that decides, with its file.
pub(in crate::partition) type Deciding = Option<(Group, usize, FilesError)>;

/// What a program can keep as the end of the files, if no fault decides.
pub(in crate::partition) enum TheEnd {
    Behind(Reference),
    /// No file holds one.
    NoEvent,
    /// Its time or its offset can't be used.
    Unusable,
}

/// Looks for the last file with an event that can be read, and for faults from there on. No file before that one is needed.
pub(in crate::partition) struct FaultsAtTheEnd {
    /// The file that is open, or was the last one.
    at: usize,
    has_events: bool,
    /// The last event of the last file with one, up to here. `None` if its time or its offset can't be used.
    last: Option<LastInTheFiles>,
    deciding: Option<Decides>,
}

/// What the end is not known for.
enum Decides {
    Fault(Group, usize, FilesError),
    /// A request for this file has failed.
    #[cfg_attr(
        not(feature = "storage"),
        allow(dead_code, reason = "only a file from storage needs a request")
    )]
    NotHeard(usize),
}

impl Decides {
    fn group(&self) -> Group {
        match self {
            Self::Fault(group, ..) => *group,
            Self::NotHeard(_) => Group::Refused,
        }
    }
}

impl FaultsAtTheEnd {
    /// For a list of so many files.
    pub(in crate::partition) fn begins(files: usize) -> (Self, Wants<Deciding>) {
        let mut search = Self {
            at: files,
            has_events: false,
            last: None,
            deciding: None,
        };
        let wants = search.file_is_over();
        (search, wants)
    }

    /// To be asked once the search is over.
    pub(in crate::partition) fn end(self) -> TheEnd {
        if !self.has_events {
            return TheEnd::NoEvent;
        }
        let last = self.last.and_then(LastInTheFiles::into_reference);
        last.map_or(TheEnd::Unusable, TheEnd::Behind)
    }

    /// Within a group, the first file of the list decides, and the search goes backwards.
    fn meets(&mut self, decides: Decides) -> Wants<Deciding> {
        if (self.deciding.as_ref()).is_none_or(|others| decides.group() <= others.group()) {
            self.deciding = Some(decides);
        }
        self.file_is_over()
    }
}

impl Search for FaultsAtTheEnd {
    type Found = Deciding;

    fn has_read(&mut self, place: &mut Place<'_>) -> Result<Wants<Deciding>, FilesError> {
        // Each block's last event takes the memory of the one before, as on the way to a number. Nobody knows yet which block is the last one.
        if let Some(event) = place.stored().events().last() {
            self.has_events = true;
            if EventPosition::of(event).is_ok() {
                LastInTheFiles::replaces(&mut self.last, event)?;
            } else {
                self.last = None;
            }
        }
        Ok(Wants::Block)
    }

    fn file_is_over(&mut self) -> Wants<Deciding> {
        let further = if self.has_events {
            None
        } else {
            before(&mut self.at)
        };
        further.unwrap_or_else(|| match self.deciding.take() {
            None => Wants::Nothing(None),
            Some(Decides::Fault(group, file, error)) => Wants::Nothing(Some((group, file, error))),
            Some(Decides::NotHeard(file)) => Wants::Failed(file),
        })
    }

    fn has_failed(&mut self, error: FilesError) -> Result<Wants<Deciding>, FilesError> {
        let error = error.passed_over()?;
        Ok(self.meets(Decides::Fault(error.group(), self.at, error)))
    }

    /// It asks for no file twice. An earlier one can still have a fault that goes before this.
    fn is_not_heard(&mut self) -> Result<Option<Wants<Deciding>>, FilesError> {
        Ok(Some(self.meets(Decides::NotHeard(self.at))))
    }
}
