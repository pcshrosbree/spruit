//! What a live read does once the hub no longer has its last event: it looks for that one in the files, before it says that events may be missing (ITEM-18, "A lost place",
//! decisions 0057 and 0186).
//!
//! The files are listed anew and searched as at a checkpoint. Meanwhile the read of the hub stays open, with its gap item and its next event in hand, and gets nothing more.
//! What both sources show decides where the read goes on (`partition/way_back.rs`). If the look fails, the read stays live, as if the files had nothing.
//! Only a failure of the program's own strategy or a lack of memory ends it there with an error.
//!
//! The read goes to the files only if they hold the last event, and only if the hub's next event has the same epoch as that one. Otherwise the hub may have lost events and given others their
//! numbers. In every other case it stays live behind its gap item, and it ends at nothing that the files show.

mod its_wait;

use tokio::time::Instant;

use super::at_the_end::Listing;
use super::{
    JoinedItem, JoinedRead, JoinedReadError, Last, ModeChange, Origin, Phase, WhyElsewhere,
};
use crate::ReadError;
use crate::Timestamp;
use crate::capture::CaptureErrorKind;
use crate::event::position::EventPosition;
use crate::live::hub::HubPartition;
use crate::live::hub_question::HubQuestion;
use crate::live::jump_check::Heard;
use crate::live::live_read::{
    HubAtTheCheckpoint, LiveRead, LiveReadError, LostPlace, NextOfTheHub, WithEpoch,
};
use crate::partition::Item;
use crate::partition::fetched_files::{FilesNext, NoMoreFiles};
use crate::partition::files_error::FilesError;
use crate::partition::known_events::{KnownEvent, KnownEvents};
use crate::partition::new_files::KnownFiles;
use crate::partition::resume::{AtTheCheckpoint, EventBehind, Resume, Side, is_much_later};
use crate::partition::stored_files::{Looked, StoredFiles};
use crate::partition::way_back::{InTheFiles, InTheHub, Next, WayBack, way_back};
use crate::partition::which_error::{Rank, Ranked, first_of};
use crate::storage::partition_files::{ListedEntry, NotFetched};

/// A look that is under way.
pub(super) struct LookForItsPlace<P: HubPartition> {
    /// Its gap item and its next event are in hand.
    hub: LiveRead<P>,
    in_the_hub: Next,
    /// The last event, as a place to go on from.
    last: Resume,
    from_before: FromBefore,
    stage: Stage,
    /// Since when nothing that it has asked for has come. `None` until it waits for the first time.
    since: Option<Instant>,
}

/// What the read was before the hub went past the last event. In the files, the stream goes on from there.
struct FromBefore {
    known: KnownEvents,
    heard: Heard,
    /// The hub's next event. `None` if it has another epoch than the last one, or if one of the two has none.
    leaves_with: Option<WithEpoch>,
}

enum Stage {
    Lists(Listing),
    /// The files are searched for the last event.
    Searches(Search),
    /// They have it, or something that shows another history, and this is about what they give next.
    IsBehindIt(Search),
}

struct Search {
    list: KnownFiles<ListedEntry>,
    files: Box<StoredFiles>,
    /// What they have given behind the last event: gap items, and the first events, at most.
    given: Vec<Item>,
}

/// What a step of the look has come to.
enum Come {
    /// Bytes of a file have to come first.
    AfterAPart(Stage),
    Found(InTheFiles),
    /// They have the last event, and this behind it.
    HasIt(Option<Next>, Search),
    /// It can't tell whether the files have the last event, or what is behind it. They may have shown this one.
    Failed(Option<KnownEvent>),
    /// The read ends, whatever the hub has: memory has run out, or the program's own strategy has panicked.
    Ends(JoinedReadError),
}

impl<P: HubPartition + HubQuestion + Clone> JoinedRead<P>
where
    P::Receiver: 'static,
{
    /// The hub's read has its next item in hand. If that says that the hub has gone past the last event, the read looks for that one in the files first.
    pub(super) fn may_have_lost_its_place(&mut self) {
        let Phase::InTheHub(hub) = &mut self.phase else {
            return;
        };
        let lost = match hub.take_lost_place() {
            None => return,
            Some(Ok(lost)) => lost,
            Some(Err(lack)) => {
                let error = first_of(LiveReadError::from(lack), hub.take_what_waits());
                return self.fails(error);
            }
        };
        let HubAtTheCheckpoint::HasGonePast(next) = hub.has_the_checkpoints_event() else {
            // The strategy has failed at the hub's next event, or memory has run out. So the read ends before the look, and its item isn't due (decision 0200, point 6).
            // Any other end comes out as it is.
            if let Some(error) = hub.take_what_waits() {
                self.fails(error);
            }
            return;
        };
        let listing = Listing::begins(&mut self.later);
        if let Phase::InTheHub(hub) = std::mem::replace(&mut self.phase, Phase::Over) {
            self.phase = Phase::LooksForItsPlace(Box::new(LookForItsPlace {
                hub: *hub,
                in_the_hub: next.into(),
                from_before: FromBefore {
                    known: lost.known,
                    heard: lost.heard,
                    leaves_with: lost.epochs.to_leave_with(),
                },
                last: lost.into(),
                stage: Stage::Lists(listing),
                since: None,
            }));
        }
    }

    /// Something has come, or nothing for too long.
    pub(super) fn goes_on_looking(&mut self, has_come: bool, look: LookForItsPlace<P>) {
        let LookForItsPlace {
            mut hub,
            in_the_hub,
            last,
            from_before,
            stage,
            since,
        } = look;
        let come = if has_come {
            self.looks_on(stage, &last)
        } else {
            Come::Failed(None)
        };
        let remembers = match come {
            Come::AfterAPart(stage) => {
                self.phase = Phase::LooksForItsPlace(Box::new(LookForItsPlace {
                    hub,
                    in_the_hub,
                    last,
                    from_before,
                    stage,
                    since,
                }));
                return;
            }
            Come::Ends(error) => {
                // One from before the look can wait behind the hub's next event (decision 0200, point 1).
                let earlier = hub.take_what_waits().map(Into::into);
                return self.fails(first_of(error, earlier));
            }
            Come::Failed(seen) => seen,
            Come::Found(in_the_files) => {
                let way = self.decides(&last, in_the_hub, in_the_files);
                way.remembered(in_the_files.next())
            }
            Come::HasIt(next, search) => {
                let way = self.decides(&last, in_the_hub, InTheFiles::HaveIt { next });
                if way == WayBack::ToTheFiles
                    && let Some(leaves_with) = from_before.leaves_with
                {
                    // One from before the look waits behind the hub's next event, which doesn't come. So the read ends here, and its item isn't due (decision 0200, point 6).
                    if let Some(error) = hub.take_what_waits() {
                        return self.fails(error);
                    }
                    drop(hub);
                    return self.goes_to_the_files(
                        last,
                        in_the_hub,
                        &from_before,
                        leaves_with,
                        search,
                    );
                }
                way.remembered(next)
            }
        };
        // The gap item covers all that is in front of the hub's next event.
        let remembers = remembers.filter(|event| event.number() >= in_the_hub.number);
        self.stays_live(hub, remembers);
    }

    fn decides(&mut self, last: &Resume, in_the_hub: Next, in_the_files: InTheFiles) -> WayBack {
        let hubs = InTheHub {
            next: Some(in_the_hub),
            has_given: self.has_given_live,
        };
        let way = way_back(last.event.position, hubs, in_the_files);
        #[cfg(test)]
        {
            self.last_way_back = Some(way);
        }
        way
    }

    /// The files hold the last event, and the stream goes on behind it there. The hub's gap item doesn't come, since nothing is missing yet, and its next event is remembered.
    fn goes_to_the_files(
        &mut self,
        last: Resume,
        in_the_hub: Next,
        before: &FromBefore,
        leaves_with: WithEpoch,
        search: Search,
    ) {
        let number = last.event.position.sequence_number;
        self.left_with = Some(leaves_with);
        self.known = before.known;
        self.known.is_found(in_the_hub.event());
        self.named_as_it_disagreed = None;
        self.hears(&before.heard);
        self.later.is_now(search.list);
        self.last_known = Some(last.event.position);
        self.has_given_live = false;
        let merge_time = match last.side {
            Side::At => None,
            Side::After { merge_time } => merge_time,
        };
        self.last_of_the_files = Some(Last {
            event: last.event,
            merge_time,
        });
        // Before the first event, the stream has not gone anywhere yet (ITEM-13).
        if self.last_sequence_number.is_some() {
            self.ready.push_back(Ok(JoinedItem::ModeChange(ModeChange {
                reason: WhyElsewhere::LivePositionExpired,
                reference: number,
            })));
        }
        self.phase = Phase::InTheFiles(search.files);
        for item in search.given {
            self.gives(Origin::Files, item);
        }
    }

    /// Behind the gap item that the hub's read has in hand. The stream may not go past the event that the files have shown without a word.
    fn stays_live(&mut self, mut hub: LiveRead<P>, remembers: Option<KnownEvent>) {
        if let Some(event) = remembers {
            hub.has_seen_in_the_files(event);
        }
        self.phase = Phase::InTheHub(Box::new(hub));
    }

    /// Does all that the look can do without waiting.
    fn looks_on(&self, mut stage: Stage, last: &Resume) -> Come {
        if let Stage::Searches(search) | Stage::IsBehindIt(search) = &mut stage
            && let Some(error) = search.files.take_what_ends_a_look()
        {
            return Come::Ends(JoinedReadError::Storage(error));
        }
        match stage {
            Stage::Lists(listing) => match listing.ends() {
                None => Come::Failed(None),
                Some(Err(error)) => failed_request(error),
                Some(Ok(list)) => {
                    let list = KnownFiles::of(list);
                    let files = self.later.search_of(&list);
                    let given = Vec::new();
                    self.searches_for_the_last(Search { list, files, given }, last)
                }
            },
            Stage::Searches(search) => self.searches_for_the_last(search, last),
            Stage::IsBehindIt(search) => self.looks_behind_it(search, last),
        }
    }

    fn searches_for_the_last(&self, mut search: Search, last: &Resume) -> Come {
        let source = self.later.source();
        let files = &mut search.files;
        match files.looks_for_the_checkpoint(last, source, search.list.files()) {
            Looked::AfterAPart => Come::AfterAPart(Stage::Searches(search)),
            Looked::Ends => match files.next(source, search.list.files()) {
                FilesNext::Fail(why) => failed(why, last),
                FilesNext::AfterAPart | FilesNext::Give(_) | FilesNext::End => Come::Failed(None),
            },
            Looked::Found(AtTheCheckpoint::Settled) => self.looks_behind_it(search, last),
            Looked::Found(AtTheCheckpoint::WithoutIt { behind, hidden_by }) => {
                let is_certain =
                    hidden_by.is_none() || behind.as_ref().is_some_and(|behind| behind.follows);
                Come::Found(InTheFiles::LackIt {
                    next: behind.map(|behind| next_of(&behind)),
                    is_certain,
                })
            }
        }
    }

    /// The next thing that the files give says what they have: an event behind the last one, or the mismatch for another one.
    fn looks_behind_it(&self, mut search: Search, last: &Resume) -> Come {
        let source = self.later.source();
        loop {
            let next = match search.files.next(source, search.list.files()) {
                FilesNext::AfterAPart => {
                    // What comes behind an event that can't be used is no matter of the look.
                    return match search.files.unusable_event() {
                        Some((number, time)) => Come::Failed(Some(seen(number, time))),
                        None => Come::AfterAPart(Stage::IsBehindIt(search)),
                    };
                }
                FilesNext::Fail(why) => return failed(why, last),
                FilesNext::End => None,
                FilesNext::Give(item @ Item::Events(_)) => {
                    let first = item.events();
                    let first = first
                        .and_then(|events| events.events().next().map(|it| super::place_of(&it)));
                    search.given.push(item);
                    first
                }
                // What it is about comes next: the first event, or the error.
                FilesNext::Give(Item::Gap(gap)) => {
                    search.given.push(Item::Gap(gap));
                    continue;
                }
            };
            let next = next.map(|position| Next {
                number: position.sequence_number,
                position: Some(position),
                is_usable: true,
            });
            return Come::HasIt(next, search);
        }
    }
}

/// The files can't go on.
fn failed(why: NoMoreFiles, last: &Resume) -> Come {
    let error = match why {
        NoMoreFiles::Request(error) => return failed_request(error),
        NoMoreFiles::File(error) => error,
    };
    match error {
        FilesError::PositionMismatch(events) => {
            let (own, found) = (last.event.position, events.found.position);
            Come::Found(if found.sequence_number == own.sequence_number {
                InTheFiles::HaveAnotherOne {
                    is_much_later: is_much_later(found, own),
                }
            } else {
                InTheFiles::HaveBegunAgain
            })
        }
        FilesError::Read(ReadError::OutOfMemory) => Come::Ends(error.into()),
        // An event whose time or offset can't be used has been seen all the same.
        FilesError::Read(ReadError::Capture(ref fault))
            if matches!(
                fault.kind(),
                CaptureErrorKind::EnqueuedTimeUnusable | CaptureErrorKind::OffsetUnusable
            ) =>
        {
            let number = fault.sequence_number();
            Come::Failed(number.map(|number| seen(number, fault.enqueued_time())))
        }
        FilesError::Read(_) | FilesError::Unavailable(_) | FilesError::OffsetNotFound { .. } => {
            Come::Failed(None)
        }
    }
}

/// An event of the files that can't be used.
fn seen(sequence_number: i64, time: Option<Timestamp>) -> KnownEvent {
    time.map_or(KnownEvent::Number(sequence_number), |enqueued_time| {
        KnownEvent::Event(EventPosition {
            sequence_number,
            enqueued_time,
        })
    })
}

/// A request to storage has failed for good.
fn failed_request(error: NotFetched) -> Come {
    match error.rank() {
        Rank::Strategy | Rank::Memory => Come::Ends(JoinedReadError::Storage(error)),
        // Storage's answers are never a sign.
        Rank::Sign | Rank::Other => Come::Failed(None),
    }
}

fn next_of(behind: &EventBehind<'_>) -> Next {
    Next {
        number: behind.number,
        position: behind.position,
        is_usable: behind.event.is_some(),
    }
}

impl From<NextOfTheHub> for Next {
    fn from(next: NextOfTheHub) -> Self {
        Self {
            number: next.number,
            position: next.position,
            is_usable: next.is_usable,
        }
    }
}

impl From<LostPlace> for Resume {
    fn from(lost: LostPlace) -> Self {
        Self {
            event: lost.last,
            side: Side::After {
                merge_time: lost.merge_time,
            },
            past_unreadable: false,
        }
    }
}
