//! What a read of files and hub does once its files have run out: it lists them again and reads what is new, and looks from time to time whether the hub has
//! their last event, to go on behind that (ITEM-12, ITEM-18, "A switch by choice").
//!
//! When each of these is due stands in `partition/behind_the_files.rs`, and which files are new in `partition/new_files.rs`. If the hub has been ahead for the silence
//! time of the files, and no file has come, `at_a_stall.rs` holds.

use std::time::Duration;

use tokio::time::Instant;

use super::from_a_checkpoint::AskedForTheNewest;
use super::{
    Asked, JoinedItem, JoinedRead, JoinedReadError, Last, ModeChange, Origin, Phase, WhyElsewhere,
    copy_of,
};
use crate::capture::limits::Limits;
use crate::live::hub::{EndingKind, HubPartition};
use crate::live::hub_question::HubQuestion;
use crate::live::jump_check::Heard;
use crate::live::live_read::{HubAtTheCheckpoint, LiveRead, LiveReadError};
use crate::live::reader::LiveError;
use crate::live::steps::LiveStart;
use crate::partition::behind_the_files::{Ahead, BehindTheFiles, Checked, Due, Reason, WaitTimes};
use crate::partition::fetched_files::{FetchedFiles, FilesNext, NoMoreFiles};
use crate::partition::file_source::{self, FileList, FileSource};
use crate::partition::files_error::FilesError;
use crate::partition::known_events::KnownEvent;
use crate::partition::listed_file::Unavailable;
use crate::partition::listed_read::Behind;
use crate::partition::new_files::{FileInTheList, KnownFiles, NoNewFiles};
use crate::partition::resume::Side;
use crate::partition::search::Start;
use crate::partition::stored_files::StoredFiles;
use crate::partition::which_error::first_of;
use crate::partition::{GapReason, Item};
use crate::storage::partition_files::{ListedEntry, NotFetched};

/// Where the read gets its files, the first ones and those that come later, and what it knows of those that are listed.
pub(crate) struct LaterFiles {
    source: Box<dyn FileSource>,
    /// Until the files are listed anew, those that the read begins with.
    known: KnownFiles<ListedEntry>,
    limits: Limits,
}

impl LaterFiles {
    /// `first` is the list of the files that the read begins with.
    pub(crate) fn new(source: Box<dyn FileSource>, first: FileList, limits: Limits) -> Self {
        Self {
            source,
            known: KnownFiles::of(first),
            limits,
        }
    }

    /// How many files the last list has.
    pub(crate) fn file_count(&self) -> usize {
        self.known.files().len()
    }

    /// A read of the files of the first list from this start.
    pub(super) fn read_from(&self, start: Start) -> Box<StoredFiles> {
        let source = self.source.as_ref();
        Box::new(StoredFiles::beside_a_hub(
            self.file_count(),
            start,
            self.limits,
            source,
        ))
    }

    /// One that still has to be searched for an event.
    pub(super) fn to_be_searched(&self) -> Box<StoredFiles> {
        Box::new(StoredFiles::not_begun(self.file_count(), self.limits))
    }

    /// One of the files of this list, which still has to be searched for an event.
    pub(super) fn search_of(&self, list: &KnownFiles<ListedEntry>) -> Box<StoredFiles> {
        Box::new(StoredFiles::not_begun(list.files().len(), self.limits))
    }

    /// The read goes on in the files of this list.
    pub(super) fn is_now(&mut self, list: KnownFiles<ListedEntry>) {
        self.known = list;
    }

    pub(super) fn source(&self) -> &dyn FileSource {
        self.source.as_ref()
    }

    /// Where the files of the last list come from, and that list.
    pub(super) fn listed(&self) -> (&dyn FileSource, &[FileInTheList<ListedEntry>]) {
        (self.source.as_ref(), self.known.files())
    }

    /// So many files have stayed out. The program is to be warned of them.
    #[cfg(test)]
    fn stay_out(&self) -> usize {
        self.known.stay_out()
    }
}

/// New files that are being read.
pub(super) struct NewFiles {
    files: FetchedFiles,
    /// Whether an event has come out of them.
    has_come: bool,
    /// The hub's first event had another epoch, in a switch that a gap item of these files has ended. It counts until they have brought an event: before that, they may still end the read.
    another_epoch: Option<LiveReadError>,
}

impl NewFiles {
    /// As [`FetchedFiles::are_there`].
    pub(super) async fn are_there(&mut self) {
        self.files.are_there().await;
    }

    /// As [`FetchedFiles::into_what_has_ended_it`].
    pub(super) fn into_what_has_ended_it(self, later: &LaterFiles) -> Option<NoMoreFiles> {
        let (source, list) = later.listed();
        self.files.into_what_has_ended_it(source, list)
    }
}

/// A listing that is under way.
pub(super) struct Listing {
    asked: file_source::Asked<FileList>,
    list: Option<Result<FileList, NotFetched>>,
}

impl Listing {
    pub(super) fn begins(files: &mut LaterFiles) -> Self {
        Self {
            asked: files.source.lists(),
            list: None,
        }
    }

    pub(super) fn has_ended(&self) -> bool {
        self.list.is_some()
    }

    /// What has come of it. `None` if it is still under way.
    pub(super) fn ends(self) -> Option<Result<FileList, NotFetched>> {
        self.list
    }

    pub(super) async fn is_there(&mut self) {
        if self.list.is_none() {
            self.list = Some(self.asked.as_mut().await);
        }
    }
}

/// The program waits, and nothing is under way. However the wait ends, its time counts.
pub(super) struct Waiting<'r> {
    rules: &'r mut BehindTheFiles,
    since: Instant,
}

impl<'r> Waiting<'r> {
    pub(super) fn begins(rules: &'r mut BehindTheFiles) -> Self {
        Self {
            rules,
            since: Instant::now(),
        }
    }

    pub(super) fn since(&self) -> Instant {
        self.since
    }

    /// Until something is due.
    pub(super) fn left(&self) -> Duration {
        match self.rules.due(self.since) {
            Due::Nothing(time) => time,
            Due::Listing | Due::Check | Due::Stalled(_) => Duration::ZERO,
        }
    }
}

impl Drop for Waiting<'_> {
    fn drop(&mut self) {
        self.rules.has_waited(self.since.elapsed());
    }
}

impl<P: HubPartition + HubQuestion + Clone> JoinedRead<P>
where
    P::Receiver: 'static,
{
    #[cfg(test)]
    pub(crate) fn files_that_stay_out(&self) -> usize {
        self.later.stay_out()
    }

    /// The files of the first list have run out. `file` is the place in that list of the one with this last event.
    pub(super) fn comes_to_the_end(&mut self, last: Last, file: Option<usize>, waits: WaitTimes) {
        let number = last.event.position.sequence_number;
        if let Some(file) = file.and_then(|file| self.later.known.file(file)) {
            let file = file.clone();
            if self.last_sequence_number == Some(number) {
                self.later.known.gave_an_event(file);
            } else {
                self.later.known.has_the_checkpoints_event(file);
            }
        }
        self.rules = BehindTheFiles::new(waits, self.stands_to(number));
        self.goes_on_behind(Box::new(last));
    }

    /// How the hub stands to the event with this number, by all that it has given and named.
    fn stands_to(&self, number: i64) -> Ahead {
        if self.known.has_found_one() {
            Ahead::HasLostTheLast
        } else if self.known.has_one_of_the_hub()
            || self.heard.has_named_more_than(number)
            || self.named_as_it_disagreed > Some(number)
        {
            Ahead::Known
        } else {
            Ahead::No
        }
    }

    /// Whatever is due next behind this event.
    pub(super) fn goes_on_behind(&mut self, last: Box<Last>) {
        self.heard
            .goes_on_behind(last.event.position.sequence_number);
        match self.rules.due(Instant::now()) {
            Due::Listing => self.lists_anew(last, None),
            Due::Check => {
                if let Some(hub) = self.opens_at(&last) {
                    self.phase = Phase::Switches { last, hub };
                }
            }
            Due::Nothing(_) => self.phase = Phase::StaysBehind { last },
            Due::Stalled(Reason::HubIsAhead) => self.is_forced(last),
            Due::Stalled(Reason::HubIsAway) => {
                if let Some(hub) = self.opens_at(&last) {
                    self.phase = Phase::NeedsTheHub { last, hub };
                }
            }
        }
    }

    /// Opens the hub at this event, to go on behind it. `None` if there is no memory for that. Then the read is over.
    pub(super) fn opens_at(&mut self, last: &Last) -> Option<Box<Asked<P>>> {
        let event = match copy_of(&last.event) {
            Ok(event) => event,
            Err(error) => {
                self.fails(error);
                return None;
            }
        };
        let side = Side::After {
            merge_time: last.merge_time,
        };
        Some(self.asks_for_the_first_event(LiveStart::Event { event, side }))
    }

    /// `hub` is a read of the hub that the program needs, and that stays open meanwhile.
    fn lists_anew(&mut self, last: Box<Last>, hub: Option<Box<Asked<P>>>) {
        self.rules.listing_begins();
        let listing = Box::new(Listing::begins(&mut self.later));
        self.phase = Phase::Lists { last, listing, hub };
    }

    pub(super) fn has_listed(
        &mut self,
        last: Box<Last>,
        listing: Listing,
        hub: Option<Box<Asked<P>>>,
    ) {
        let list = match listing.list {
            Some(Ok(list)) => list,
            Some(Err(error)) => return self.fails_beside(hub, JoinedReadError::Storage(error)),
            None => return self.lists_anew(last, hub),
        };
        let new = match self.later.known.new_ones(list) {
            Ok(new) => new,
            Err(NoNewFiles::HasChanged(file)) => {
                let name = self.later.source.name_of(&file);
                let error = FilesError::unavailable(Unavailable::Changed);
                let error = error.described(&name, self.last_sequence_number, None);
                return self.fails_beside(hub, error);
            }
            Err(NoNewFiles::NoMemory(error)) => {
                return self.fails_beside(hub, JoinedReadError::Storage(error.into()));
            }
        };
        if new.is_empty() {
            return self.nothing_has_come(last, hub);
        }
        let position = last.event.position;
        let behind = Behind {
            event: position,
            merge_time: last.merge_time,
            has_come_out: self.last_sequence_number == Some(position.sequence_number),
        };
        let files = FetchedFiles::behind(behind, new, self.later.limits);
        self.last_of_the_files = Some(*last);
        self.reads_new_files(
            Box::new(NewFiles {
                files,
                has_come: false,
                another_epoch: None,
            }),
            hub,
        );
    }

    /// The files end the read while one of the hub is open. A question of that one can have failed before, and the two errors have their order (decision 0200).
    fn fails_beside(&mut self, hub: Option<Box<Asked<P>>>, error: impl Into<JoinedReadError>) {
        let Some(mut hub) = hub else {
            return self.fails(error);
        };
        let question = hub.read.take_failed_question();
        let error = first_of(error.into(), question.map(Into::into));
        self.fails_at_the_hub(&mut hub.read, error);
    }

    /// The last list had no new file with an event.
    fn nothing_has_come(&mut self, last: Box<Last>, hub: Option<Box<Asked<P>>>) {
        self.rules.nothing_came(Instant::now());
        match hub {
            Some(hub) if hub.read.is_deciding() => {
                self.phase = Phase::Forces {
                    last,
                    hub,
                    listing: None,
                };
            }
            Some(mut hub) => {
                hub.since = None;
                self.phase = Phase::NeedsTheHub { last, hub };
            }
            None => self.goes_on_behind(last),
        }
    }

    /// The next step in the new files. The one before has been worked off.
    pub(super) fn reads_new_files(
        &mut self,
        mut files: Box<NewFiles>,
        mut hub: Option<Box<Asked<P>>>,
    ) {
        let (source, list) = self.later.listed();
        match files.files.next(source, list) {
            FilesNext::AfterAPart => self.phase = Phase::ReadsNewFiles { files, hub },
            FilesNext::Give(item) => {
                if let Some(hub) = &mut hub
                    && let Some(question) = hub.read.take_failed_question()
                {
                    return self.fails_at_a_new_file(&mut hub.read, question, *files, item);
                }
                // An item for a break between two files has an event of the next one behind it, so it ends a switch too.
                if let Some(mut hub) = hub.take_if(|hub| hub.read.is_deciding()) {
                    self.gives_up_the_switch(&hub.read);
                    files.another_epoch = hub.read.take_another_epoch();
                }
                if let Item::Events(_) = &item {
                    // The files can go on by themselves, so the receiver isn't needed any more.
                    hub = None;
                    files.another_epoch = None;
                    files.has_come = true;
                    let known = &mut self.later.known;
                    let file = files.files.last_event_in();
                    if let Some(file) = file.and_then(|file| known.file(file)).cloned() {
                        known.gave_an_event(file);
                    }
                }
                self.phase = Phase::ReadsNewFiles { files, hub };
                self.gives(Origin::Files, item);
            }
            FilesNext::Fail(why) => match files.another_epoch.take() {
                Some(sign) => self.fails(sign),
                None => self.fails_beside(hub, why),
            },
            FilesNext::End => {
                let Some(last) = self.last_of_the_files.take() else {
                    debug_assert!(false, "it was put there before the first step");
                    return;
                };
                let last = Box::new(last);
                if files.has_come {
                    let ahead = self.stands_to(last.event.position.sequence_number);
                    self.rules.events_came(ahead);
                    self.goes_on_behind(last);
                } else {
                    self.nothing_has_come(last, hub);
                }
            }
        }
    }

    /// The hub was asked because of the switch, and that failure ends the read although the files go on (decision 0187, point 2). An event of theirs stays away. An item
    /// that is due comes out, and if they hold a number that doesn't rise, that goes before the failure (decision 0200, points 1 and 5).
    fn fails_at_a_new_file(
        &mut self,
        hub: &mut LiveRead<P>,
        question: LiveReadError,
        files: NewFiles,
        item: Item,
    ) {
        let of_the_files = files.into_what_has_ended_it(&self.later);
        if let Item::Gap(_) = &item {
            self.gives(Origin::Files, item);
        }
        let error: JoinedReadError = first_of(question.into(), of_the_files.map(Into::into));
        self.fails_at_the_hub(hub, error.after(self.last_sequence_number));
    }

    /// The hub has given nothing in the answer time, neither this event nor a later one. It can have had later ones and have removed them, so it is asked.
    pub(super) fn has_checked_in_vain(&mut self, last: Box<Last>, hub: LiveRead<P>) {
        let is_away = hub.trouble().is_some();
        // The receiver closes.
        drop(hub);
        if is_away {
            return self.has_checked(last, Checked::OutOfReach);
        }
        self.asks_what_came_behind(last);
    }

    fn asks_what_came_behind(&mut self, last: Box<Last>) {
        // What a hub had said before it disagreed makes no answer of now an old one (decision 0192, point 3).
        let heard = if self.disagrees.is_some() {
            Heard::default()
        } else {
            self.heard
        };
        self.phase = Phase::AsksWhatCameBehind {
            question: Box::new(AskedForTheNewest::begins(
                &self.partition,
                last.event.position,
                &heard,
            )),
            last,
        };
    }

    /// Nothing in the stream says what came of a check that didn't pass.
    fn has_checked(&mut self, last: Box<Last>, outcome: Checked) {
        self.rules.check_ended(Instant::now(), outcome);
        self.goes_on_behind(last);
    }

    /// The hub holds back no event that it has named, by all its answers. If it hasn't named a later one, nothing is known to have come behind this event. An answer that
    /// names an earlier event, or another one under the same number, shows nothing either (decision 0166, points 4 and 7).
    fn by_its_answers(&self, last: &Last) -> Checked {
        match self.stands_to(last.event.position.sequence_number) {
            Ahead::No => Checked::NothingLater,
            Ahead::Known | Ahead::HasLostTheLast => Checked::NamedALaterEvent,
        }
    }

    pub(super) fn is_told_what_came_behind(
        &mut self,
        question: AskedForTheNewest,
        last: Box<Last>,
    ) {
        match question.says() {
            Ok((_, heard)) => self.hears(&heard),
            Err(error) => return self.fails(error),
        }
        let outcome = self.by_its_answers(&last);
        self.has_checked(last, outcome);
    }

    /// The hub was away for the whole silence of the files. It has given nothing for another answer time, and the read of it goes on.
    pub(super) fn still_needs_the_hub(&mut self, last: Box<Last>, hub: Box<Asked<P>>) {
        if hub.read.trouble().is_some() {
            // The files can go on meanwhile.
            self.lists_anew(last, Some(hub));
        } else {
            self.has_checked_in_vain(last, hub.read);
        }
    }

    /// The hub's answer to the question about the files' last event is there. If the read needs the hub, a failure of it ends the read, and otherwise only one that
    /// isn't the hub's.
    pub(super) fn joins(&mut self, last: Box<Last>, mut hub: LiveRead<P>, needs_it: bool) {
        let gap = match hub.ready() {
            Some(Ok(Item::Gap(gap))) => Some(*gap),
            Some(Ok(Item::Events(_)) | Err(_)) => {
                let error = hub.take_ready().and_then(Result::err);
                return self.has_failed_to_check(last, hub, error, needs_it);
            }
            None => None,
        };
        match gap.map(|gap| (gap.reason, gap)) {
            // The gap item for another offset is the first thing that the read of the hub gives, behind the mode change.
            None | Some((GapReason::PositionUnproven, _)) => {
                if self.ends_at_the_return(&mut hub) {
                    return;
                }
                // Before the first event, the stream has not gone anywhere yet (ITEM-13).
                if self.last_sequence_number.is_some() {
                    self.ready.push_back(Ok(JoinedItem::ModeChange(ModeChange {
                        reason: WhyElsewhere::CaughtUp,
                        reference: last.event.position.sequence_number,
                    })));
                }
                self.agrees_again(&mut hub);
                self.phase = Phase::InTheHub(Box::new(hub));
            }
            Some((GapReason::PositionMismatch, gap)) => {
                hub.take_ready();
                let events = match hub.take_ready() {
                    Some(Err(LiveReadError::PositionMismatch(events))) => events,
                    // The strategy has panicked, or memory has run out. The item still comes, but for another epoch, which says more.
                    Some(Err(error)) => {
                        if let Some(sign) = hub.take_another_epoch() {
                            return self.fails(sign);
                        }
                        if self.disagrees.is_none() {
                            self.ready.push_back(Ok(JoinedItem::Gap(gap)));
                        }
                        return self.fails(error);
                    }
                    Some(Ok(_)) | None => return self.fails(self.no_answer(None)),
                };
                // One item says so, for as long as the hub disagrees. Nothing of it is remembered meanwhile (ITEM-18, "A mismatch"), but that it has been ahead (decision 0192,
                // point 4).
                if self.disagrees.is_none() {
                    self.disagrees = Some(events);
                    self.ready.push_back(Ok(JoinedItem::Gap(gap)));
                }
                self.named_as_it_disagreed = (self.named_as_it_disagreed).max(self.known.highest());
                self.known.forgets_the_hub();
                // Only a later number shows that Capture may have stalled (decision 0062, point 4): one that the hub names now, or the highest one from before.
                self.asks_what_came_behind(last);
            }
            Some(_) => self.finds_a_later_event(last, hub, needs_it),
        }
    }

    /// The read of the hub has ended with this error.
    fn has_failed_to_check(
        &mut self,
        last: Box<Last>,
        mut hub: LiveRead<P>,
        error: Option<LiveReadError>,
        needs_it: bool,
    ) {
        let Some(error) = error else {
            return self.fails(self.no_answer(None));
        };
        if needs_it || !is_only_a_failed_check(&error) {
            return self.fails_at_the_hub(&mut hub, error);
        }
        // The read would go on behind this one. So it hides no failure that ends the read (decisions 0187, point 11, and 0200, point 2).
        match hub.take_what_gave_way() {
            Some(failure) => self.fails_at_the_hub(&mut hub, failure),
            None => self.has_checked(last, Checked::OutOfReach),
        }
    }

    /// The read ends while this read of the hub is in hand. If the hub's first event since the read left it has another epoch, that comes, whatever ends the read, also in a check that would have
    /// left the read in the files. A number that doesn't rise gives way in such a check, since a new read can meet it again. The other epoch it can't: it has none to compare with.
    pub(super) fn fails_at_the_hub(
        &mut self,
        hub: &mut LiveRead<P>,
        error: impl Into<JoinedReadError>,
    ) {
        match hub.take_another_epoch() {
            Some(sign) => self.fails(sign),
            None => self.fails(error),
        }
    }

    /// The read of the hub becomes the program's. If the hub's first event has another epoch than the one with which the read went to the files, the read is over, and this says so. What has
    /// ended the hub's read, or waits there, gives way.
    pub(super) fn ends_at_the_return(&mut self, hub: &mut LiveRead<P>) -> bool {
        let error = hub.take_another_epoch();
        let ends = error.is_some();
        if let Some(error) = error {
            self.fails(error);
        }
        ends
    }

    /// The read goes live at an event that both sources have. If they had disagreed, only what the hub says from here on counts (decision 0191, point 4).
    pub(super) fn agrees_again(&mut self, hub: &mut LiveRead<P>) {
        if self.disagrees.take().is_some() {
            hub.forgets_what_was_said();
        }
    }

    /// The hub lacks the last event of the files.
    fn finds_a_later_event(&mut self, last: Box<Last>, mut hub: LiveRead<P>, needs_it: bool) {
        let next = match hub.has_the_checkpoints_event() {
            HubAtTheCheckpoint::HasGonePast(next) => next,
            HubAtTheCheckpoint::HasIt | HubAtTheCheckpoint::Ends => {
                let error = hub.take_fault();
                return self.has_failed_to_check(last, hub, error, needs_it);
            }
        };
        if self.disagrees.is_some() {
            // It goes on disagreeing until a check finds the last event of the files. Until then the read remembers nothing of it, and only its newest number counts
            // (ITEM-18, "While it lasts").
            self.named_as_it_disagreed = self.named_as_it_disagreed.max(Some(next.number));
            return self.has_checked(last, Checked::NamedALaterEvent);
        }
        // Its number is enough to know that the hub is ahead.
        let known = (next.position).map_or(KnownEvent::Number(next.number), KnownEvent::Event);
        self.known.is_found(known);
        self.has_checked(last, Checked::FoundALaterEvent);
    }
}

/// Whether this is a failure of the hub that a check by choice may meet: the read goes on where it is, and looks again later (decision 0110, point 10). If the hub refuses
/// the place of the last event, there is nothing to wait for (ITEM-18).
fn is_only_a_failed_check(error: &LiveReadError) -> bool {
    match error {
        LiveReadError::NotOpened { ending, .. } | LiveReadError::Ended { ending, .. } => !matches!(
            ending.kind,
            EndingKind::PlaceRefused | EndingKind::OutOfMemory
        ),
        LiveReadError::GaveUp { .. } | LiveReadError::Message(LiveError::Event { .. }) => true,
        // The program's own strategy is broken, and the program would not hear of it otherwise (decision 0187, point 11).
        LiveReadError::StrategyPanicked(_)
        | LiveReadError::Message(LiveError::Memory(_))
        // A question ends the read of the hub only for a lack of memory.
        | LiveReadError::NotAsked { .. }
        | LiveReadError::PlaceRefused { .. }
        | LiveReadError::NotStarted { .. }
        // Only a start at an offset has these two.
        | LiveReadError::OffsetNotFound(_)
        | LiveReadError::NotReached { .. }
        | LiveReadError::PositionMismatch(_)
        | LiveReadError::MismatchWithoutOffset(_)
        | LiveReadError::HasGoneBack(_)
        | LiveReadError::NotTheSame { .. }
        // Only a read that the program has already ends with it.
        | LiveReadError::AnotherEpoch { .. } => false,
    }
}
