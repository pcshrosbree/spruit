//! The checkpoint in front of the first event of a read from the hub alone, and the step that gives it (decision 0197). The read of files and hub has the same tests in
//! `partition/tests/first_checkpoint_tests.rs`, and the shared cases show the rest.

use tokio::time::{Instant, timeout};

use super::at_a_number_tests::{ANSWER_TIME, REFUSED, SECOND, SILENCE, Stage};
use super::hub_question_tests::a_panic;
use super::live_read_tests::gets;
use super::messages::time_of;
use super::stand_in::questions::range_at;
use super::stand_in::{HandsOver, StandIn};
use super::strategies::at_once;
use crate::live::hub_start::SoughtHubStart;
use crate::live::live_read::{LiveRead, LiveReadError, OffsetStart};
use crate::live::number_start::SoughtStart;
use crate::live::reader::{LiveError, has_memory_for_copies};
use crate::live::steps::LiveStart;
use crate::partition::Start;
use crate::partition::resume::Side;
use crate::partition::tests::first_checkpoint_tests::{BEHIND, from};

fn event(side: Side, number: i64) -> Option<Start> {
    Some(from(side, number, time_of(number), &number.to_string()))
}

async fn step(read: &mut LiveRead<StandIn>) -> Result<Option<Start>, LiveReadError> {
    let given = read.finds_the_first_checkpoint().await;
    given.map(Option::<&Start>::cloned)
}

#[tokio::test(start_paused = true)]
async fn the_read_begins_by_the_answer_that_the_step_has_had() {
    let mut stage = Stage::newest(0, 4);
    assert_eq!(stage.read.first_checkpoint(), None);
    assert_eq!(step(&mut stage.read).await.unwrap(), event(BEHIND, 4));
    assert_eq!((stage.hub.questions(), stage.hub.openings()), (1, 0));
    gets(&stage.hub, [5, 6]);
    assert_eq!(stage.now().await, "5 6 ");
    assert_eq!((stage.hub.questions(), stage.hub.openings()), (1, 1));
    assert_eq!(stage.read.first_checkpoint(), event(BEHIND, 4).as_ref());
}

#[tokio::test(start_paused = true)]
async fn on_a_quiet_partition_the_place_is_known_without_the_step() {
    let mut stage = Stage::newest(0, 4);
    assert_eq!(stage.waits(SECOND).await, "");
    assert_eq!(stage.read.first_checkpoint(), event(BEHIND, 4).as_ref());
}

#[tokio::test(start_paused = true)]
async fn a_step_that_is_given_up_goes_on_in_the_time_that_is_left() {
    let begun = Instant::now();
    let mut stage = Stage::newest(0, 4);
    stage.hub.answers_no_question();
    assert!(timeout(SECOND * 3, step(&mut stage.read)).await.is_err());
    assert_eq!(stage.read.first_checkpoint(), None);
    assert_eq!(stage.waits(SECOND * 3).await, "");
    let error = step(&mut stage.read).await.unwrap_err();
    assert!(matches!(error, LiveReadError::NotStarted { .. }));
    assert_eq!(begun.elapsed(), ANSWER_TIME);
    assert_eq!((stage.hub.questions(), stage.hub.openings()), (1, 0));
}

/// The question goes on, and its answer counts for whoever asks next.
#[tokio::test(start_paused = true)]
async fn an_answer_behind_a_step_that_was_given_up_is_the_place() {
    for asks_for_the_step in [true, false] {
        let mut stage = Stage::newest(0, 4);
        stage.hub.answers_no_question();
        assert!(timeout(SECOND * 3, step(&mut stage.read)).await.is_err());
        stage.hub.answers_questions();
        gets(&stage.hub, [5, 6]);
        if asks_for_the_step {
            assert_eq!(step(&mut stage.read).await.unwrap(), event(BEHIND, 4));
            assert_eq!(stage.hub.openings(), 0);
        }
        assert_eq!(stage.now().await, "5 6 ", "{asks_for_the_step}");
        assert_eq!(stage.read.first_checkpoint(), event(BEHIND, 4).as_ref());
        assert_eq!((stage.hub.questions(), stage.hub.openings()), (1, 1));
    }
}

#[tokio::test(start_paused = true)]
async fn without_memory_for_the_first_checkpoint_the_read_ends() {
    let start = SoughtHubStart::Number(SoughtStart::at(Some(3)).unwrap());
    let mut stage = Stage::from(start, 0, 4, None);
    stage.read.has_no_memory_for_the_first_checkpoint();
    assert!(matches!(
        stage.read.next().await,
        Some(Err(LiveReadError::Message(LiveError::Memory(_))))
    ));
    assert!(stage.read.next().await.is_none());
    assert_eq!(stage.read.first_checkpoint(), Some(&Start::AtNumber(3)));
}

/// The read copies the offset of its start twice. Without memory for either copy, it ends before it opens the hub, and a later read can begin at the same place.
#[tokio::test(start_paused = true)]
async fn without_memory_for_the_offset_of_the_start_the_read_ends() {
    for copies in [0, 1] {
        let hub = StandIn::new(HandsOver::All, 10);
        let Some(Start::Resume(resume)) = event(Side::At, 4) else {
            panic!("the start names an event");
        };
        let (event_of_the_start, side) = (resume.event, resume.side);
        let start = LiveStart::Event {
            event: event_of_the_start,
            side,
        };
        has_memory_for_copies(copies);
        let mut read = LiveRead::new(hub.clone(), start, 10, ANSWER_TIME, at_once());
        has_memory_for_copies(usize::MAX);
        assert!(matches!(
            read.next().await,
            Some(Err(LiveReadError::Message(LiveError::Memory(_))))
        ));
        assert!(read.next().await.is_none());
        assert_eq!(read.first_checkpoint(), event(Side::At, 4).as_ref());
        assert_eq!(hub.openings(), 0);
    }
}

/// At the newest event, the first checkpoint has a copy of its offset.
#[tokio::test(start_paused = true)]
async fn without_memory_for_the_offset_of_the_newest_event_the_read_ends() {
    for is_in_the_step in [true, false] {
        let mut stage = Stage::newest(0, 4);
        has_memory_for_copies(0);
        let error = if is_in_the_step {
            step(&mut stage.read).await.unwrap_err()
        } else {
            stage.read.next().await.unwrap().unwrap_err()
        };
        has_memory_for_copies(usize::MAX);
        assert!(
            matches!(error, LiveReadError::Message(LiveError::Memory(_))),
            "{error}"
        );
        assert!(stage.read.next().await.is_none());
        assert_eq!(stage.read.first_checkpoint(), None);
        assert_eq!((stage.hub.questions(), stage.hub.openings()), (1, 0));
    }
}

/// The strategy has panicked at a question before the first event came out. That comes, and not the lack of memory.
#[tokio::test(start_paused = true)]
async fn a_failure_from_before_goes_before_the_lack_of_memory() {
    for lacks_memory in [false, true] {
        let start = SoughtHubStart::Number(SoughtStart::at(Some(5)).unwrap());
        let mut stage = Stage::from(start, 0, 4, None);
        assert_eq!(stage.now().await, "");
        stage.hub.answers_no_question();
        assert_eq!(stage.waits(SILENCE + SECOND).await, "");
        let (failure, panic) = a_panic();
        stage.says([Err(failure)]);
        stage.hub.answers_questions();
        gets(&stage.hub, [7]);
        if lacks_memory {
            stage.read.has_no_memory_for_the_first_checkpoint();
        } else {
            assert!(matches!(stage.read.next().await, Some(Ok(_))));
        }
        let Some(Err(error)) = stage.read.next().await else {
            panic!("no error");
        };
        assert!(matches!(error, LiveReadError::StrategyPanicked(this) if this == panic));
        assert!(stage.read.next().await.is_none());
    }
}

#[tokio::test(start_paused = true)]
async fn an_error_of_the_step_comes_once() {
    for is_in_the_step in [true, false] {
        let mut stage = Stage::newest(0, 4);
        stage.says([REFUSED]);
        if is_in_the_step {
            assert!(step(&mut stage.read).await.is_err());
        } else {
            assert!(matches!(stage.read.next().await, Some(Err(_))));
        }
        assert!(stage.read.next().await.is_none(), "{is_in_the_step}");
        assert!(matches!(step(&mut stage.read).await, Ok(None)));
    }
}

/// Decision 0161, point 1. The place is known, so the error waits for whoever wants an item.
#[tokio::test(start_paused = true)]
async fn behind_the_highest_number_the_step_gives_the_place_and_the_first_item_the_error() {
    let mut stage = Stage::newest(0, 4);
    stage.says([range_at(0, i64::MAX, 7_000)]);
    let place = Some(from(BEHIND, i64::MAX, 7_000, "secret"));
    assert_eq!(step(&mut stage.read).await.unwrap(), place);
    assert!(matches!(stage.read.next().await, Some(Err(_))));
    assert!(stage.read.next().await.is_none());
    assert_eq!(stage.read.first_checkpoint(), place.as_ref());
    assert_eq!((stage.hub.questions(), stage.hub.openings()), (1, 0));
}

/// The first event has come, and the hub still has to say whether one is missing before it. Until then, a gap item can come first, so the start stays.
#[tokio::test(start_paused = true)]
async fn an_event_that_waits_for_the_hubs_word_is_not_the_place_yet() {
    for (oldest, comes, is_at_it) in [(0, "6 ", true), (5, "start-unavailable[-..6] 6 ", false)] {
        let start = SoughtHubStart::Number(SoughtStart::at(Some(3)).unwrap());
        let mut stage = Stage::from(start, 0, 2, None);
        assert_eq!(stage.now().await, "");
        stage.hub.answers_no_question();
        gets(&stage.hub, [6]);
        stage.hub.removes_up_to(oldest - 1);
        assert_eq!(stage.now().await, "");
        assert_eq!(stage.read.first_checkpoint(), Some(&Start::AtNumber(3)));
        stage.hub.answers_questions();
        assert_eq!(stage.now().await, comes);
        let place = if is_at_it {
            event(Side::At, 6)
        } else {
            Some(Start::AtNumber(3))
        };
        assert_eq!(stage.read.first_checkpoint(), place.as_ref(), "{comes}");
    }
}

#[tokio::test(start_paused = true)]
async fn behind_an_offset_the_place_is_known_before_an_event_comes() {
    let hub = StandIn::new(HandsOver::All, 100);
    gets(&hub, 0..=3);
    let start = OffsetStart::after("3".to_owned(), None);
    let mut read = LiveRead::at_an_offset(hub.clone(), start, 10, ANSWER_TIME, at_once());
    let given = Start::AfterOffset {
        offset: "3".to_owned(),
        sequence_number: None,
    };
    assert_eq!(step(&mut read).await.unwrap(), Some(given));
    assert_eq!(hub.openings(), 0);
    assert!(timeout(SECOND, read.next()).await.is_err());
    assert_eq!(read.first_checkpoint(), event(BEHIND, 3).as_ref());
    gets(&hub, [4]);
    assert!(matches!(read.next().await, Some(Ok(_))));
    assert_eq!(read.first_checkpoint(), event(BEHIND, 3).as_ref());
}
