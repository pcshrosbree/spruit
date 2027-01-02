//! The switch after a stall of Capture (ITEM-12, `files-stalled`, decision 0187): the hub has been ahead for the silence time of the files, and no file has brought an
//! event. So the read goes live, also if the hub no longer has the last event of the files. But before it says that events are missing, it makes sure: the files are listed
//! once more, and if the hub brings nothing, a second receiver has to bring nothing too (`live/live_read/at_a_forced_switch.rs`).
//!
//! While the switch has no outcome, a new file with an event ends it, and the read goes on in the files.

use tokio::time::Instant;

use super::at_the_end::{Listing, NewFiles};
use super::{Asked, JoinedItem, JoinedRead, Last, ModeChange, Phase, WhyElsewhere, passes};
use crate::live::hub::HubPartition;
use crate::live::hub_question::HubQuestion;
use crate::live::live_read::{HubAtTheCheckpoint, LiveRead, LiveReadError};
use crate::partition::behind_the_files::BehindTheFiles;
use crate::partition::known_events::KnownEvent;
use crate::partition::which_error::first_of;
use crate::partition::{GapReason, Item};

/// What the hub has shown so far.
enum Shown {
    /// Nothing that settles the switch.
    Nothing,
    /// It has the last event of the files.
    HasIt,
    /// It has a later event and lacks that one, or two receivers have brought nothing although it has named a later one.
    LacksIt,
    /// The read of it has ended, or ends with what comes next.
    Ends,
}

impl<P: HubPartition + HubQuestion> Asked<P>
where
    P::Receiver: 'static,
{
    /// Comes back once something has changed: the hub has shown more, the listing that is under way has ended, or the next one is due.
    pub(super) async fn decides(
        &mut self,
        listing: &mut Option<Box<Listing>>,
        rules: &BehindTheFiles,
    ) {
        let hub = &mut self.read;
        let Some(listing) = listing else {
            let (since, length) = rules.next_listing(Instant::now());
            tokio::select! {
                // What the hub has given counts, however late the program looks.
                biased;
                () = hub.settles_the_switch() => {}
                () = passes(since, length) => {}
            }
            return;
        };
        let has_shown_enough = hub.has_met_its_first_event();
        tokio::select! {
            biased;
            // The last event of the files still counts, also if two receivers have brought nothing before.
            () = hub.meets_the_first_event(), if !has_shown_enough => {}
            () = listing.is_there() => {}
        }
    }
}

/// Waits for the file that is fetched. Until one has brought an event, the switch goes on beside that, and what its receiver brings counts. So this comes back too if the hub
/// has settled the switch.
pub(super) async fn are_there_beside<P: HubPartition + HubQuestion>(
    files: &mut NewFiles,
    hub: Option<&mut Asked<P>>,
) where
    P::Receiver: 'static,
{
    if let Some(hub) = hub.filter(|hub| hub.read.is_deciding()) {
        while !hub.read.has_met_its_first_event() {
            tokio::select! {
                // What the hub has given counts, however late the program looks.
                biased;
                () = hub.read.meets_the_first_event() => {}
                () = files.are_there() => return,
            }
        }
        if matches!(shown_by(&hub.read), Shown::HasIt | Shown::Ends) {
            return;
        }
    }
    files.are_there().await;
}

impl<P: HubPartition + HubQuestion + Clone> JoinedRead<P>
where
    P::Receiver: 'static,
{
    /// Whether the read waits for the hub, since Capture has stalled.
    #[cfg(test)]
    pub(crate) fn decides_a_switch(&self) -> bool {
        matches!(self.phase, Phase::Forces { .. })
    }

    /// Opens the hub at this event, to go live there.
    pub(super) fn is_forced(&mut self, last: Box<Last>) {
        if let Some(mut hub) = self.opens_at(&last) {
            hub.read.decides_a_switch();
            self.phase = Phase::Forces {
                last,
                hub,
                listing: None,
            };
        }
    }

    /// The next step in the new files, unless the hub has settled a switch before one of them has brought an event.
    pub(super) fn reads_beside_the_switch(
        &mut self,
        files: Box<NewFiles>,
        hub: Option<Box<Asked<P>>>,
    ) {
        let shown = match &hub {
            Some(hub) if hub.read.is_deciding() => shown_by(&hub.read),
            Some(_) | None => Shown::Nothing,
        };
        match (shown, hub, self.last_of_the_files.take()) {
            (Shown::HasIt, Some(hub), Some(last)) => self.goes_live(&last, hub.read),
            (Shown::Ends, Some(hub), _) => self.ends_at_the_hub(hub.read),
            (_, hub, last) => {
                self.last_of_the_files = last;
                self.reads_new_files(files, hub);
            }
        }
    }

    /// What follows from what the hub has shown and the files have brought (decision 0187, point 1).
    pub(super) fn decides_the_switch(
        &mut self,
        last: Box<Last>,
        mut hub: Box<Asked<P>>,
        listing: Option<Box<Listing>>,
    ) {
        let shown = shown_by(&hub.read);
        match shown {
            Shown::HasIt => return self.goes_live(&last, hub.read),
            // It has failed at a later event. If the files needn't be listed once more, the item for what is missing is due.
            Shown::Ends
                if hub.read.failed_behind_a_loss().is_some()
                    && !hub.read.has_waited()
                    && self.disagrees.is_none() =>
            {
                return self.goes_live(&last, hub.read);
            }
            Shown::Ends => return self.ends_at_the_hub(hub.read),
            Shown::LacksIt => {
                // It is about another history than the files', so nothing is known to be missing.
                if let Some(events) = self.disagrees.take() {
                    // A check has given the item already.
                    let error = LiveReadError::PositionMismatch(events);
                    let error = first_of(error, hub.read.take_failed_question());
                    return self.fails_at_the_hub(&mut hub.read, error);
                }
            }
            Shown::Nothing => {}
        }
        if let Some(listing) = listing {
            if listing.has_ended() {
                hub.read.files_are_listed();
                return self.has_listed(last, *listing, Some(hub));
            }
            self.phase = Phase::Forces {
                last,
                hub,
                listing: Some(listing),
            };
            return;
        }
        let is_due = if matches!(shown, Shown::LacksIt) {
            // The files can have by now what the hub has lost.
            if !hub.read.has_waited() {
                return self.goes_live(&last, hub.read);
            }
            true
        } else {
            let (since, length) = self.rules.next_listing(Instant::now());
            since.elapsed() >= length
        };
        let listing = is_due.then(|| {
            self.rules.listing_begins();
            Box::new(Listing::begins(&mut self.later))
        });
        self.phase = Phase::Forces { last, hub, listing };
    }

    /// The gap item, if one is due, comes out of the hub's read by itself.
    fn goes_live(&mut self, last: &Last, mut hub: LiveRead<P>) {
        if self.ends_at_the_return(&mut hub) {
            return;
        }
        hub.has_switched();
        self.agrees_again(&mut hub);
        // Before the first event, the stream has not gone anywhere yet (ITEM-13).
        if self.last_sequence_number.is_some() {
            self.ready.push_back(Ok(JoinedItem::ModeChange(ModeChange {
                reason: WhyElsewhere::FilesStalled,
                reference: last.event.position.sequence_number,
            })));
        }
        self.phase = Phase::InTheHub(Box::new(hub));
    }

    /// There is no mode change then.
    fn ends_at_the_hub(&mut self, mut hub: LiveRead<P>) {
        if self.ends_at_the_return(&mut hub) {
            return;
        }
        let has_said_so = self.disagrees.is_some();
        loop {
            match hub.take_ready() {
                // A check can have said already that the hub disagrees.
                Some(Ok(Item::Gap(gap)))
                    if gap.reason == GapReason::PositionMismatch && !has_said_so =>
                {
                    self.ready.push_back(Ok(JoinedItem::Gap(gap)));
                }
                Some(Ok(_)) => {}
                Some(Err(LiveReadError::PositionMismatch(events))) => {
                    // The error has the two events by which the hub was found to disagree (decision 0062, point 10).
                    let first = self.disagrees.take().unwrap_or(events);
                    return self.fails(LiveReadError::PositionMismatch(first));
                }
                Some(Err(error)) => return self.fails(error),
                None => return self.fails(self.no_answer(hub.trouble())),
            }
        }
    }

    /// A new file has brought an event before the switch had an outcome. The receiver closes, but the stream may not go past what the hub has told (decision 0187,
    /// point 6).
    pub(super) fn gives_up_the_switch(&mut self, hub: &LiveRead<P>) {
        if self.disagrees.is_some() {
            return;
        }
        if let HubAtTheCheckpoint::HasGonePast(next) = hub.has_the_checkpoints_event() {
            let known = next
                .position
                .map_or(KnownEvent::Number(next.number), KnownEvent::Event);
            self.known.is_brought(known);
        }
    }
}

fn shown_by<P: HubPartition + HubQuestion>(hub: &LiveRead<P>) -> Shown
where
    P::Receiver: 'static,
{
    if hub.both_were_silent() {
        return Shown::LacksIt;
    }
    if !hub.has_met_its_first_event() {
        return Shown::Nothing;
    }
    match hub.has_the_checkpoints_event() {
        HubAtTheCheckpoint::HasIt => Shown::HasIt,
        HubAtTheCheckpoint::HasGonePast(_) => Shown::LacksIt,
        HubAtTheCheckpoint::Ends => Shown::Ends,
    }
}
