//! A hub that removes events, and a link that stalls or breaks, at any moment. Whatever happens, no event may go missing without a sign, none may come
//! twice, and no two gap items may stand for the same loss.

use std::collections::BTreeSet;
use std::time::Duration;

use proptest::collection::vec;
use proptest::prelude::*;
use tokio::runtime::Builder;
use tokio::time::{self, Instant, timeout_at};

use super::live_read_tests::call;
use super::messages::{message, unreadable};
use super::stand_in::{HandsOver, StandIn};
use super::strategies::{at_once, silence};
use crate::event::position::EventPosition;
use crate::live::hub::EndingKind;
use crate::live::hub_tries::HubAccess;
use crate::live::live_read::LiveRead;
use crate::live::number_start::SoughtStart;
use crate::live::reader::event_of;
use crate::live::steps::LiveStart;
use crate::partition::resume::Side;
use crate::partition::{GapReason, Item};

const ANSWER_TIME: Duration = Duration::from_secs(10);
const SILENCE: Duration = Duration::from_secs(60);

#[derive(Debug, Clone, Copy)]
enum Step {
    /// So many numbers are left out, and an event comes.
    Comes {
        left_out: i64,
        is_readable: bool,
    },
    /// The hub removes its oldest events, all but so many.
    Goes {
        keeps: usize,
    },
    /// Nothing gets through any more on the open connection.
    Stalls,
    GoesOn,
    Breaks,
    /// The program waits for so many seconds.
    Waits(u64),
    /// It does something else for so many seconds.
    IsAway(u64),
}

fn step() -> impl Strategy<Value = Step> {
    prop_oneof![
        5 => (0..2_i64, prop::bool::weighted(0.8)).prop_map(|(left_out, is_readable)| Step::Comes { left_out, is_readable }),
        3 => (0..3_usize).prop_map(|keeps| Step::Goes { keeps }),
        2 => Just(Step::Stalls),
        1 => Just(Step::GoesOn),
        2 => Just(Step::Breaks),
        4 => prop_oneof![Just(0), 1..15_u64, Just(60), 60..90_u64].prop_map(Step::Waits),
        1 => (1..90_u64).prop_map(Step::IsAway),
    ]
}

/// What the program sees.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Seen {
    Event(i64),
    /// An item for an event that can't be read.
    Unreadable(i64),
    /// The numbers of the last event that the program has had, and of the next one.
    Loss(Option<i64>, Option<i64>),
}

/// Where the read begins.
#[derive(Debug, Clone, Copy)]
enum Begins {
    Earliest,
    /// Behind the event 0.
    Behind,
    /// At this number. The hub has had so many events by then, and no longer holds the first ones.
    AtNumber {
        number: i64,
        given: i64,
        gone: i64,
        /// The read asks for the newest event, and finds that number.
        is_newest: bool,
    },
}

fn begins() -> impl Strategy<Value = Begins> {
    prop_oneof![
        1 => Just(Begins::Earliest),
        1 => Just(Begins::Behind),
        2 => (0..8_i64, 0..6_i64, 0..6_i64).prop_map(|(number, given, gone)| Begins::AtNumber { number, given, gone: gone.min(given), is_newest: false }),
        2 => (0..6_i64, 0..6_i64).prop_map(|(given, gone)| Begins::AtNumber { number: given, given, gone: gone.min(given), is_newest: true }),
    ]
}

struct Stage {
    begins: Begins,
    hub: StandIn,
    read: LiveRead<StandIn>,
    seen: Vec<Seen>,
    /// All that the hub has ever had, but for what the program had before.
    given: BTreeSet<i64>,
    readable: BTreeSet<i64>,
    held: BTreeSet<i64>,
    number: i64,
}

impl Stage {
    fn new(hands_over: HandsOver, begins: Begins) -> Self {
        let hub = StandIn::new(hands_over, 3);
        let access = HubAccess {
            silence: silence(SILENCE),
            ..at_once()
        };
        let (given, gone) = match begins {
            Begins::Earliest => (0, 0),
            Begins::Behind => (1, 0),
            Begins::AtNumber { given, gone, .. } => (given, gone),
        };
        for number in 0..given {
            hub.gets(number, message(number));
        }
        hub.removes_up_to(gone - 1);
        let from = |start| LiveRead::new(hub.clone(), start, 10, ANSWER_TIME, access.clone());
        let read = match begins {
            Begins::Earliest => from(LiveStart::Earliest),
            Begins::Behind => from(LiveStart::Event {
                event: event_of(&message(0)).unwrap(),
                side: Side::After { merge_time: None },
            }),
            Begins::AtNumber {
                number, is_newest, ..
            } => {
                let start = if is_newest {
                    SoughtStart::newest()
                } else {
                    SoughtStart::at(Some(number)).unwrap()
                };
                LiveRead::at_a_number(hub.clone(), start, 10, ANSWER_TIME, access)
            }
        };
        Self {
            begins,
            read,
            hub,
            seen: Vec::new(),
            given: (0..given).collect(),
            readable: (0..given).collect(),
            held: (gone..given).collect(),
            number: given - 1,
        }
    }

    fn comes(&mut self, left_out: i64, is_readable: bool) {
        self.number += 1 + left_out;
        let make = if is_readable { message } else { unreadable };
        self.given.insert(self.number);
        if is_readable {
            self.readable.insert(self.number);
        }
        self.held.insert(self.number);
        self.hub.gets(self.number, make(self.number));
    }

    fn goes(&mut self, keeps: usize) {
        while self.held.len() > keeps {
            let gone = self.held.pop_first().unwrap();
            self.hub.removes_up_to(gone);
        }
    }

    async fn waits(&mut self, time: Duration) -> Result<(), TestCaseError> {
        let end = Instant::now() + time;
        loop {
            let next = match timeout_at(end, self.read.next()).await {
                Ok(next) => Some(next),
                Err(_) => call(&mut self.read),
            };
            match next {
                None => return Ok(()),
                Some(Some(Ok(Item::Events(events)))) => {
                    let numbers = events.events().map(|event| event.sequence_number());
                    self.seen.extend(numbers.map(Seen::Event));
                }
                Some(Some(Ok(Item::Gap(gap)))) => {
                    self.seen
                        .push(if let GapReason::EventUnreadable { event } = gap.reason {
                            Seen::Unreadable(event.sequence_number)
                        } else {
                            let is_first =
                                !(self.seen.iter()).any(|it| !matches!(it, Seen::Loss(..)));
                            prop_assert_eq!(
                                gap.reason,
                                match self.begins {
                                    Begins::AtNumber { number, .. } if is_first => {
                                        GapReason::StartUnavailable { requested: number }
                                    }
                                    Begins::Earliest | Begins::Behind | Begins::AtNumber { .. } =>
                                        GapReason::LivePositionMissing,
                                }
                            );
                            let number =
                                |event: Option<EventPosition>| event.map(|it| it.sequence_number);
                            Seen::Loss(number(gap.last_known), number(gap.next_found))
                        });
                }
                Some(end) => return Err(TestCaseError::fail(format!("it has ended: {end:?}"))),
            }
        }
    }

    /// Holds what has come against what the hub has had.
    fn compares(&self) -> Result<(), TestCaseError> {
        let mut last = match self.begins {
            Begins::Earliest => None,
            Begins::Behind => Some(0),
            Begins::AtNumber { number, .. } => Some(number - 1),
        };
        // The last one that could be read.
        let mut last_had = last.filter(|_| matches!(self.begins, Begins::Behind));
        let mut losses = 0;
        for (at, seen) in self.seen.iter().enumerate() {
            let (number, is_readable) = match *seen {
                Seen::Event(number) => (number, true),
                Seen::Unreadable(number) => (number, false),
                Seen::Loss(last_known, next_found) => {
                    prop_assert_eq!(last_known, last_had, "{:?}", self.seen);
                    let next = self.seen.get(at + 1).copied();
                    prop_assert!(
                        next_found.is_none_or(|found| {
                            [Seen::Event(found), Seen::Unreadable(found)]
                                .map(Some)
                                .contains(&next)
                        }),
                        "{:?}",
                        self.seen
                    );
                    losses += 1;
                    continue;
                }
            };
            prop_assert_eq!(is_readable, self.readable.contains(&number));
            prop_assert!(last.is_none_or(|last| last < number), "{:?}", self.seen);
            prop_assert!(self.given.contains(&number));
            let behind = last.map_or(0, |last| last + 1);
            let missing: Vec<_> = self.given.range(behind..number).collect();
            if last.is_none() {
                // No event was named by then, so none is known to be missing.
                prop_assert_eq!(losses, 0, "{:?}", self.seen);
            } else {
                prop_assert!(losses <= 1, "{:?}", self.seen);
                prop_assert!(
                    missing.is_empty() || losses == 1,
                    "{missing:?} before {number}: {:?}",
                    self.seen
                );
            }
            last = Some(number);
            if is_readable {
                last_had = last;
            }
            losses = 0;
        }
        Ok(())
    }
}

async fn plays(steps: &[Step], hands_over: HandsOver, begins: Begins) -> Result<(), TestCaseError> {
    let mut stage = Stage::new(hands_over, begins);
    if matches!(
        begins,
        Begins::AtNumber {
            is_newest: true,
            ..
        }
    ) {
        // The hub says which event is the newest one before it gets others.
        stage.waits(Duration::ZERO).await?;
    }
    for step in steps {
        match *step {
            Step::Comes {
                left_out,
                is_readable,
            } => stage.comes(left_out, is_readable),
            Step::Goes { keeps } => stage.goes(keeps),
            Step::Stalls => stage.hub.falls_silent(),
            Step::GoesOn => stage.hub.goes_on(),
            Step::Breaks => stage.hub.ends(EndingKind::ConnectionFailed, None),
            Step::Waits(seconds) => stage.waits(Duration::from_secs(seconds)).await?,
            Step::IsAway(seconds) => time::advance(Duration::from_secs(seconds)).await,
        }
    }
    // Whatever has stalled, one silence and one look bring the last event. It takes a second one if the first came to a receiver that stalled right behind a
    // break: the item stands for it by then.
    let before_the_start = match begins {
        Begins::AtNumber { number, .. } => (number - stage.number - 1).max(0),
        Begins::Earliest | Begins::Behind => 0,
    };
    for left_out in [before_the_start, 0] {
        stage.comes(left_out, true);
        stage.waits(SILENCE + 2 * ANSWER_TIME).await?;
    }
    prop_assert_eq!(stage.seen.last(), Some(&Seen::Event(stage.number)));
    stage.compares()
}

proptest! {
    #[test]
    fn no_event_goes_without_a_sign(steps in vec(step(), 1..40), one in any::<bool>(), begins in begins()) {
        let hands_over = if one { HandsOver::One } else { HandsOver::All };
        let runtime = Builder::new_current_thread().enable_time().start_paused(true).build().unwrap();
        runtime.block_on(plays(&steps, hands_over, begins))?;
    }
}
