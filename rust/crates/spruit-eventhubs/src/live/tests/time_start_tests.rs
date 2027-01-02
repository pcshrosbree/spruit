//! The rules of a start at a time, one answer and one event at a time.
//!
//! The read starts at 450, unless a test says otherwise. Each event has ten times its number as its time, but for those that a test gives another one. So 45
//! is of exactly that time. An encoded message has the time of `time_of`, which is later than all of these.

use std::time::{Duration, SystemTime};

use super::super::hub::Place;
use super::super::number_start::{Comes, Unusable};
use super::super::silence::Newest;
use super::super::time_start::{MetInTheFiles, TimeStart, first_millisecond};
use super::at_a_number_tests::without;
use super::messages::{message, message_with, time_of, unreadable, without_an_offset};
use crate::Timestamp;
use crate::event::position::EventPosition;
use crate::partition::known_events::{KnownEvent, PassedOver};
use crate::partition::resume::Reference;
use crate::partition::{Gap, GapReason};
use crate::question::PartitionRange;

const START: i64 = 450;
const NEVER: PartitionRange = PartitionRange::NeverHadAnEvent;

fn at(sequence_number: i64, time: i64) -> EventPosition {
    EventPosition {
        sequence_number,
        enqueued_time: Timestamp::new(time),
    }
}

fn event(number: i64) -> EventPosition {
    at(number, number * 10)
}

/// The hub's newest event has this time.
fn names(oldest: i64, newest: i64, time: i64) -> PartitionRange {
    PartitionRange::HadEvents {
        oldest,
        newest,
        offset: "o".to_owned(),
        enqueued_time: Timestamp::new(time),
    }
}

fn holds(oldest: i64, newest: i64) -> PartitionRange {
    names(oldest, newest, newest * 10)
}

fn start(time: i64, range: &PartitionRange) -> TimeStart {
    let mut start = TimeStart::found(Timestamp::new(time), range);
    start.is_opened();
    start
}

/// A start ahead: the newest event is 44, from before the time.
fn ahead() -> TimeStart {
    start(START, &holds(40, 44))
}

/// What follows from an event that can be used, with `o` as its offset.
fn comes(start: &mut TimeStart, event: EventPosition) -> Comes {
    start.comes(event, "o").unwrap()
}

fn without_offset(start: &mut TimeStart, event: EventPosition) -> Unusable {
    start.comes_unusable(event.sequence_number, Some(event.enqueued_time))
}

fn known(position: EventPosition) -> Reference {
    Reference {
        position,
        offset: "o".to_owned(),
    }
}

fn unavailable(requested: i64, next_found: Option<EventPosition>) -> Gap {
    Gap {
        reason: GapReason::StartUnavailable { requested },
        last_known: None,
        next_found,
    }
}

/// The number of the place, as the item names it for which nothing has to come.
fn place_of(mut start: TimeStart) -> i64 {
    match start.everything_has_gone() {
        Gap {
            reason: GapReason::StartUnavailable { requested },
            last_known: None,
            next_found: None,
        } => requested,
        other => panic!("{other:?}"),
    }
}

// The time of a program.

#[test]
fn a_finer_time_is_rounded_up_and_has_to_be_one_that_an_event_can_have() {
    const LAST: u64 = 253_402_300_799_999;
    for (milliseconds, nanoseconds, rounded) in [
        (5, 0, Some(5)),
        // Windows counts in steps of 100 nanoseconds.
        (5, 100, Some(6)),
        (LAST, 0, Some(253_402_300_799_999)),
        (LAST, 100, None),
    ] {
        let distance = Duration::from_millis(milliseconds) + Duration::from_nanos(nanoseconds);
        let time = SystemTime::UNIX_EPOCH.checked_add(distance).unwrap();
        assert_eq!(first_millisecond(time), rounded.map(Timestamp::new));
    }
}

/// Windows can't hold a time before the year 1601.
#[cfg(not(windows))]
#[test]
fn a_time_before_the_year_1_is_its_beginning() {
    for (before, first) in [
        (62_135_596_799_999, -62_135_596_799_999),
        (62_135_596_800_000, -62_135_596_800_000),
        (62_135_596_800_001, -62_135_596_800_000),
    ] {
        let distance = Duration::from_millis(before);
        let time = SystemTime::UNIX_EPOCH.checked_sub(distance).unwrap();
        assert_eq!(first_millisecond(time), Some(Timestamp::new(first)));
    }
}

// A read that has looked into the files.

/// The files hold `before`, and then `first` at the time or later.
fn beside(before: Option<EventPosition>, first: Option<i64>, range: &PartitionRange) -> TimeStart {
    let is_a_step_back =
        |last: &EventPosition| first.is_some_and(|first| last.sequence_number >= first);
    let files = MetInTheFiles {
        last: before.filter(|last| !is_a_step_back(last)).map(known),
        begins_with_a_step_back: before.as_ref().is_some_and(is_a_step_back),
        greatest: before,
        first,
    };
    let mut start = TimeStart::beside(files, Timestamp::new(START), range);
    start.is_opened();
    start
}

/// In front of the files' first event, the hub can hold some that they lack. So its newest event, from before the time, is no place to begin.
#[test]
fn beside_a_first_event_of_the_files_the_hub_is_opened_at_the_time() {
    let at_the_time = Place::BehindTime(Timestamp::new(START - 1));
    let newest_44 = holds(40, 44);
    assert_eq!(beside(None, Some(46), &newest_44).place(), at_the_time);
    let without_a_first = beside(Some(event(43)), None, &newest_44);
    assert_eq!(without_a_first.place(), Place::AtNumber(44));
}

#[test]
fn the_files_event_from_before_the_time_moves_the_place() {
    for (first, range, without) in [
        (None, holds(30, 60), 30),
        (Some(50), holds(30, 60), 30),
        (None, NEVER, 0),
    ] {
        assert_eq!(place_of(beside(Some(event(43)), first, &range)), 44);
        assert_eq!(place_of(beside(None, first, &range)), without);
    }
    // The hub's own one can be higher, or lower.
    for [files, hub] in [[41, 44], [44, 41]] {
        let start = beside(Some(event(files)), None, &holds(30, hub));
        assert_eq!(place_of(start), 45);
    }
}

/// The hub's clock went back: 59 is from before the time, and the files' first event is 57. What the hub held in front of that, 59 says nothing about.
#[test]
fn an_event_behind_the_files_first_one_does_not_move_the_place() {
    let first = at(57, START);
    let mut start = beside(None, Some(57), &names(55, 59, START - 1));
    assert_eq!(comes(&mut start, first), Comes::FirstOnceTheHubIsAsked);
    assert!(start.needs_the_hubs_word(57));
    // The hub had held 55 and 56, and holds them no longer.
    start.hears(&names(57, 59, START - 1));
    assert_eq!(start.gap(first), Some(unavailable(55, Some(first))));
    // The same for an event that the hub gives, and for one of the files themselves.
    let mut start = beside(None, Some(57), &holds(50, 70));
    assert_eq!(comes(&mut start, at(58, START - 1)), Comes::PassOver);
    assert_eq!(place_of(start), 50);
    let start = beside(Some(at(58, START - 1)), Some(57), &holds(50, 70));
    assert_eq!(place_of(start), 0);
}

/// And it shows no other history: 56 comes long after 59, as it seems, but 59 isn't in front of the files' first event.
#[test]
fn an_event_behind_the_files_first_one_contradicts_nothing() {
    let range = names(50, 59, START - 1);
    let mut start = beside(None, Some(57), &range);
    let late = at(56, START + 20_000);
    assert_eq!(comes(&mut start, late), Comes::FirstOnceTheHubIsAsked);
    // One of the files in front of it does.
    let range = names(40, 59, START - 1);
    let mut start = beside(Some(event(44)), Some(57), &range);
    let another = comes(&mut start, at(43, START + 20_000));
    assert_eq!(another, Comes::AnotherHistory(known(event(44))));
}

/// The files' first event is 57, and 59 is right in front of it. So the place is 0, whatever the hub's oldest number is, unless the hub has an event from before the time.
#[test]
fn behind_a_step_back_the_place_is_0_without_an_event_of_the_hubs() {
    let begins = |range: &PartitionRange| beside(Some(at(59, START - 1)), Some(57), range);
    for oldest in [0, 50, 57] {
        let mut start = begins(&holds(oldest, 60));
        // Also after a break.
        start.is_opened();
        assert_eq!(place_of(start), 0);
    }
    // An event 0 has nothing in front of it, so nobody is asked.
    let first = comes(&mut begins(&holds(0, 60)), at(0, START));
    assert_eq!(first, Comes::First(None));
    for of_the_hub in [41, 54] {
        let after = of_the_hub + 1;
        let named = begins(&names(40, of_the_hub, START - 1));
        assert_eq!(place_of(named), after);
        let mut given = begins(&holds(40, 60));
        let event = at(of_the_hub, START - 1);
        assert_eq!(comes(&mut given, event), Comes::PassOver);
        given.is_opened();
        assert_eq!(place_of(given), after);
    }
}

/// What the files hold says nothing of what the hub has. So a silence is judged by the hub's events alone. And one behind the files' first event counts there.
#[test]
fn a_silence_is_judged_by_what_the_hub_has_shown() {
    let start = beside(Some(event(44)), None, &holds(30, 41));
    assert_eq!(start.judges(&holds(30, 41)), Newest::Known);
    assert_eq!(start.judges(&holds(30, 40)), Newest::Unclear);
    assert_eq!(start.place(), Place::AtNumber(41));
    let start = beside(None, Some(57), &names(50, 59, START - 1));
    assert_eq!(start.judges(&names(50, 59, START - 1)), Newest::Known);
    assert_eq!(start.judges(&holds(50, 58)), Newest::Unclear);
}

/// Nobody but the read of files and hub can say which of the two comes out. So the event waits, also if it can't be used, and if nothing can be missing before it.
#[test]
fn an_event_that_is_not_in_front_of_the_files_first_one_waits() {
    // The hub has named 44, from before the time. So nothing can be missing in front of 45.
    for (number, first, waits) in [(45, 46, false), (45, 45, true), (46, 45, true)] {
        let begins = || beside(Some(event(43)), Some(first), &holds(40, 44));
        let event = at(number, START);
        let came = comes(&mut begins(), event);
        assert_eq!(came == Comes::FirstOnceTheHubIsAsked, waits, "{number}");
        let came = without_offset(&mut begins(), event);
        assert_eq!(came == Unusable::EndsOnceTheHubIsAsked, waits, "{number}");
    }
}

/// The hub holds nothing in front of the files' first event. That alone is no loss: its oldest events may have gone long ago.
#[test]
fn only_what_the_hub_still_had_is_missing_before_the_files_first_event() {
    let first = at(48, START);
    let begins = |before, oldest| beside(before, Some(48), &holds(oldest, 60));
    let mut start = begins(Some(event(44)), 50);
    assert_eq!(start.gap_by_the_files(first), None);
    // An answer that comes behind a later one.
    start.hears(&holds(46, 60));
    assert_eq!(
        start.gap_by_the_files(first),
        Some(unavailable(45, Some(first)))
    );
    // The hub has named the event right before it, from before the time.
    let mut start = beside(Some(event(44)), Some(48), &names(46, 47, START - 1));
    start.hears(&holds(50, 60));
    assert_eq!(start.gap_by_the_files(first), None);
    // The same. But it has named one of the read in front of it too, and holds it no longer.
    let mut start = beside(Some(event(44)), Some(50), &names(40, 49, START - 1));
    start.hears(&names(40, 46, START));
    start.hears(&holds(52, 60));
    let first = at(50, START);
    assert_eq!(
        start.gap_by_the_files(first),
        Some(unavailable(50, Some(first)))
    );
}

/// The files end with 43, so the first answer was too old. The place comes from a later one, and an answer that nobody looks into counts.
#[test]
fn the_last_answer_says_where_the_hub_is_opened() {
    let unopened = |range: &PartitionRange| {
        let files = MetInTheFiles {
            last: Some(known(event(43))),
            greatest: Some(event(43)),
            ..MetInTheFiles::default()
        };
        TimeStart::beside(files, Timestamp::new(START), range)
    };
    let mut start = unopened(&holds(30, 41));
    for (range, place) in [
        (holds(31, 44), Place::AtNumber(44)),
        (holds(31, 46), Place::BehindTime(Timestamp::new(START - 1))),
    ] {
        start.hears_unopened(&range);
        start.goes_by(&range);
        assert_eq!(start.place(), place);
    }
    // Another event under the number of the newest one.
    let mut start = unopened(&holds(30, 44));
    start.hears_unopened(&names(35, 44, 441));
    assert_eq!(start.oldest(), Some(35));
}

/// It belongs to the read if it lies behind the first event, whichever source has given it. Each source has one of its own.
#[test]
fn an_event_of_the_files_from_before_the_time_can_belong_to_the_read() {
    let of_the_files = at(46, START - 1);
    let begins = || beside(Some(of_the_files), None, &holds(30, 60));
    let alone = PassedOver {
        in_the_hub: None,
        in_the_files: Some(KnownEvent::Event(of_the_files)),
    };
    for (first, expected) in [
        (at(45, START), alone),
        (at(46, START), PassedOver::default()),
        (at(45, START + 9_999), alone),
        (at(45, START + 10_000), PassedOver::default()),
    ] {
        assert_eq!(begins().passed_over_behind(first), expected, "{first:?}");
    }
    for (number, counts) in [(43, false), (44, true), (46, true), (47, true)] {
        let mut start = begins();
        let of_the_hub = at(number, START - 1);
        assert_eq!(comes(&mut start, of_the_hub), Comes::PassOver);
        let expected = PassedOver {
            in_the_hub: counts.then_some(KnownEvent::Event(of_the_hub)),
            ..alone
        };
        assert_eq!(start.passed_over_behind(at(43, START)), expected);
    }
}

// Where the hub is opened, and the place.

/// The hub leaves out an event of exactly the time that it is asked for, and counts from 1970.
#[test]
fn the_first_answer_says_where_the_hub_is_opened() {
    let behind = |time| Place::BehindTime(Timestamp::new(time));
    for (time, range, place) in [
        (450, holds(40, 44), Place::AtNumber(44)),
        (441, holds(40, 44), Place::AtNumber(44)),
        (440, holds(40, 44), behind(439)),
        (10, holds(40, 44), behind(9)),
        (1, holds(40, 44), behind(0)),
        (0, holds(40, 44), Place::Beginning),
        (-1, holds(40, 44), Place::Beginning),
        (-62_135_596_800_000, holds(40, 44), Place::Beginning),
        (450, NEVER, Place::Beginning),
    ] {
        let mut start = start(time, &range);
        assert_eq!(start.place(), place, "{time} {range:?}");
        // Later answers don't move it, nor do events that are passed over.
        start.hears(&names(41, 46, 5));
        start.hears(&holds(41, 47));
        assert_eq!(start.place(), place, "{time} {range:?}");
    }
    let mut ahead = ahead();
    assert_eq!(comes(&mut ahead, at(46, 449)), Comes::PassOver);
    assert_eq!(ahead.place(), Place::AtNumber(44));
}

#[test]
fn without_an_event_before_the_time_the_first_answer_is_the_place() {
    assert_eq!(place_of(start(START, &NEVER)), 0);
    let mut later = start(400, &holds(40, 44));
    // The first answer alone.
    later.hears(&holds(42, 47));
    assert_eq!(place_of(later), 40);
}

#[test]
fn the_place_is_behind_the_greatest_number_from_before_the_time() {
    assert_eq!(place_of(ahead()), 45);

    let mut named = ahead();
    named.hears(&names(40, 48, 449));
    assert_eq!(place_of(named), 49);

    let mut passed = ahead();
    assert_eq!(comes(&mut passed, at(48, 449)), Comes::PassOver);
    assert_eq!(place_of(passed), 49);

    let mut without = ahead();
    assert_eq!(
        without_offset(&mut without, at(48, 449)),
        Unusable::PassOver
    );
    assert_eq!(place_of(without), 49);

    // One of the time itself doesn't move it, nor does a lower number.
    let mut others = ahead();
    others.hears(&names(40, 48, 450));
    others.hears(&names(40, 43, 430));
    assert_eq!(place_of(others), 45);
}

#[test]
fn behind_the_highest_number_there_is_no_other_place() {
    let mut last = ahead();
    last.hears(&names(40, i64::MAX, 449));
    assert_eq!(place_of(last), i64::MAX);
}

// The first event.

#[test]
fn an_event_of_exactly_the_time_is_part_of_the_read() {
    for (time, follows) in [
        (449, Comes::PassOver),
        (450, Comes::First(None)),
        (451, Comes::First(None)),
    ] {
        assert_eq!(comes(&mut ahead(), at(45, time)), follows, "{time}");
    }
}

#[test]
fn the_hub_is_asked_only_for_an_event_behind_the_place() {
    for (number, follows) in [
        (44, Comes::First(None)),
        (45, Comes::First(None)),
        (46, Comes::FirstOnceTheHubIsAsked),
    ] {
        // Without the event 44, so that its number is free.
        let mut start = start(START, &names(40, 43, 449));
        assert_eq!(comes(&mut start, at(44, 449)), Comes::PassOver);
        start.is_opened();
        // At 44 the clock has gone back. The number is the one of an event that was passed over, so take one below.
        let number = if number == 44 { 42 } else { number };
        assert_eq!(comes(&mut start, at(number, 460)), follows, "{number}");
    }
}

/// What the hub still holds in front of the first event is from before the time.
#[test]
fn the_oldest_number_is_held_against_the_first_event_and_not_against_the_place() {
    for (oldest, is_missing) in [
        (44, false),
        (45, false),
        (49, false),
        (50, true),
        (51, true),
    ] {
        let mut start = ahead();
        assert_eq!(comes(&mut start, event(50)), Comes::FirstOnceTheHubIsAsked);
        start.hears(&holds(oldest, 60));
        let item = is_missing.then(|| unavailable(45, Some(event(50))));
        assert_eq!(start.gap(event(50)), item, "{oldest}");
    }
}

/// Within one history the oldest number never falls, so a lower one is older.
#[test]
fn the_greatest_oldest_number_decides() {
    let mut start = ahead();
    start.hears(&holds(50, 50));
    comes(&mut start, event(50));
    start.hears(&holds(40, 50));
    assert_eq!(start.gap(event(50)), Some(unavailable(45, Some(event(50)))));
}

/// The hub had that event, and the receiver has gone past it.
#[test]
fn a_named_event_from_the_time_on_that_did_not_come_is_missing() {
    for (named, time, is_missing) in [
        (47, 470, true),
        (47, 450, true),
        (49, 490, true),
        // It is the first event itself.
        (50, 500, false),
        // It was from before the time.
        (47, 449, false),
    ] {
        let mut start = ahead();
        start.hears(&names(40, named, time));
        start.hears(&holds(40, 60));
        comes(&mut start, event(50));
        let item = is_missing.then(|| unavailable(45, Some(event(50))));
        assert_eq!(start.gap(event(50)), item, "{named} {time}");
    }
}

/// The hub's clock went back: 46 was of the time, and 50, which came later, from before it. So 51 has the number of the place, and nothing is asked.
#[test]
fn a_named_event_is_missing_also_at_the_place_itself() {
    let clock_went_back = || {
        let mut start = ahead();
        start.hears(&holds(40, 46));
        start.hears(&names(40, 50, 449));
        start
    };
    let item = unavailable(51, Some(event(51)));
    assert_eq!(
        comes(&mut clock_went_back(), event(51)),
        Comes::First(Some(item))
    );
    assert_eq!(
        without_offset(&mut clock_went_back(), event(51)),
        Unusable::Ends(Some(item))
    );
    // An item covers that already.
    let mut covered = clock_went_back();
    covered.everything_has_gone();
    assert_eq!(comes(&mut covered, event(51)), Comes::First(None));
}

#[test]
fn an_open_item_covers_the_first_event() {
    let mut start = ahead();
    start.everything_has_gone();
    start.hears(&holds(60, 60));
    assert_eq!(comes(&mut start, event(60)), Comes::First(None));
    assert_eq!(start.gap(event(60)), None);
}

/// The hub's clock may have gone back. Worked out anew, the place would lie behind the first event, and the item would be missing.
#[test]
fn once_the_first_event_is_there_no_answer_moves_the_place() {
    let mut usable = ahead();
    assert_eq!(comes(&mut usable, event(50)), Comes::FirstOnceTheHubIsAsked);
    let mut without = ahead();
    assert_eq!(
        without_offset(&mut without, event(50)),
        Unusable::EndsOnceTheHubIsAsked
    );
    for mut start in [usable, without] {
        start.hears(&names(50, 60, 449));
        assert_eq!(start.gap(event(50)), Some(unavailable(45, Some(event(50)))));
    }
}

// Another history.

fn another_than(position: EventPosition, found: EventPosition) -> Unusable {
    Unusable::AnotherHistory {
        known: known(position),
        found,
    }
}

/// The hub was opened at that event, so it has to be the same one, on whichever side of the time the other lies.
#[test]
fn another_event_under_the_number_of_the_first_answer_is_another_history() {
    for time in [439, 441, 449, 450, 9_999] {
        let mut start = ahead();
        let another = Comes::AnotherHistory(known(event(44)));
        assert_eq!(comes(&mut start, at(44, time)), another, "{time}");
        // Also without an offset.
        let mut start = ahead();
        assert_eq!(
            without_offset(&mut start, at(44, time)),
            another_than(event(44), at(44, time)),
            "{time}"
        );
    }
    // Also once the place has moved on and the hub is opened there again.
    let mut later = ahead();
    comes(&mut later, at(46, 449));
    later.is_opened();
    let another = Comes::AnotherHistory(known(event(44)));
    assert_eq!(comes(&mut later, at(44, 441)), another);

    // The event itself is passed over, also without an offset.
    assert_eq!(comes(&mut ahead(), event(44)), Comes::PassOver);
    assert_eq!(without_offset(&mut ahead(), event(44)), Unusable::PassOver);
    // If the newest event was of the time or later, it is one like any other.
    let mut start = start(430, &holds(43, 44));
    assert_eq!(
        comes(&mut start, at(44, 441)),
        Comes::FirstOnceTheHubIsAsked
    );
}

#[test]
fn without_an_offset_a_first_event_is_not_compared_with_one_of_the_files() {
    let last = at(46, 449);
    // The hub has other offsets in these tests.
    let of_the_files = Reference {
        position: last,
        offset: "f".to_owned(),
    };
    let begin = |newest| {
        let files = MetInTheFiles {
            last: Some(of_the_files.clone()),
            first: Some(50),
            ..MetInTheFiles::default()
        };
        TimeStart::beside(files, Timestamp::new(START), &names(40, newest, 449))
    };
    // The hub has named only 44. With its offset, the event 46 would show another history.
    let another = Comes::AnotherHistory(of_the_files.clone());
    assert_eq!(comes(&mut begin(44), at(46, 450)), another);
    assert_eq!(
        without_offset(&mut begin(44), at(46, 450)),
        Unusable::Ends(None)
    );
    // It has named 46 itself, and the error has the offset of that.
    let another = another_than(last, at(46, 450));
    assert_eq!(without_offset(&mut begin(46), at(46, 450)), another);
}

#[test]
fn a_first_event_under_the_number_of_one_from_before_the_time_is_another_history() {
    let begin = || {
        let mut start = ahead();
        comes(&mut start, at(46, 449));
        start.is_opened();
        start
    };
    let another = Comes::AnotherHistory(known(at(46, 449)));
    assert_eq!(comes(&mut begin(), at(46, 450)), another);
    let another = another_than(at(46, 449), at(46, 450));
    assert_eq!(without_offset(&mut begin(), at(46, 450)), another);
}

#[test]
fn a_first_event_with_a_lower_number_may_be_ten_seconds_later() {
    for (time, is_another) in [
        (450, false),
        (449 + 10_000, false),
        (449 + 10_001, true),
        (i64::MAX, true),
    ] {
        let begin = || start(START, &names(40, 46, 449));
        let first = at(45, time);
        let follows = if is_another {
            Comes::AnotherHistory(known(at(46, 449)))
        } else {
            Comes::First(None)
        };
        assert_eq!(comes(&mut begin(), first), follows, "{time}");
        assert_eq!(
            without_offset(&mut begin(), first),
            Unusable::Ends(None),
            "{time}"
        );
    }
}

/// By then, one history had removed the event. An answer from after the opening shows nothing: the hub can have removed it just after it gave it.
#[test]
fn a_first_event_below_what_had_gone_before_the_opening_is_another_history() {
    let begin = || start(START, &names(40, 46, 449));
    for (oldest, is_another) in [(45, false), (46, true)] {
        let mut start = begin();
        start.hears(&names(oldest, 46, 449));
        assert_eq!(comes(&mut start, at(45, 450)), Comes::First(None));

        let mut start = begin();
        start.hears(&names(oldest, 46, 449));
        start.is_opened();
        let follows = if is_another {
            Comes::AnotherHistory(known(at(46, 449)))
        } else {
            Comes::First(None)
        };
        assert_eq!(comes(&mut start, at(45, 450)), follows, "{oldest}");
    }
    // Without an event from before the time, the newest one stands in.
    let mut start = start(400, &holds(43, 44));
    let another = Comes::AnotherHistory(known(event(44)));
    assert_eq!(comes(&mut start, event(42)), another);
}

// Faults.

#[test]
fn the_numbers_of_one_receiver_have_to_rise() {
    for again in [45, 46] {
        let mut start = ahead();
        assert_eq!(comes(&mut start, at(46, 449)), Comes::PassOver);
        assert_eq!(comes(&mut start, at(again, 449)), Comes::NotRising);
        assert_eq!(
            without_offset(&mut start, at(again, 449)),
            Unusable::NotRising
        );
        start.is_opened();
        assert_eq!(comes(&mut start, at(again, 449)), Comes::PassOver);
    }
}

/// Nobody can say on which side of the time it lies. That goes before a number that doesn't rise.
#[test]
fn an_event_without_a_time_ends_the_read() {
    for number in [43, 44, 45, 50] {
        let mut start = ahead();
        comes(&mut start, at(44, 440));
        assert_eq!(
            start.comes_unusable(number, None),
            Unusable::Ends(None),
            "{number}"
        );
    }
}

/// An error that names it later has no offset for it.
#[test]
fn an_event_without_an_offset_is_kept_without_one() {
    let mut start = ahead();
    without_offset(&mut start, at(46, 449));
    start.is_opened();
    let before = Reference {
        position: at(46, 449),
        offset: String::new(),
    };
    assert_eq!(
        comes(&mut start, at(46, 450)),
        Comes::AnotherHistory(before)
    );
}

// A silence.

#[test]
fn what_an_answer_means_after_a_silence() {
    for (first, answer, meaning) in [
        // Less than what is known, or another event under its number.
        (holds(40, 44), holds(40, 43), Newest::Unclear),
        (holds(40, 44), NEVER, Newest::Unclear),
        (holds(40, 44), names(40, 44, 441), Newest::Unclear),
        (holds(40, 44), names(40, 44, 450), Newest::Unclear),
        // An event of the time or later.
        (holds(40, 44), holds(40, 45), Newest::Later),
        (NEVER, holds(0, 45), Newest::Later),
        // One from before it.
        (holds(40, 44), names(40, 46, 449), Newest::Known),
        (NEVER, names(0, 3, 449), Newest::Known),
        // Nothing new.
        (holds(40, 44), holds(44, 44), Newest::Known),
        (NEVER, NEVER, Newest::Known),
    ] {
        let mut start = start(START, &first);
        start.hears(&answer);
        assert_eq!(start.judges(&answer), meaning, "{first:?} {answer:?}");
    }
    // The first answer named it, and it has not come.
    let start = start(400, &holds(40, 44));
    assert_eq!(start.judges(&holds(40, 44)), Newest::Later);
}

/// Also one that an earlier answer named, on whichever side of the time.
#[test]
fn less_than_any_event_that_the_hub_has_named_is_unclear() {
    for time in [449, 480] {
        let mut start = ahead();
        start.hears(&names(40, 48, time));
        let less = holds(40, 47);
        start.hears(&less);
        assert_eq!(start.judges(&less), Newest::Unclear);
        start.doubts(less);
        assert_eq!(start.place(), Place::AtNumber(48), "{time}");
    }
}

/// Of two events with one number, the one that was there first is the known one.
#[test]
fn the_first_event_under_the_greatest_number_is_looked_for() {
    for [first, second] in [[449, 480], [480, 449]] {
        let mut start = ahead();
        start.hears(&names(40, 48, first));
        let other = names(40, 48, second);
        start.hears(&other);
        assert_eq!(start.judges(&other), Newest::Unclear);
        start.doubts(other);
        assert_eq!(comes(&mut start, at(48, first)), Comes::BackToTheStart);
    }
}

/// An answer has named 48, and a later one less.
fn doubting() -> TimeStart {
    let mut start = ahead();
    start.hears(&holds(40, 48));
    start.doubts(holds(40, 47));
    start.is_opened();
    start
}

#[test]
fn a_look_at_the_known_event_is_settled_by_what_comes() {
    let start = doubting();
    assert_eq!(start.place(), Place::AtNumber(48));
    assert_eq!(start.is_looking(), Some(Some(event(47))));

    for later in [event(48), event(49), at(49, 449)] {
        let mut start = doubting();
        assert_eq!(comes(&mut start, later), Comes::BackToTheStart);
        assert_eq!(start.is_looking(), None);
        assert_eq!(start.place(), Place::AtNumber(44));
        // It was let go and not passed over, so it doesn't move the place.
        assert_eq!(place_of(start), 45);
    }
    let known = known(event(48));
    let another = Comes::AnotherHistory(known.clone());
    assert_eq!(comes(&mut doubting(), at(48, 481)), another);
    let another = Comes::AnotherHistory(known.clone());
    assert_eq!(comes(&mut doubting(), event(47)), another);
    let refused = doubting().is_refused();
    assert_eq!(refused, Some((known, Some(self::known(event(47))))));
    assert_eq!(ahead().is_refused(), None);
}

/// The known event has no usable offset either, so the error couldn't name it whole. Then the new one's own fault ends the read.
#[test]
fn two_events_without_an_offset_are_not_compared() {
    let begin = || {
        let mut start = ahead();
        assert_eq!(without_offset(&mut start, at(46, 449)), Unusable::PassOver);
        start.is_opened();
        start
    };
    let another = at(46, 450);
    assert_eq!(without_offset(&mut begin(), another), Unusable::Ends(None));
    // In a look too.
    let mut start = begin();
    start.doubts(names(40, 45, 445));
    assert_eq!(start.place(), Place::AtNumber(46));
    assert_eq!(
        without_offset(&mut start, at(46, 448)),
        Unusable::Ends(None)
    );
}

/// A later answer that names less than that event is less than what is known. An event without a usable offset can't be looked for, so it isn't known.
#[test]
fn an_event_that_a_look_has_let_go_is_known() {
    let mut usable = doubting();
    comes(&mut usable, event(52));
    assert_eq!(usable.judges(&holds(40, 51)), Newest::Unclear);
    assert_eq!(usable.judges(&holds(40, 52)), Newest::Later);

    let mut without = doubting();
    let follows = without_offset(&mut without, event(52));
    assert_eq!(follows, Unusable::BackToTheStart);
    assert_eq!(without.judges(&holds(40, 47)), Newest::Unclear);
    assert_eq!(without.judges(&holds(40, 51)), Newest::Later);
}

/// It names another event under the number of the newest known one, and a look shows that the known one is still there. So nothing of the answer counts: neither its
/// event, nor its oldest number.
#[test]
fn an_answer_that_a_look_has_refuted_leaves_nothing_behind() {
    // The known event is from before the time, and the answer names one from the time on.
    let mut start = ahead();
    let disputed = names(40, 44, START);
    start.hears(&disputed);
    assert_eq!(start.judges(&disputed), Newest::Unclear);
    start.doubts(disputed);
    start.is_opened();
    assert_eq!(comes(&mut start, event(44)), Comes::PassOver);
    assert_eq!(comes(&mut start, event(45)), Comes::First(None));

    // The other way round.
    let mut start = self::start(START, &holds(40, 48));
    let disputed = names(47, 48, START - 1);
    start.hears(&disputed);
    assert_eq!(start.judges(&disputed), Newest::Unclear);
    start.doubts(disputed);
    start.is_opened();
    assert_eq!(comes(&mut start, event(48)), Comes::BackToTheStart);
    start.is_opened();
    assert_eq!(comes(&mut start, event(46)), Comes::FirstOnceTheHubIsAsked);
    assert_eq!(start.gap(event(46)), None);
}

/// The known event didn't come, so nobody can say which of the two was right. The answer counts then: the hub had an event from the time on under that number.
#[test]
fn an_answer_that_no_look_has_refuted_counts() {
    let disputing = || {
        let mut start = ahead();
        let disputed = names(40, 44, START);
        start.hears(&disputed);
        start.doubts(disputed);
        start.is_opened();
        start
    };
    let missing = Some(unavailable(45, Some(event(46))));

    let mut start = disputing();
    assert_eq!(comes(&mut start, event(46)), Comes::FirstOnceTheHubIsAsked);
    assert_eq!(start.gap(event(46)), missing);
    let mut start = disputing();
    let follows = without_offset(&mut start, event(46));
    assert_eq!(follows, Unusable::EndsOnceTheHubIsAsked);
    assert_eq!(start.gap(event(46)), missing);
    // The answer and an event were there at once. So nobody has judged the answer, and no look follows.
    let unjudged = || {
        let mut start = ahead();
        start.hears(&names(40, 44, START));
        start
    };
    let mut start = unjudged();
    assert_eq!(comes(&mut start, event(46)), Comes::FirstOnceTheHubIsAsked);
    assert_eq!(start.gap(event(46)), missing);
    let mut start = unjudged();
    let follows = without_offset(&mut start, event(46));
    assert_eq!(follows, Unusable::EndsOnceTheHubIsAsked);
    assert_eq!(start.gap(event(46)), missing);
}

/// The same if the known event is from the time on: the answer's own event moves the place if it is from before the time, and its oldest number counts.
#[test]
fn an_answer_beside_an_event_counts_as_a_whole() {
    let beside = |time| {
        let mut start = start(START, &holds(40, 48));
        start.hears(&names(47, 48, time));
        start
    };
    let mut start = beside(START - 1);
    assert_eq!(comes(&mut start, event(46)), Comes::First(None));
    assert_eq!(place_of(start), 49);
    let mut start = beside(START);
    assert_eq!(comes(&mut start, event(46)), Comes::FirstOnceTheHubIsAsked);
    let missing = unavailable(40, Some(event(46)));
    assert_eq!(start.gap(event(46)), Some(missing));
}

/// The first event is there, and the answer about it names the known event with another time. No look follows any more, so the answer counts at once.
#[test]
fn an_answer_about_the_first_event_counts_whatever_it_names() {
    let mut start = start(START, &holds(40, 48));
    assert_eq!(comes(&mut start, event(46)), Comes::FirstOnceTheHubIsAsked);
    start.hears(&names(47, 48, START));
    let missing = unavailable(40, Some(event(46)));
    assert_eq!(start.gap(event(46)), Some(missing));
}

/// It was there as the receiver ended. No look follows, so it counts. By then the hub had removed all up to 47, so a next receiver can't give 47.
#[test]
fn an_answer_beside_a_break_counts_for_the_next_receiver() {
    let mut start = start(START, &holds(0, 50));
    start.hears(&names(48, 50, START));
    start.is_opened();
    let another = Comes::AnotherHistory(known(event(50)));
    assert_eq!(comes(&mut start, event(47)), another);
}

/// All has gone, and an item says so. A look then brings nothing, which is no failed try. So nothing has refuted the answer, and it moves the place.
#[test]
fn a_look_in_vain_under_an_open_item_refutes_nothing() {
    let mut start = start(START, &holds(40, 48));
    start.everything_has_gone();
    let disputed = names(40, 48, START - 1);
    start.hears(&disputed);
    // clone: the same answer comes once more.
    start.doubts(disputed.clone());
    start.is_opened();
    start.doubts_no_more();
    assert_eq!(start.is_looking(), None);
    // The event that was known first stays the known one. So the same answer brings a look again.
    assert_eq!(start.judges(&disputed), Newest::Unclear);
    assert_eq!(comes(&mut start, event(50)), Comes::First(None));
    assert_eq!(place_of(start), 49);
}

/// A look has got 47, from the time on, and let it go. The hub removes it before the start is opened again, and then gives 48 from before the time, since its clock
/// went back. So 49 has the number of the place, but the reader knows that 47 is missing.
#[test]
fn an_event_from_the_time_on_that_a_look_has_let_go_is_missing_if_it_does_not_come() {
    let has_settled = || {
        let mut start = ahead();
        assert_eq!(comes(&mut start, at(46, START - 1)), Comes::PassOver);
        start.doubts(holds(40, 45));
        start.is_opened();
        start
    };
    let goes_on = |mut start: TimeStart| {
        start.is_opened();
        assert_eq!(comes(&mut start, at(48, START - 1)), Comes::PassOver);
        comes(&mut start, event(49))
    };
    let missing = Comes::First(Some(unavailable(49, Some(event(49)))));

    let mut start = has_settled();
    assert_eq!(comes(&mut start, event(47)), Comes::BackToTheStart);
    assert_eq!(goes_on(start), missing);
    let mut start = has_settled();
    let follows = without_offset(&mut start, event(47));
    assert_eq!(follows, Unusable::BackToTheStart);
    assert_eq!(goes_on(start), missing);
    // Nobody can tell whether one without a usable time belongs to the read.
    let mut start = has_settled();
    assert_eq!(start.comes_unusable(47, None), Unusable::BackToTheStart);
    assert_eq!(goes_on(start), missing);
    let without_a_time = without(b"x-opt-enqueued-time", 47);
    for behind in [
        message(47),
        unreadable(47),
        without_an_offset(47),
        without_a_time,
    ] {
        let mut start = has_settled();
        let settles = comes(&mut start, at(46, START - 1));
        assert_eq!(settles, Comes::BackToTheStart);
        start.lets_go(&behind).unwrap();
        assert_eq!(goes_on(start), missing);
    }

    // It comes again, or it was from before the time.
    let mut start = has_settled();
    assert_eq!(comes(&mut start, event(47)), Comes::BackToTheStart);
    start.is_opened();
    assert_eq!(comes(&mut start, event(47)), Comes::First(None));
    let mut start = has_settled();
    let before = at(47, START - 1);
    assert_eq!(comes(&mut start, before), Comes::BackToTheStart);
    // Its number doesn't rise, so it is none of a sound delivery.
    let earlier = without(b"x-opt-enqueued-time", 47);
    start.lets_go(&earlier).unwrap();
    assert_eq!(goes_on(start), Comes::First(None));
}

/// No number lies behind it, so the place can't move on. The event is from before the time all the same.
#[test]
fn an_event_from_before_the_time_with_the_greatest_number_is_none_of_the_read() {
    let newest = names(40, i64::MAX, START - 1);
    let mut start = start(START, &newest);
    start.hears(&newest);
    assert_eq!(start.judges(&newest), Newest::Known);
}

/// The rest of the delivery with which a look was settled. The greatest of them that can be used counts, wherever it stands and whether or not it can be read.
#[test]
fn the_greatest_usable_event_of_a_let_go_delivery_is_known() {
    let later = time_of(52);
    for (rest, known, time) in [
        (vec![message(52)], 52, later),
        (vec![message(51), unreadable(52)], 52, later),
        (vec![message(52), without_an_offset(53)], 52, later),
        (vec![without_an_offset(53), message(52)], 52, later),
        // Its number doesn't rise. That ends no read here, since nothing of the delivery comes out.
        (vec![message(52), message(50)], 52, later),
        (vec![without_an_offset(53)], 49, 490),
        // One from before the time.
        (vec![message_with(52, START - 1, "52")], 52, START - 1),
    ] {
        let mut start = doubting();
        assert_eq!(comes(&mut start, event(49)), Comes::BackToTheStart);
        for message in rest {
            start.lets_go(&message).unwrap();
        }
        // The times are right, so only the number tells which one is known.
        let one_less = names(40, known - 1, time_of(known - 1));
        assert_eq!(start.judges(&one_less), Newest::Unclear);
        assert_ne!(start.judges(&names(40, known, time)), Newest::Unclear);
        // The place of the start stays.
        assert_eq!(start.place(), Place::AtNumber(44));
        assert_eq!(place_of(start), 45);
    }
}

/// A higher number counts as a later event, whatever can't be used. That goes before an event without a time.
#[test]
fn an_event_that_cannot_be_used_settles_a_look_only_if_it_is_a_later_one() {
    let time = |number: i64| Some(Timestamp::new(number * 10));
    for (number, time, follows) in [
        (47, time(47), Unusable::Ends(None)),
        (48, time(48), Unusable::Ends(None)),
        (48, time(47), another_than(event(48), at(48, 470))),
        (48, None, Unusable::Ends(None)),
        (49, time(49), Unusable::BackToTheStart),
        (49, None, Unusable::BackToTheStart),
    ] {
        let mut start = doubting();
        assert_eq!(start.comes_unusable(number, time), follows, "{number}");
    }
}

/// The look and the read begin at the same event. So what the receiver of the look gives needn't be given again.
#[test]
fn the_receiver_of_a_look_is_kept_where_the_read_begins() {
    let doubting = || {
        let mut start = ahead();
        start.doubts(holds(40, 43));
        start.is_opened();
        start
    };
    let mut start = doubting();
    assert_eq!(comes(&mut start, event(44)), Comes::PassOver);
    assert_eq!(start.is_looking(), None);
    assert_eq!(comes(&mut start, event(45)), Comes::First(None));

    assert_eq!(
        comes(&mut doubting(), event(46)),
        Comes::FirstOnceTheHubIsAsked
    );
    assert_eq!(
        without_offset(&mut doubting(), event(46)),
        Unusable::EndsOnceTheHubIsAsked
    );
    // The usual rule for an event without a time holds then.
    assert_eq!(doubting().comes_unusable(46, None), Unusable::Ends(None));
}

#[test]
fn a_look_that_an_open_item_covers_is_over() {
    let mut start = doubting();
    start.doubts_no_more();
    assert_eq!(start.is_looking(), None);
    assert_eq!(start.place(), Place::AtNumber(44));
}
