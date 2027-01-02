//! The rules of a start at a sequence number, one answer and one event at a time.

use proptest::collection::btree_set;
use proptest::prelude::*;

use super::super::hub::Place;
use super::super::number_start::{Comes, NumberStart, SoughtStart, Unusable, Wanted};
use crate::Timestamp;
use crate::event::position::EventPosition;
use crate::partition::resume::Reference;
use crate::partition::{Gap, GapReason};
use crate::question::PartitionRange;

/// Each event has ten times its number as its time.
fn event(sequence_number: i64) -> EventPosition {
    EventPosition {
        sequence_number,
        enqueued_time: Timestamp::new(sequence_number.saturating_mul(10)),
    }
}

fn holds(oldest: i64, newest: i64) -> PartitionRange {
    PartitionRange::HadEvents {
        oldest,
        newest,
        offset: "o".to_owned(),
        enqueued_time: event(newest).enqueued_time,
    }
}

/// A start at this number, at a hub that has said this.
fn start(number: i64, range: PartitionRange) -> NumberStart {
    SoughtStart::at(Some(number)).unwrap().found(range).unwrap()
}

fn unavailable(requested: i64, next_found: Option<EventPosition>) -> Gap {
    Gap {
        reason: GapReason::StartUnavailable { requested },
        last_known: None,
        next_found,
    }
}

#[test]
fn a_number_that_no_event_can_have_is_no_start() {
    assert!(SoughtStart::at(i64::MAX.checked_add(1)).is_none());
    assert!(SoughtStart::at(Some(-1)).is_none());
    for number in [0, i64::MAX] {
        assert!(SoughtStart::at(Some(number)).is_some());
    }
}

/// A start at the newest event is one at the number behind it, and differs from that in nothing but its words.
#[test]
fn the_newest_event_gives_the_number_behind_it() {
    for (range, number) in [
        (holds(40, 44), 45),
        (holds(44, 44), 45),
        (holds(0, 0), 1),
        (holds(0, i64::MAX - 1), i64::MAX),
        (PartitionRange::NeverHadAnEvent, 0),
    ] {
        let newest = SoughtStart::newest().found(range.clone()).unwrap();
        assert_eq!(newest.wanted(), Wanted::Newest);
        let words =
            format!("{newest:?}").replace("wanted: Newest", &format!("wanted: Number({number})"));
        assert_eq!(words, format!("{:?}", start(number, range)));
    }
}

#[test]
fn behind_the_highest_number_there_is_no_start() {
    let range = PartitionRange::HadEvents {
        oldest: 0,
        newest: i64::MAX,
        offset: "o".to_owned(),
        enqueued_time: Timestamp::new(0),
    };
    assert!(SoughtStart::newest().found(range.clone()).is_none());
    assert!(
        SoughtStart::at(Some(i64::MAX))
            .unwrap()
            .found(range)
            .is_some()
    );
}

/// Also if the hub has removed the event. For one that lies ahead, it is opened at its newest.
#[test]
fn the_hub_is_opened_at_a_number_that_it_has_come_to() {
    for (number, place) in [
        (3, Place::AtNumber(3)),
        (42, Place::AtNumber(42)),
        (44, Place::AtNumber(44)),
        (45, Place::AtNumber(44)),
        (99, Place::AtNumber(44)),
    ] {
        assert_eq!(start(number, holds(40, 44)).place(), place);
    }
    let never = start(5, PartitionRange::NeverHadAnEvent);
    assert_eq!(never.place(), Place::Beginning);
}

#[test]
fn an_event_from_before_the_start_is_passed_over() {
    let mut ahead = start(47, holds(40, 44));
    for number in [43, 44, 45, 46] {
        assert_eq!(ahead.comes(event(number)), Comes::PassOver);
    }
    assert_eq!(ahead.comes(event(47)), Comes::First(None));
    assert_eq!(ahead.comes(event(48)), Comes::FirstOnceTheHubIsAsked);
}

#[test]
fn another_event_under_the_newest_number_is_another_history() {
    let mut ahead = start(47, holds(40, 44));
    let other = EventPosition {
        enqueued_time: Timestamp::new(441),
        ..event(44)
    };
    let newest = Reference {
        position: event(44),
        offset: "o".to_owned(),
    };
    assert_eq!(ahead.comes(other), Comes::AnotherHistory(newest));
    // At a start that the hub has come to, its newest event is one like any other.
    let mut start = start(44, holds(40, 44));
    assert_eq!(start.comes(other), Comes::First(None));
}

/// Behind a break, the hub gives them again.
#[test]
fn the_numbers_of_one_receiver_have_to_rise() {
    for again in [44, 45] {
        let mut ahead = start(47, holds(40, 44));
        assert_eq!(ahead.comes(event(45)), Comes::PassOver);
        assert_eq!(ahead.comes(event(again)), Comes::NotRising);
        ahead.is_opened();
        assert_eq!(ahead.comes(event(again)), Comes::PassOver);
    }
}

/// The hub has named less than before, so it is opened at its newest event from then.
#[test]
fn during_a_doubt_only_the_newest_event_or_a_later_one_leads_back() {
    let mut start = start(42, holds(40, 44));
    start.doubts(holds(40, 41));
    assert_eq!(start.place(), Place::AtNumber(44));
    let newest = Reference {
        position: event(44),
        offset: "o".to_owned(),
    };
    assert_eq!(start.comes(event(43)), Comes::AnotherHistory(newest));
    assert_eq!(start.comes(event(44)), Comes::BackToTheStart);
    assert_eq!(start.place(), Place::AtNumber(42));
}

#[test]
fn the_hub_is_asked_before_the_error_of_an_event_behind_the_number() {
    let mut start = start(42, holds(40, 44));
    for (number, follows) in [
        (41, Unusable::PassOver),
        (42, Unusable::Ends(None)),
        (43, Unusable::EndsOnceTheHubIsAsked),
    ] {
        assert_eq!(start.comes_unusable(number, None), follows);
    }
}

/// An event with the time of another one.
fn at(number: i64, time_of: i64) -> EventPosition {
    EventPosition {
        sequence_number: number,
        enqueued_time: event(time_of).enqueued_time,
    }
}

/// Than the newest one, which is 44.
fn another(found: EventPosition) -> Unusable {
    Unusable::AnotherHistory {
        known: Reference {
            position: event(44),
            offset: "o".to_owned(),
        },
        found,
    }
}

/// Only the newest event from before is compared, by its number and its time.
#[test]
fn an_unusable_event_from_before_the_start_is_passed_over() {
    let time = |number| Some(event(number).enqueued_time);
    for (number, its_time, follows) in [
        (43, None, Unusable::PassOver),
        (43, time(7), Unusable::PassOver),
        (44, time(44), Unusable::PassOver),
        (44, time(43), another(at(44, 43))),
        (44, None, Unusable::Ends(None)),
        (45, None, Unusable::PassOver),
        (47, None, Unusable::Ends(None)),
        (48, None, Unusable::EndsOnceTheHubIsAsked),
    ] {
        let mut ahead = start(47, holds(40, 44));
        assert_eq!(ahead.comes_unusable(number, its_time), follows, "{number}");
    }
}

/// Whether it can be used or not, and so do those around it.
#[test]
fn the_number_of_an_unusable_event_has_to_rise() {
    let mut ahead = start(47, holds(40, 44));
    assert_eq!(ahead.comes_unusable(45, None), Unusable::PassOver);
    assert_eq!(ahead.comes_unusable(45, None), Unusable::NotRising);
    assert_eq!(ahead.comes(event(45)), Comes::NotRising);
    assert_eq!(ahead.comes(event(46)), Comes::PassOver);
    assert_eq!(ahead.comes_unusable(46, None), Unusable::NotRising);
}

/// Under the number of the event that the look is for, another time shows another history. Under a lower one, nothing is compared.
#[test]
fn during_a_doubt_the_time_of_an_event_without_an_offset_counts() {
    for (number, its_time, follows) in [
        (44, 44, Unusable::Ends(None)),
        (44, 43, another(at(44, 43))),
        (43, 42, Unusable::Ends(None)),
        (45, 43, Unusable::BackToTheStart),
    ] {
        let mut start = start(42, holds(40, 44));
        start.doubts(holds(40, 41));
        let found = at(number, its_time);
        let came = start.comes_unusable(number, Some(found.enqueued_time));
        assert_eq!(came, follows, "{number}, {its_time}");
    }
}

/// The receiver began at the newest event from before, and not at the start.
#[test]
fn during_a_doubt_an_unusable_event_says_nothing_of_the_start() {
    for (asked_for, number, follows) in [
        (42, 43, Unusable::Ends(None)),
        (42, 44, Unusable::Ends(None)),
        (42, 45, Unusable::BackToTheStart),
        (44, 45, Unusable::EndsOnceTheHubIsAsked),
        (46, 45, Unusable::PassOver),
        (46, 47, Unusable::EndsOnceTheHubIsAsked),
    ] {
        let mut start = start(asked_for, holds(40, 44));
        start.doubts(holds(40, 41));
        assert_eq!(
            start.comes_unusable(number, None),
            follows,
            "{asked_for}, {number}"
        );
        let settled = number > 44;
        assert_eq!(start.is_looking().is_none(), settled);
    }
}

/// The receiver has gone past the number. So a hub whose oldest event has just that number no longer holds it by now.
#[test]
fn a_hub_that_has_removed_the_number_gives_a_gap_item() {
    for (oldest, is_removed) in [(40, false), (46, false), (47, true), (49, true)] {
        let mut start = start(47, holds(40, 44));
        start.hears(&holds(oldest, 50));
        let gap = start.gap(49, Some(event(49)));
        let expected = is_removed.then(|| unavailable(47, Some(event(49))));
        assert_eq!(gap, expected, "{oldest}");
    }
}

/// An answer that is older than one before it takes nothing back.
#[test]
fn the_greatest_oldest_number_counts() {
    let mut start = start(47, holds(40, 44));
    start.hears(&holds(49, 50));
    start.hears(&holds(41, 45));
    assert!(start.gap(49, Some(event(49))).is_some());
}

/// The oldest number is below the start in each answer. But one has named an event from the start on that didn't come.
#[test]
fn an_event_that_an_answer_has_named_was_there() {
    for (named, first, was_there) in [
        (46, 50, false),
        (47, 50, true),
        (49, 50, true),
        (50, 50, false),
        (51, 50, false),
    ] {
        let mut start = start(47, holds(40, named));
        start.hears(&holds(40, 60));
        let gap = start.gap(first, Some(event(first)));
        assert_eq!(gap.is_some(), was_there, "{named}");
    }
}

/// A later answer that names a higher number doesn't cover it up.
#[test]
fn the_least_number_that_was_named_counts() {
    let mut start = start(47, holds(40, 60));
    start.hears(&holds(40, 48));
    start.hears(&holds(40, 61));
    assert!(start.gap(50, Some(event(50))).is_some());
}

#[test]
fn without_a_usable_time_the_gap_item_names_no_next_event() {
    let start = start(38, holds(40, 41));
    assert_eq!(start.gap(40, None), Some(unavailable(38, None)));
}

#[test]
fn the_event_itself_has_nothing_before_it() {
    let start = start(40, holds(40, 41));
    assert_eq!(start.gap(40, Some(event(40))), None);
}

/// A hub that gets events and removes the oldest, step by step. It keeps its newest one.
struct Hub {
    all: Vec<i64>,
    got: usize,
    removed: usize,
}

impl Hub {
    fn goes_on(&mut self, (gets, removes): (usize, usize)) {
        self.got = (self.got + gets).min(self.all.len());
        self.removed = (self.removed + removes).min(self.got.saturating_sub(1));
    }

    fn held(&self) -> &[i64] {
        &self.all[self.removed..self.got]
    }

    fn says(&self) -> PartitionRange {
        match self.held() {
            [oldest, .., newest] => holds(*oldest, *newest),
            [only] => holds(*only, *only),
            [] => PartitionRange::NeverHadAnEvent,
        }
    }
}

proptest! {
    #![proptest_config(ProptestConfig::with_cases(20_000))]

    /// Whatever the hub does between its answer, its first event and its second answer.
    #[test]
    fn nothing_from_the_number_on_is_missing_without_a_sign(
        all in btree_set(0_i64..30, 1..20),
        number in 0_i64..30,
        steps in prop::array::uniform4((0_usize..8, 0_usize..8)),
    ) {
        let mut hub = Hub { all: all.into_iter().collect(), got: 0, removed: 0 };
        let [before, between, while_it_gives, after] = steps;
        hub.goes_on(before);
        let mut start = start(number, hub.says());
        hub.goes_on(between);
        let from = match start.place() {
            Place::Beginning => 0,
            Place::AtNumber(number) => number,
            Place::AtOffset(_) | Place::BehindTime(_) => panic!("this start is at a number"),
        };
        hub.goes_on(while_it_gives);
        let mut first = None;
        for given in hub.held().iter().filter(|&&given| given >= from) {
            match start.comes(event(*given)) {
                Comes::PassOver => prop_assert!(*given < number),
                Comes::AnotherHistory(_) | Comes::BackToTheStart | Comes::NotRising => {
                    prop_assert!(false, "the hub is the same, and nobody has doubted it");
                }
                Comes::First(gap) => {
                    prop_assert_eq!(gap, None);
                    first = Some(*given);
                    break;
                }
                Comes::FirstOnceTheHubIsAsked => {
                    first = Some(*given);
                    break;
                }
            }
        }
        // Without a first event, the read still waits.
        let Some(first) = first else {
            return Ok(());
        };
        hub.goes_on(after);
        start.hears(&hub.says());
        let is_missing = hub.all.iter().any(|&event| number <= event && event < first);
        let gap = start.gap(first, Some(event(first)));
        prop_assert!(!is_missing || gap.is_some());
        prop_assert!(first != number || gap.is_none());
    }
}
