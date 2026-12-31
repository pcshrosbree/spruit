//! What the shared cases do not show of a read of one partition from its hub.

use std::fmt::Write as _;
use std::num::NonZeroUsize;
use std::pin::pin;
use std::task::{Context, Poll, Waker};
use std::time::Duration;

use tokio::time;

use super::messages::{message, message_with, time_of, unreadable};
use super::speaking_hub::{SpeakingHub, WithAnswers, good_tokens, looks, passes};
use super::stand_in::{HandsOver, StandIn};
use super::strategies::{Noting, asking, usual};
use crate::Timestamp;
use crate::capture::batch::BatchError;
use crate::event::position::EventPosition;
use crate::live::hub::{Condition, EndingKind, MOST_BYTES_OF_A_MESSAGE, Room, Step};
use crate::live::live_read::{LiveRead, LiveReadError, Trouble};
use crate::live::reader::{LiveError, LiveFault};
use crate::live::steps::LiveStart;
use crate::partition::resume::{Reference, Side};
use crate::partition::{Gap, GapReason, Item};
use crate::retry::steps::EndReason;

pub(super) const BOTH_WAYS: [HandsOver; 2] = [HandsOver::One, HandsOver::All];

pub(super) fn position(number: i64) -> EventPosition {
    EventPosition {
        sequence_number: number,
        enqueued_time: Timestamp::new(time_of(number)),
    }
}

/// From the event with this number and offset.
pub(super) fn from(number: i64, offset: &str, side: Side) -> LiveStart {
    LiveStart::Event {
        event: Reference {
            position: position(number),
            offset: offset.to_owned(),
        },
        side,
    }
}

pub(super) const AFTER: Side = Side::After { merge_time: None };

pub(super) fn read_of(hub: &StandIn, start: LiveStart) -> LiveRead<StandIn> {
    LiveRead::new(hub.clone(), start, 10, Duration::from_secs(10), usual())
}

pub(super) fn gets(hub: &StandIn, numbers: impl IntoIterator<Item = i64>) {
    for number in numbers {
        hub.gets(number, message(number));
    }
}

/// One call. `None` if it waits, and then it is dropped.
pub(super) fn call(read: &mut LiveRead<StandIn>) -> Option<Option<Result<Item, LiveReadError>>> {
    match pin!(read.next()).poll(&mut Context::from_waker(Waker::noop())) {
        Poll::Ready(next) => Some(next),
        Poll::Pending => None,
    }
}

/// All that comes until the read waits, or until its end: each event as its number, each gap item as its reason, and the error.
pub(super) fn all(read: &mut LiveRead<StandIn>) -> (String, Option<LiveReadError>) {
    let mut words = String::new();
    while let Some(Some(next)) = call(read) {
        match next {
            Ok(Item::Events(events)) => {
                for event in events.events() {
                    write!(words, "{} ", event.sequence_number()).unwrap();
                }
            }
            Ok(Item::Gap(gap)) => write!(words, "{} ", gap.reason.word()).unwrap(),
            Err(error) => {
                assert!(matches!(call(read), Some(None)), "the error is the last");
                return (words, Some(error));
            }
        }
    }
    (words, None)
}

pub(super) fn first_gap(read: &mut LiveRead<StandIn>) -> Gap {
    match call(read) {
        Some(Some(Ok(Item::Gap(gap)))) => gap,
        other => panic!("{other:?}"),
    }
}

fn is_not_rising(error: Option<&LiveReadError>, number: i64) -> bool {
    let expected = LiveError::Event {
        fault: LiveFault::SequenceNumberNotRising,
        sequence_number: Some(number),
        enqueued_time: Some(Timestamp::new(time_of(number))),
    };
    matches!(error, Some(LiveReadError::Message(error)) if *error == expected)
}

#[tokio::test(start_paused = true)]
async fn another_offset_gives_a_gap_item_that_the_delivery_does_not_change() {
    for hands_over in BOTH_WAYS {
        let hub = StandIn::new(hands_over, 10);
        gets(&hub, 4..8);
        let mut read = read_of(&hub, from(5, "other", AFTER));
        let expected = Gap {
            reason: GapReason::PositionUnproven,
            last_known: Some(position(5)),
            next_found: None,
        };
        assert_eq!(first_gap(&mut read), expected);
        assert_eq!(all(&mut read).0, "6 7 ");

        let mut read = read_of(&hub, from(5, "other", Side::At));
        let expected = Gap {
            reason: GapReason::PositionUnproven,
            last_known: None,
            next_found: Some(position(5)),
        };
        assert_eq!(first_gap(&mut read), expected);
        assert_eq!(all(&mut read).0, "5 6 7 ");
    }
}

/// Without a later event, too.
#[tokio::test(start_paused = true)]
async fn the_gap_item_for_another_offset_waits_for_no_event() {
    let hub = StandIn::new(HandsOver::All, 10);
    gets(&hub, [5]);
    let mut read = read_of(&hub, from(5, "other", AFTER));
    assert_eq!(all(&mut read).0, "position-unproven ");
}

/// A hub can only do this if something is wrong with it, or with the way to it.
#[tokio::test(start_paused = true)]
async fn an_event_before_the_place_that_was_asked_for_ends_the_read() {
    for side in [AFTER, Side::At] {
        let hub = StandIn::new(HandsOver::All, 10);
        hub.has_given(4);
        hub.gets(5, message(3));
        gets(&hub, [6]);
        let (words, error) = all(&mut read_of(&hub, from(5, "5", side)));
        assert_eq!(words, "");
        assert!(is_not_rising(error.as_ref(), 3));
    }
}

#[tokio::test(start_paused = true)]
async fn a_number_that_does_not_rise_ends_the_read() {
    for hands_over in BOTH_WAYS {
        for (second, third) in [
            (message(5), message(5)),
            // The same holds before and behind one that can't be read.
            (message(5), unreadable(5)),
            (unreadable(5), message(5)),
            (unreadable(5), unreadable(5)),
        ] {
            let hub = StandIn::new(hands_over, 10);
            let words = if second == message(5) {
                "4 5 "
            } else {
                "4 event-unreadable "
            };
            hub.gets(4, message(4));
            hub.gets(5, second);
            hub.gets(6, third);
            hub.gets(7, message(7));
            let (given, error) = all(&mut read_of(&hub, LiveStart::Earliest));
            assert_eq!(given, words);
            assert!(is_not_rising(error.as_ref(), 5));
            assert_eq!(hub.still_open(), 0);
        }
    }
}

/// The event behind which the read begins counts for the number, though it does not come out.
#[tokio::test(start_paused = true)]
async fn the_next_number_is_greater_than_that_of_the_checkpoint() {
    for hands_over in BOTH_WAYS {
        let hub = StandIn::new(hands_over, 10);
        gets(&hub, [5]);
        hub.gets(6, message(5));
        let (words, error) = all(&mut read_of(&hub, from(5, "5", AFTER)));
        assert_eq!(words, "");
        assert!(is_not_rising(error.as_ref(), 5));
    }
}

#[tokio::test(start_paused = true)]
async fn a_lost_place_is_named_before_the_error_of_the_next_event() {
    let later = |time| message_with(9, time, "9");
    let no_offset = message_with(9, time_of(9), "");
    for (bytes, next_found) in [(later(i64::MAX), None), (no_offset, Some(position(9)))] {
        let hub = StandIn::new(HandsOver::All, 10);
        hub.gets(9, bytes);
        let mut read = read_of(&hub, from(5, "5", AFTER));
        let expected = Gap {
            reason: GapReason::LivePositionMissing,
            last_known: Some(position(5)),
            next_found,
        };
        assert_eq!(first_gap(&mut read), expected);
        let (words, error) = all(&mut read);
        assert_eq!(words, "");
        assert!(matches!(error, Some(LiveReadError::Message(_))));
    }
}

/// The compared event is later than the next one. If the program gets it, it counts for the merge time, and otherwise not.
#[tokio::test(start_paused = true)]
async fn the_compared_event_counts_for_the_merge_time_only_if_it_comes_out() {
    let late = Timestamp::new(9_000_000);
    for hands_over in BOTH_WAYS {
        for (side, expected) in [
            (AFTER, vec![(6, Timestamp::new(time_of(6)))]),
            (Side::At, vec![(5, late), (6, late)]),
        ] {
            let hub = StandIn::new(hands_over, 10);
            hub.gets(5, message_with(5, late.unix_milliseconds(), "5"));
            gets(&hub, [6]);
            let event = Reference {
                position: EventPosition {
                    sequence_number: 5,
                    enqueued_time: late,
                },
                offset: "5".to_owned(),
            };
            let mut read = read_of(&hub, LiveStart::Event { event, side });
            let mut found = Vec::new();
            while let Some(next) = call(&mut read) {
                let Some(Ok(Item::Events(events))) = next else {
                    panic!("only events were due");
                };
                let of = events
                    .events()
                    .map(|event| (event.sequence_number(), event.merge_time()));
                found.extend(of);
            }
            assert_eq!(found, expected);
        }
    }
}

/// The error names the last event that came out, also if that is the one at which the read began.
#[tokio::test(start_paused = true)]
async fn an_ending_right_behind_the_first_event_names_it() {
    let hub = StandIn::new(HandsOver::All, 10);
    gets(&hub, [5]);
    let mut read = read_of(&hub, from(5, "5", Side::At));
    assert_eq!(all(&mut read).0, "5 ");
    hub.ends(EndingKind::TakenOver, None);
    let error = all(&mut read).1.unwrap();
    assert_eq!(
        error.to_string(),
        "the read ended behind the event with the sequence number 5: another reader has taken over the partition, while the receiver \
         was open"
    );
}

#[tokio::test(start_paused = true)]
async fn an_ending_that_only_a_person_can_mend_ends_the_read_behind_its_events() {
    for hands_over in BOTH_WAYS {
        for kind in [
            EndingKind::TakenOver,
            EndingKind::RightRefused,
            EndingKind::BrokenAnswer,
        ] {
            let hub = StandIn::new(hands_over, 10);
            let mut read = read_of(&hub, LiveStart::Earliest);
            assert!(call(&mut read).is_none());
            gets(&hub, 0..3);
            hub.ends(kind, Some(Condition::Unknown));
            gets(&hub, [3]);
            let (words, error) = all(&mut read);
            assert_eq!(words, "0 1 2 ");
            let Some(LiveReadError::Ended {
                ending,
                last_sequence_number: Some(2),
            }) = error
            else {
                panic!("{error:?}");
            };
            assert_eq!(ending.kind, kind);
            assert_eq!((hub.openings(), hub.still_open()), (1, 0));
        }
    }
}

#[tokio::test(start_paused = true)]
async fn a_message_that_is_too_large_ends_the_read_behind_the_events_before_it() {
    let hub = StandIn::new(HandsOver::All, 10);
    gets(&hub, [0]);
    hub.gets(1, vec![0; MOST_BYTES_OF_A_MESSAGE + 1]);
    let (words, error) = all(&mut read_of(&hub, LiveStart::Earliest));
    assert_eq!(words, "0 ");
    assert_eq!(
        error.unwrap().to_string(),
        "the read ended behind the event with the sequence number 0: a message was larger than 2097152 bytes, the most that Spruit \
         takes, while the receiver was open"
    );
}

#[tokio::test(start_paused = true)]
async fn a_refused_place_says_that_no_receiver_opened() {
    let hub = StandIn::new(HandsOver::All, 10);
    let (words, error) = all(&mut read_of(&hub, from(5, "5", AFTER)));
    assert_eq!(words, "");
    let words = error.unwrap().to_string();
    assert!(words.starts_with("no receiver opened: "), "{words}");
    assert_eq!((hub.openings(), hub.still_open()), (1, 0));
}

/// The real receiver ends its try itself, and says how far it had got.
#[tokio::test(start_paused = true)]
async fn an_opening_that_takes_too_long_names_its_step() {
    let hub = StandIn::new(HandsOver::All, 10);
    hub.answers_no_opening();
    let room = Room {
        messages: NonZeroUsize::MIN,
        bytes: usize::MAX,
    };
    let partition = WithAnswers {
        partition: SpeakingHub::new(hub.clone()).partition(good_tokens(), room),
        answers: hub,
    };
    let access = asking(Noting::waiting([Some(Duration::ZERO), None]), None);
    let mut read = LiveRead::new(
        partition,
        LiveStart::Earliest,
        10,
        Duration::from_secs(10),
        access,
    );
    let mut next = pin!(read.next());
    assert!(looks(next.as_mut()).await.is_none());
    passes(Duration::from_secs(30)).await;
    let Some(Some(Err(LiveReadError::GaveUp {
        end,
        trouble: Some(Trouble::Ended(ending)),
        last_sequence_number: None,
    }))) = looks(next).await
    else {
        panic!("it says nothing of the opening");
    };
    assert_eq!((end.reason, end.tries), (EndReason::GivenUp, 1));
    let found = (ending.kind, ending.step, ending.connection.is_some());
    let expected = (
        EndingKind::OpeningTookTooLong,
        Step::OpeningTheReceiver,
        true,
    );
    assert_eq!(found, expected);
}

/// The five minutes for all tries end this one too.
#[tokio::test(start_paused = true)]
async fn an_opening_has_an_end_if_the_receiver_keeps_none() {
    let hub = StandIn::new(HandsOver::All, 10);
    hub.answers_no_opening();
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert!(call(&mut read).is_none());
    time::advance(Duration::from_millis(299_999)).await;
    assert!(call(&mut read).is_none());
    time::advance(Duration::from_millis(1)).await;
    let (words, error) = all(&mut read);
    assert_eq!(words, "");
    is_out_of_time(&error.unwrap());
    assert_eq!((hub.openings(), hub.still_open()), (1, 0));
}

/// After one try, of which nobody knows what would have come.
#[track_caller]
fn is_out_of_time(error: &LiveReadError) {
    let LiveReadError::GaveUp {
        end, trouble: None, ..
    } = error
    else {
        panic!("{error:?}");
    };
    assert_eq!((end.reason, end.tries), (EndReason::TimeIsUp, 1));
    assert_eq!(end.elapsed.as_secs(), 300);
}

/// A program that waits for five seconds at a time gets in although the opening takes twelve.
#[tokio::test(start_paused = true)]
async fn an_opening_outlives_the_waits_of_the_program() {
    let hub = StandIn::new(HandsOver::All, 10);
    gets(&hub, [0]);
    hub.answers_no_opening();
    let mut read = read_of(&hub, LiveStart::Earliest);
    for _ in 0..2 {
        assert!(
            time::timeout(Duration::from_secs(5), read.next())
                .await
                .is_err()
        );
    }
    time::advance(Duration::from_secs(2)).await;
    hub.answers_openings();
    assert_eq!(all(&mut read).0, "0 ");
    assert_eq!(hub.openings(), 1);
}

#[tokio::test(start_paused = true)]
async fn the_time_of_an_opening_runs_on_between_the_waits() {
    let hub = StandIn::new(HandsOver::All, 10);
    hub.answers_no_opening();
    let mut read = read_of(&hub, LiveStart::Earliest);
    let began = time::Instant::now();
    let error = loop {
        if let Ok(next) = time::timeout(Duration::from_secs(4), read.next()).await {
            break next.unwrap().unwrap_err();
        }
    };
    is_out_of_time(&error);
    // The timers of the runtime have steps of a millisecond.
    let took = began.elapsed();
    assert!(took >= Duration::from_secs(300) && took < Duration::from_millis(300_005));
    assert_eq!(hub.openings(), 1);
}

/// The program was away, and the hub has let it in meanwhile.
#[tokio::test(start_paused = true)]
async fn an_answer_that_has_come_counts_also_if_the_program_looks_later() {
    let hub = StandIn::new(HandsOver::All, 10);
    gets(&hub, [0]);
    hub.answers_no_opening();
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert!(call(&mut read).is_none());
    hub.answers_openings();
    time::advance(Duration::from_secs(31)).await;
    assert_eq!(all(&mut read).0, "0 ");
}

/// The thirty seconds are for the opening alone.
#[tokio::test(start_paused = true)]
async fn an_open_receiver_waits_without_a_limit() {
    let hub = StandIn::new(HandsOver::All, 10);
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert!(call(&mut read).is_none());
    time::advance(Duration::from_hours(24)).await;
    assert!(call(&mut read).is_none());
    gets(&hub, [0]);
    assert_eq!(all(&mut read).0, "0 ");
}

#[tokio::test(start_paused = true)]
async fn a_dropped_wait_for_an_item_loses_nothing() {
    for hands_over in BOTH_WAYS {
        let hub = StandIn::new(hands_over, 2);
        hub.answers_no_opening();
        let mut read = read_of(&hub, LiveStart::Earliest);
        assert!(call(&mut read).is_none());
        hub.answers_openings();
        {
            let mut wait = pin!(read.next());
            let waits = wait.as_mut().poll(&mut Context::from_waker(Waker::noop()));
            assert!(waits.is_pending());
            // The messages come, and the program lets go of the wait without a look.
            gets(&hub, 0..2);
        }
        gets(&hub, 2..5);
        assert_eq!(all(&mut read).0, "0 1 2 3 4 ");
    }
}

#[tokio::test(start_paused = true)]
async fn nothing_is_asked_for_while_the_program_is_away() {
    let hub = StandIn::new(HandsOver::All, 3);
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert_eq!(hub.openings(), 0);
    gets(&hub, 0..10);
    assert!(call(&mut read).is_some());
    // The three that came in one delivery are worked off before the hub may send more.
    for _ in 0..2 {
        assert_eq!(hub.sent(), 3);
        assert!(call(&mut read).is_some());
    }
    assert_eq!(hub.sent(), 3);
    assert!(call(&mut read).is_some());
    assert_eq!(hub.sent(), 6);
}

#[tokio::test(start_paused = true)]
async fn a_read_that_is_dropped_leaves_nothing_open() {
    let hub = StandIn::new(HandsOver::All, 3);
    hub.answers_no_opening();
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert!(call(&mut read).is_none());
    assert_eq!(hub.still_open(), 1);
    drop(read);
    assert_eq!(hub.still_open(), 0);
    hub.answers_openings();
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert!(call(&mut read).is_none());
    assert_eq!(hub.still_open(), 1);
    drop(read);
    assert_eq!(hub.still_open(), 0);
}

#[tokio::test(start_paused = true)]
async fn a_lack_of_memory_ends_the_read_behind_the_events_before_it() {
    let hub = StandIn::new(HandsOver::All, 10);
    gets(&hub, 0..3);
    let mut read = read_of(&hub, LiveStart::Earliest);
    read.has_no_memory_for(1);
    let (words, error) = all(&mut read);
    assert_eq!(words, "0 ");
    let expected = LiveError::Memory(BatchError::Allocation(1));
    assert!(matches!(error, Some(LiveReadError::Message(error)) if error == expected));
}

#[tokio::test(start_paused = true)]
async fn an_error_shows_no_offset() {
    let hub = StandIn::new(HandsOver::All, 10);
    hub.gets(5, message_with(5, 7, "secret-1"));
    let (words, error) = all(&mut read_of(&hub, from(5, "secret-2", AFTER)));
    assert_eq!(words, "position-mismatch ");
    let error = error.unwrap();
    assert_eq!(
        error.to_string(),
        "the hub holds another event under the sequence number 5 than before: it was enqueued at 1970-01-01T00:00:00.007Z, \
         and the one before at 1970-01-01T00:16:40.005Z"
    );
    assert!(!format!("{error:?}").contains("secret"));
    assert!(!format!("{:?}", read_of(&hub, from(5, "secret-2", AFTER))).contains("secret"));
}
