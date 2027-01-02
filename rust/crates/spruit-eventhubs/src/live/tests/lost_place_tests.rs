//! What a read of the hub puts aside once the hub has gone past its last event.

use std::pin::pin;
use std::task::{Context, Waker};

use super::live_read_tests::{AFTER, BOTH_WAYS, all, from, gets, position};
use super::messages::{message, message_with, time_of, unreadable, without_an_offset};
use super::stand_in::{HandsOver, StandIn};
use super::strategies::at_once;
use crate::Timestamp;
use crate::event::position::EventPosition;
use crate::live::hub::EndingKind;
use crate::live::live_read::{LiveRead, LostPlace};
use crate::live::reader::has_memory_for_copies;
use crate::live::steps::LiveStart;
use crate::partition::known_events::KnownEvent;
use crate::partition::resume::{Reference, Side};
use crate::partition::{GapReason, Item};

fn read_of(hub: &StandIn, start: LiveStart) -> LiveRead<StandIn> {
    LiveRead::new(
        hub.clone(),
        start,
        10,
        std::time::Duration::from_secs(10),
        at_once(),
    )
}

/// The link breaks, these events come, and the hub removes everything up to this number.
fn breaks(hub: &StandIn, come: impl IntoIterator<Item = i64>, gone: i64) {
    hub.ends(EndingKind::ConnectionFailed, None);
    gets(hub, come);
    hub.removes_up_to(gone);
}

/// The next item is there now, and hasn't been taken.
fn comes(read: &mut LiveRead<StandIn>) {
    let is_there = pin!(read.comes_to_its_next_item())
        .poll(&mut Context::from_waker(Waker::noop()))
        .is_ready();
    assert!(is_there);
}

#[track_caller]
fn lost(read: &mut LiveRead<StandIn>) -> LostPlace {
    comes(read);
    let gap = match read.ready() {
        Some(Ok(Item::Gap(gap))) => *gap,
        other => panic!("{other:?}"),
    };
    assert_eq!(gap.reason, GapReason::LivePositionMissing);
    let lost = read.take_lost_place().expect("the place is put aside");
    let lost = lost.expect("there is memory for it");
    assert_eq!(gap.last_known, Some(lost.last.position));
    lost
}

fn event(number: i64, offset: &str) -> Reference {
    Reference {
        position: position(number),
        offset: offset.to_owned(),
    }
}

#[tokio::test(start_paused = true)]
async fn the_last_event_is_put_aside_whole_and_the_stream_stays_as_it_is() {
    for hands_over in BOTH_WAYS {
        let hub = StandIn::new(hands_over, 10);
        gets(&hub, [0, 1]);
        // Its clock went back. So the merge time isn't this event's own time.
        let earlier = time_of(1) - 1;
        hub.gets(2, message_with(2, earlier, "the last one"));
        let mut read = read_of(&hub, LiveStart::Earliest);
        all(&mut read);
        breaks(&hub, [3, 4, 5], 3);
        let lost = lost(&mut read);
        let last = Reference {
            position: EventPosition {
                sequence_number: 2,
                enqueued_time: Timestamp::new(earlier),
            },
            offset: "the last one".to_owned(),
        };
        assert_eq!(lost.last, last);
        assert_eq!(lost.merge_time, Some(time_of(1)));
        assert_eq!(all(&mut read).0, "live-position-missing 4 5 ");
    }
}

/// As the next event comes, the read strikes out what it passes. In the files, the stream can still come to it.
#[tokio::test(start_paused = true)]
async fn the_known_events_are_those_from_before_the_next_one() {
    let hub = StandIn::new(HandsOver::All, 10);
    gets(&hub, 0..3);
    let mut read = read_of(&hub, LiveStart::Earliest);
    read.remembers(KnownEvent::Number(3));
    all(&mut read);
    breaks(&hub, [3, 4, 5], 4);
    let mut known = lost(&mut read).known;
    assert!(known.passes(position(4)).lower);
}

/// The hub has named 3 before it removes it. As the read goes on with 4, that name doesn't count any more, but in the files it does.
#[tokio::test(start_paused = true)]
async fn what_the_hub_had_named_by_then_is_put_aside_too() {
    let hub = StandIn::new(HandsOver::All, 10);
    gets(&hub, 0..3);
    let mut read = read_of(&hub, LiveStart::Earliest);
    all(&mut read);
    let mut heard = read.what_the_hub_said();
    heard.goes_on_behind(2);
    heard.has_named(0, KnownEvent::Number(3));
    read.has_heard(&heard);
    breaks(&hub, [3, 4], 3);
    let named = lost(&mut read).heard.still_to_come();
    assert!(named.events().eq([KnownEvent::Number(3)]));
    all(&mut read);
    gets(&hub, [5]);
    all(&mut read);
    assert_eq!(read.what_the_hub_said().still_to_come().events().count(), 0);
}

#[tokio::test(start_paused = true)]
async fn a_next_event_that_cannot_be_used_loses_the_place_too() {
    let hub = StandIn::new(HandsOver::All, 10);
    gets(&hub, 0..3);
    let mut read = read_of(&hub, LiveStart::Earliest);
    read.remembers(KnownEvent::Number(3));
    all(&mut read);
    hub.ends(EndingKind::ConnectionFailed, None);
    hub.gets(3, message(3));
    hub.gets(4, without_an_offset(4));
    hub.removes_up_to(3);
    let mut lost = lost(&mut read);
    assert_eq!(lost.last, event(2, "2"));
    assert!(lost.known.passes(position(4)).lower);
}

/// Whoever begins there has searched the files for it already, or has it from them.
#[tokio::test(start_paused = true)]
async fn the_event_behind_which_the_read_begins_is_no_place_to_look_for() {
    let hub = StandIn::new(HandsOver::All, 10);
    gets(&hub, 0..5);
    hub.removes_up_to(3);
    let start = from(2, "of the checkpoint", Side::After { merge_time: None });
    let mut read = read_of(&hub, start);
    comes(&mut read);
    assert!(read.take_lost_place().is_none());
    assert_eq!(all(&mut read).0, "live-position-missing 4 ");
}

/// The gap item names the last event that came out (decision 0170, point 2), and so does the place.
#[tokio::test(start_paused = true)]
async fn an_event_that_could_not_be_read_is_not_the_last_one() {
    let hub = StandIn::new(HandsOver::All, 10);
    gets(&hub, 0..3);
    hub.gets(3, unreadable(3));
    let mut read = read_of(&hub, LiveStart::Earliest);
    all(&mut read);
    breaks(&hub, [4, 5], 4);
    assert_eq!(lost(&mut read).last, event(2, "2"));
}

#[tokio::test(start_paused = true)]
async fn nothing_is_put_aside_where_no_event_came_before() {
    let hub = StandIn::new(HandsOver::All, 10);
    gets(&hub, 0..5);
    hub.removes_up_to(3);
    let mut read = read_of(&hub, from(2, "2", Side::At));
    comes(&mut read);
    assert!(matches!(read.ready(), Some(Ok(Item::Gap(_)))));
    assert!(read.take_lost_place().is_none());
}

/// Whoever looks at the hub for the first time has the files' word already.
#[tokio::test(start_paused = true)]
async fn nothing_is_put_aside_while_somebody_only_looks_at_the_hub() {
    let hub = StandIn::new(HandsOver::All, 10);
    gets(&hub, 0..5);
    hub.removes_up_to(3);
    let mut read = read_of(&hub, from(2, "2", AFTER));
    read.meets_the_first_event().await;
    comes(&mut read);
    assert!(matches!(read.ready(), Some(Ok(Item::Gap(_)))));
    assert!(read.take_lost_place().is_none());
}

#[tokio::test(start_paused = true)]
async fn once_the_gap_item_is_out_the_place_is_gone() {
    let hub = StandIn::new(HandsOver::All, 10);
    gets(&hub, 0..3);
    let mut read = read_of(&hub, LiveStart::Earliest);
    all(&mut read);
    breaks(&hub, [3, 4], 3);
    assert!(matches!(read.next().await, Some(Ok(Item::Gap(_)))));
    assert!(read.take_lost_place().is_none());
}

/// A read of the hub alone looks nowhere, so it needs no copy of the last event.
#[tokio::test(start_paused = true)]
async fn without_memory_for_the_last_event_a_read_of_the_hub_alone_goes_on() {
    let hub = StandIn::new(HandsOver::All, 10);
    let mut read = read_of(&hub, LiveStart::Earliest);
    gets(&hub, 0..3);
    assert!(all(&mut read).1.is_none());
    hub.ends(EndingKind::ConnectionFailed, None);
    gets(&hub, 3..6);
    hub.removes_up_to(4);
    has_memory_for_copies(1);
    let (words, error) = all(&mut read);
    has_memory_for_copies(usize::MAX);
    assert!(error.is_none(), "{error:?}");
    assert_eq!(words, "live-position-missing 5 ");
}
