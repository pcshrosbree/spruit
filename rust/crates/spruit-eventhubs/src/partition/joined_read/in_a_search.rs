//! What the read does while it looks for something in its files: where it begins in them, or what it has to know of them before it asks the hub or gives its first item.
//!
//! Each of these steps can have to wait for bytes of a file. Then nothing has happened yet, and the same step is done again once they are there.

use super::{JoinedRead, Phase};
use crate::live::hub::HubPartition;
use crate::live::hub_question::HubQuestion;
use crate::live::hub_start::SoughtHubStart;
use crate::live::live_read::{HubsWord, LiveRead, OtherEvent};
use crate::partition::Gap;
use crate::partition::resume::{Hiding, Reference, Resume, Side};
use crate::partition::stored_files::StoredFiles;

/// What the files are searched for.
pub(super) enum Aim<P: HubPartition> {
    /// Their first event, at a start at a number or at a time.
    FirstEvent {
        start: SoughtHubStart,
        /// They have said that they hold nothing below the number.
        is_before_them: bool,
    },
    /// The event of a checkpoint.
    Checkpoint(Resume),
    /// The event that the hub has given at an offset.
    HubsEvent { hub: LiveRead<P>, resume: Resume },
    /// They hold that one, and this is their next item. The gap item says that the offsets differ, and comes first.
    NextOfTheHubs {
        hub: LiveRead<P>,
        unproven: Option<Gap>,
    },
    /// The offset itself. The hub hasn't given its event.
    Offset {
        word: HubsWord,
        other: Option<OtherEvent>,
    },
    /// The next item from that event on.
    NextOfTheOffset {
        event: Reference,
        side: Side,
        other: Option<OtherEvent>,
    },
}

impl<P: HubPartition + HubQuestion + Clone> JoinedRead<P>
where
    P::Receiver: 'static,
{
    /// The step for this has to wait, and is done again then.
    pub(super) fn searches(&mut self, files: Box<StoredFiles>, aim: Aim<P>) {
        let aim = Box::new(aim);
        self.phase = Phase::SearchesTheFiles { files, aim };
    }

    /// What the step has waited for is there.
    pub(super) fn goes_on_searching(&mut self, files: Box<StoredFiles>, aim: Aim<P>) {
        match aim {
            Aim::FirstEvent {
                start,
                is_before_them,
            } => self.begins_at_a_number(files, start, is_before_them),
            Aim::Checkpoint(resume) => self.begins_at_a_checkpoint(files, resume),
            Aim::HubsEvent { hub, resume } => self.looks_for_the_hubs_event(files, hub, resume),
            Aim::NextOfTheHubs { hub, unproven } => {
                self.begins_where_the_hub_does(files, hub, unproven);
            }
            Aim::Offset { word, other } => self.looks_in_the_files(files, word, other),
            Aim::NextOfTheOffset { event, side, other } => {
                self.begins_at_the_offset(files, event, side, other);
            }
        }
    }

    /// The search has failed. The next item of the files is its error.
    pub(super) fn ends_in(&mut self, files: Box<StoredFiles>) {
        self.phase = Phase::InTheFiles(files);
    }

    /// The read can't do without this file, which can't be read.
    pub(super) fn ends_at(&mut self, mut files: Box<StoredFiles>, hiding: Hiding) {
        files.is_hidden(hiding);
        self.ends_in(files);
    }
}
