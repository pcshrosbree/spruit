//! A live read of a hub that leaves numbers out, removes events and does not always answer. Each item is judged as it comes, by what the hub has
//! done until then, and not by the reader's rules. So it sees an event that is gone without a sign, one that comes twice or never, and an item
//! that the hub gave no cause for. It does not see each question or reason that the rules forbid. `jump_tests.rs` has those one by one.

use std::collections::BTreeSet;
use std::time::Duration;

use proptest::collection::vec;
use proptest::prelude::*;
use tokio::runtime::Builder;
use tokio::time::{self, Instant};

use super::live_read_tests::{call, gets, read_of};
use super::stand_in::questions::range;
use super::stand_in::{HandsOver, StandIn};
use crate::live::hub_question::NoRange;
use crate::live::live_read::{LiveRead, LiveReadError};
use crate::live::steps::LiveStart;
use crate::partition::{Gap, GapReason, Item};

#[derive(Debug, Clone, Copy)]
enum Step {
    /// So many numbers are left out, and an event comes.
    Comes {
        left_out: i64,
    },
    /// The hub removes all of its events but the last so many.
    Removes {
        but: usize,
    },
    /// The program asks for so many items.
    Takes {
        most: usize,
    },
    /// The next question gets no useful answer.
    Spoils {
        how: usize,
    },
    Waits {
        milliseconds: u64,
    },
}

fn step() -> impl Strategy<Value = Step> {
    prop_oneof![
        4 => (0..3_i64).prop_map(|left_out| Step::Comes { left_out }),
        2 => (0..4_usize).prop_map(|but| Step::Removes { but }),
        3 => (1..5_usize).prop_map(|most| Step::Takes { most }),
        1 => (0..3_usize).prop_map(|how| Step::Spoils { how }),
        1 => (0..20_000_u64).prop_map(|milliseconds| Step::Waits { milliseconds }),
    ]
}

struct Run {
    hub: StandIn,
    read: LiveRead<StandIn>,
    /// The numbers of all events that the hub has ever had.
    had: BTreeSet<i64>,
    /// Those that it holds.
    held: BTreeSet<i64>,
    /// The last event that has come out, and how many have.
    last: Option<i64>,
    count: usize,
    /// The gap item that has come right before now.
    gap: Option<Gap>,
    /// So many useless answers the hub was told to give.
    spoilt: usize,
    delivery: Delivery,
    /// When the program first got to know that no answer helps, for the last delivery in which there was a useless answer.
    unproven_since: Option<Instant>,
}

/// What the hub has said since it gave messages for the last time.
#[derive(Default)]
struct Delivery {
    number: usize,
    /// So many answers of each kind had gone out before it.
    good_before: usize,
    useless_before: usize,
    is_unproven: bool,
}

impl Run {
    fn new(hands_over: HandsOver) -> Self {
        let hub = StandIn::new(hands_over, 3);
        let read = read_of(&hub, LiveStart::Earliest);
        Self {
            hub,
            read,
            had: BTreeSet::new(),
            held: BTreeSet::new(),
            last: None,
            count: 0,
            gap: None,
            spoilt: 0,
            delivery: Delivery::default(),
            unproven_since: None,
        }
    }

    /// So many useless answers have gone out.
    fn useless_answers(&self) -> usize {
        self.spoilt - self.hub.has_left_to_say()
    }

    /// One call. For each delivery, there is one good answer at most.
    fn calls(&mut self) -> Result<Option<Option<Result<Item, LiveReadError>>>, TestCaseError> {
        let useless = self.useless_answers();
        let good = self.hub.questions() - useless;
        let next = call(&mut self.read);
        // One call goes no further than to the next message that gives an item, so it fetches messages once at most.
        if self.hub.deliveries() > self.delivery.number {
            prop_assert_eq!(self.hub.deliveries(), self.delivery.number + 1);
            self.delivery = Delivery {
                number: self.hub.deliveries(),
                good_before: good,
                useless_before: useless,
                is_unproven: false,
            };
        }
        let good = self.hub.questions() - self.useless_answers();
        prop_assert!(good <= self.delivery.good_before + 1);
        Ok(next)
    }

    /// The program calls until it has so many items, or until it would wait.
    fn takes(&mut self, most: usize) -> Result<(), TestCaseError> {
        for _ in 0..most {
            match self.calls()? {
                None => {
                    prop_assert!(self.gap.is_none(), "an item without its event");
                    break;
                }
                Some(Some(Ok(Item::Events(events)))) => {
                    for event in events.events() {
                        self.is_given(event.sequence_number())?;
                    }
                }
                Some(Some(Ok(Item::Gap(gap)))) => {
                    prop_assert!(self.gap.is_none(), "two items for one jump");
                    self.is_told(gap.reason)?;
                    self.gap = Some(gap);
                }
                Some(_) => prop_assert!(false, "the read ended"),
            }
        }
        Ok(())
    }

    /// Judges the reason of a gap item at the moment when it comes.
    fn is_told(&mut self, reason: GapReason) -> Result<(), TestCaseError> {
        if reason == GapReason::LivePositionMissing {
            let holds_the_last = self.last.is_some_and(|last| self.held.contains(&last));
            prop_assert!(!holds_the_last, "the hub still holds the last event");
            return Ok(());
        }
        prop_assert_eq!(reason, GapReason::LiveContinuityUnproven);
        if self.useless_answers() == self.delivery.useless_before {
            // Nothing was asked for this delivery, since it is too soon after the last useless answer.
            let since = self.unproven_since.map(|since| since.elapsed());
            prop_assert!(since.is_some_and(|since| since < Duration::from_secs(30)));
        } else if !self.delivery.is_unproven {
            self.delivery.is_unproven = true;
            self.unproven_since = Some(Instant::now());
        }
        Ok(())
    }

    /// Judges the step to this event, with the gap item before it.
    fn is_given(&mut self, number: i64) -> Result<(), TestCaseError> {
        self.count += 1;
        let gap = self.gap.take();
        let Some(last) = self.last.replace(number) else {
            prop_assert!(gap.is_none());
            return Ok(());
        };
        prop_assert!(last < number);
        let is_missing = self.had.range(last + 1..number).next().is_some();
        let Some(gap) = gap else {
            prop_assert!(!is_missing, "events have gone without a sign");
            return Ok(());
        };
        prop_assert!(number > last + 1);
        let bounds = [gap.last_known, gap.next_found];
        let bounds = bounds.map(|event| event.map(|event| event.sequence_number));
        prop_assert_eq!(bounds, [Some(last), Some(number)]);
        Ok(())
    }

    async fn does(&mut self, step: Step) -> Result<(), TestCaseError> {
        match step {
            Step::Comes { left_out } => {
                let number = self.had.last().map_or(0, |last| last + 1) + left_out;
                gets(&self.hub, [number]);
                self.had.insert(number);
                self.held.insert(number);
            }
            Step::Removes { but } => {
                while self.held.len() > but {
                    let oldest = self.held.pop_first().unwrap();
                    self.hub.removes_up_to(oldest);
                }
            }
            Step::Takes { most } => self.takes(most)?,
            Step::Spoils { how } => {
                self.spoilt += 1;
                let answer = match how {
                    // An event in hand behind a jump has a greater number than any that has come out.
                    0 => range(0, self.last.unwrap_or(0)),
                    1 => Err(NoRange::TooBusy),
                    _ => Err(NoRange::RightRefused),
                };
                self.hub.is_told_to_say([answer]);
            }
            Step::Waits { milliseconds } => {
                time::advance(Duration::from_millis(milliseconds)).await;
            }
        }
        Ok(())
    }
}

async fn play(hands_over: HandsOver, steps: &[Step]) -> Result<(), TestCaseError> {
    let mut run = Run::new(hands_over);
    for step in steps {
        run.does(*step).await?;
    }
    // Whatever still waits for an answer gets it, or its item.
    for _ in 0..60 {
        run.takes(usize::MAX)?;
        time::advance(Duration::from_secs(1)).await;
    }
    // Each message that the hub has sent has come out once, and it has sent all that it holds.
    prop_assert_eq!(run.count, run.hub.sent());
    prop_assert!(
        run.held
            .last()
            .is_none_or(|newest| run.last == Some(*newest))
    );
    prop_assert_eq!(run.hub.questions_under_way(), 0);
    Ok(())
}

proptest! {
    #![proptest_config(ProptestConfig::with_cases(2_000))]

    #[test]
    fn no_event_goes_missing_without_a_sign(is_whole in any::<bool>(), steps in vec(step(), 0..60)) {
        let hands_over = if is_whole { HandsOver::All } else { HandsOver::One };
        let runtime = Builder::new_current_thread().enable_time().start_paused(true).build().unwrap();
        runtime.block_on(play(hands_over, &steps))?;
    }
}
