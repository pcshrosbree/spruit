//! The checkpoint in front of the first event, and the step that gives it (decision 0197). The players of the shared cases compare it with each case. Here is what no case shows: that the step
//! changes nothing in the stream, and when a reader tells the checkpoint.

use proptest::collection::vec;
use proptest::prelude::*;
use serde_json::{Value, json};

#[cfg(feature = "storage")]
use super::ReadOfFiles;
use super::made_files::FileMaker;
use super::random_lists::{a_file, a_start, made};
#[cfg(feature = "storage")]
use super::stored_read::{PARTS, StoredRead};
use super::{Files, start_of};
use crate::capture::limits::Limits;
use crate::event::position::EventPosition;
use crate::partition::files_error::FilesError;
use crate::partition::first_checkpoint::FirstCheckpoint;
use crate::partition::resume::{Reference, Resume, Side};
use crate::partition::{FilesRead, Item, Start};
use crate::{CaptureErrorKind, ReadError, Timestamp};

/// What a case says of the checkpoint right in front of the first event, or at the end if none comes.
pub(crate) fn first_checkpoint_of(asked: &Value) -> Option<Start> {
    let checkpoint = &asked["first_checkpoint"];
    if *checkpoint == asked["start"] {
        return Some(start_of(asked));
    }
    (!checkpoint.is_null()).then(|| start_of(&json!({ "start": checkpoint })))
}

/// What the step gives in a case, before anything has come out.
pub(crate) fn what_the_step_gives(asked: &Value) -> Option<Start> {
    if asked["start"] != "newest" {
        return Some(start_of(asked));
    }
    match first_checkpoint_of(asked) {
        // The partition never had an event. This one has come since.
        Some(Start::Resume(Resume { side: Side::At, .. })) => Some(Start::Earliest),
        other => other,
    }
}

/// The start of a read that goes on from this event, which the program hasn't had.
pub(crate) fn from(side: Side, number: i64, time: i64, offset: &str) -> Start {
    Start::Resume(Resume {
        event: Reference {
            position: EventPosition {
                sequence_number: number,
                enqueued_time: Timestamp::new(time),
            },
            offset: offset.to_owned(),
        },
        side,
        past_unreadable: false,
    })
}

pub(crate) const BEHIND: Side = Side::After { merge_time: None };

/// What the program gets to see of each item, and the error.
fn stream(read: &mut impl Iterator<Item = Result<Item, FilesError>>) -> Vec<String> {
    read.map(|item| match item {
        Ok(Item::Events(events)) => {
            let events = events.events();
            events
                .map(|event| format!("{} {:?} ", event.sequence_number(), event.merge_time()))
                .collect()
        }
        Ok(Item::Gap(gap)) => format!("{gap:?}"),
        Err(error) => format!("{error:?}"),
    })
    .collect()
}

/// The checkpoint behind the last event of these files, if none of them has a fault.
fn end_of(files: &[Value]) -> Option<Start> {
    let blocks = files.iter().flat_map(|file| file["blocks"].as_array());
    let last = blocks
        .flatten()
        .flat_map(|block| block.as_array())
        .flatten()
        .last();
    let Some(last) = last else {
        return Some(Start::Earliest);
    };
    let (number, offset) = (last[0].as_i64().unwrap(), last[2].as_str().unwrap());
    let time = last[1].as_i64().filter(|_| !offset.is_empty())?;
    Some(from(BEHIND, number, time, offset))
}

proptest! {
    #![proptest_config(ProptestConfig::with_cases(4_000))]

    /// From any start, over any list of files.
    #[test]
    fn the_step_changes_nothing_in_a_read_of_files(
        files in vec(a_file(), 0..6),
        start in a_start(),
    ) {
        let maker = FileMaker::new();
        let files = Files::with_states(made(&files).iter().map(|file| maker.make(file)));
        let listed = files.listed();
        let begins = || FilesRead::new(&listed, start.clone(), Limits::default());

        let mut without = begins();
        let whole = stream(&mut without);
        let mut read = begins();
        let step = read.finds_the_first_checkpoint().map(Option::<&Start>::cloned);
        let step = step.map_err(|error| format!("{error:?}"));
        let rest = stream(&mut read);
        match &step {
            Ok(given) => {
                prop_assert_eq!(&rest, &whole);
                let expected = (start != Start::Newest).then_some(&start);
                prop_assert!(start == Start::Newest || given.as_ref() == expected);
            }
            // It comes once, and nothing else does.
            Err(error) => {
                prop_assert_eq!(&start, &Start::Newest);
                prop_assert!(rest.is_empty());
                prop_assert_eq!(&[error.clone()][..], &whole);
                prop_assert_eq!(read.first_checkpoint(), None);
                prop_assert!(matches!(read.finds_the_first_checkpoint(), Ok(None)));
            }
        }
        prop_assert_eq!(read.first_checkpoint(), without.first_checkpoint());
        #[cfg(feature = "storage")]
        for part in PARTS {
            let mut read = StoredRead::new(&files, part, start.clone(), Limits::default());
            match read.finds_the_first_checkpoint() {
                Ok(given) => prop_assert!(given == step.clone().unwrap()),
                Err(error) => prop_assert_eq!(&format!("{error:?}"), step.as_ref().unwrap_err()),
            }
            prop_assert_eq!(stream(&mut read), rest.clone());
            prop_assert!(read.first_checkpoint().as_ref() == without.first_checkpoint());
        }
    }

    #[test]
    fn at_the_newest_event_the_step_names_the_last_one_of_the_files(
        files in vec(a_file(), 0..6),
    ) {
        let maker = FileMaker::new();
        let mut files = made(&files);
        for file in &mut files {
            file["fault"] = Value::Null;
        }
        let made = Files::with_states(files.iter().map(|file| maker.make(file)));
        let listed = made.listed();
        let mut read = FilesRead::new(&listed, Start::Newest, Limits::default());
        prop_assert_eq!(read.first_checkpoint(), None, "nobody has looked yet");
        let end = end_of(&files);
        prop_assert_eq!(read.finds_the_first_checkpoint().unwrap(), end.as_ref());
    }
}

/// The last event of the files can't be named without its offset, whatever those before it have.
#[test]
fn an_end_without_a_usable_offset_gives_no_checkpoint() {
    let maker = FileMaker::new();
    let file = json!({ "blocks": [[[1, 1_000, "1"]], [[2, 2_000, ""]]], "fault": null });
    let files = Files::with_states([maker.make(&file)]);
    let listed = files.listed();
    let mut read = FilesRead::new(&listed, Start::Newest, Limits::default());
    assert!(matches!(read.finds_the_first_checkpoint(), Ok(None)));
    assert!(read.next().is_none());
}

/// A program can hold the first batch back, and ask for the place in front of it.
#[test]
fn the_checkpoint_stays_at_the_first_event_once_that_has_come_out() {
    let maker = FileMaker::new();
    let file = json!({ "blocks": [[[1, 1_000, "a"]], [[2, 2_000, "b"]]], "fault": null });
    let files = Files::with_states([maker.make(&file)]);
    let listed = files.listed();
    let mut read = FilesRead::new(&listed, Start::Earliest, Limits::default());
    assert_eq!(read.first_checkpoint(), Some(&Start::Earliest));
    let first = from(Side::At, 1, 1_000, "a");
    for _ in 0..2 {
        assert!(matches!(read.next(), Some(Ok(Item::Events(_)))));
        assert_eq!(read.first_checkpoint(), Some(&first));
    }
    assert!(read.next().is_none());
    assert_eq!(read.first_checkpoint(), Some(&first));
}

#[test]
fn without_memory_for_the_first_checkpoint_the_read_of_files_ends() {
    let maker = FileMaker::new();
    let file = json!({ "blocks": [[[1, 1_000, "a"]], [[2, 2_000, "b"]]], "fault": null });
    let files = Files::with_states([maker.make(&file)]);
    let listed = files.listed();
    let mut read = FilesRead::new(&listed, Start::Earliest, Limits::default());
    read.has_no_memory_for_the_first_checkpoint();
    assert!(matches!(
        read.next(),
        Some(Err(FilesError::Read(ReadError::OutOfMemory)))
    ));
    assert!(read.next().is_none());
    assert_eq!(read.first_checkpoint(), Some(&Start::Earliest));

    // Behind a gap item, nothing is copied.
    let mut read = FilesRead::new(&listed, Start::AtNumber(0), Limits::default());
    read.has_no_memory_for_the_first_checkpoint();
    assert!(matches!(read.next(), Some(Ok(Item::Gap(_)))));
    assert!(matches!(read.next(), Some(Ok(Item::Events(_)))));
    assert_eq!(read.first_checkpoint(), Some(&Start::AtNumber(0)));
}

/// The block holds a number that doesn't rise. That shows that the partition may have another history, and the program has had no event before it.
#[test]
fn without_memory_for_the_first_checkpoint_a_number_that_does_not_rise_comes() {
    let maker = FileMaker::new();
    let file =
        json!({ "blocks": [[[5, 1_000, "a"], [4, 2_000, "b"]], [[6, 3_000, "c"]]], "fault": null });
    let next = json!({ "blocks": [[[7, 4_000, "d"]]], "fault": null });
    let files = Files::with_states([maker.make(&file), maker.make(&next)]);
    let listed = files.listed();
    let mut read = FilesRead::new(&listed, Start::Earliest, Limits::default());
    read.has_no_memory_for_the_first_checkpoint();
    let Some(Err(FilesError::Read(ReadError::Capture(error)))) = read.next() else {
        panic!("no error of a file");
    };
    assert_eq!(error.kind(), CaptureErrorKind::SequenceNumberNotRising);
    assert_eq!(error.last_sequence_number(), None);
    assert!(read.next().is_none());
}

/// An offset can be any text. The message leaves the words out, or a failure would show what it is about.
#[test]
fn the_words_of_a_start_leave_its_offset_out() {
    let offset = "any-text";
    for start in [
        Start::AtOffset {
            offset: offset.to_owned(),
            sequence_number: Some(7),
        },
        Start::AfterOffset {
            offset: offset.to_owned(),
            sequence_number: Some(7),
        },
        from(Side::At, 7, 1_000, offset),
    ] {
        let words = format!("{:?}", FirstCheckpoint::of(start));
        assert!(words.contains('7') && !words.contains(offset));
    }
}

#[cfg(feature = "storage")]
mod of_files_and_hub {
    use std::time::Duration;

    use tokio::time::{Instant, timeout};

    use super::super::joined_number_tests::{ANSWER_TIME, SECOND, Stage, TIMES};
    use super::*;
    use crate::live::hub_question::NoRange;
    use crate::live::live_read::{LiveReadError, OffsetStart};
    use crate::live::number_start::SoughtStart;
    use crate::live::tests::hub_question_tests::a_panic;
    use crate::live::tests::messages::{message, message_with, time_of};
    use crate::live::tests::stand_in::questions::range_at;
    use crate::partition::joined_read::{JoinedRead, JoinedReadError};
    use crate::question::PartitionRange;

    fn event(side: Side, number: i64) -> Option<Start> {
        Some(from(side, number, time_of(number), &number.to_string()))
    }

    fn file(numbers: &[i64]) -> Value {
        let events = numbers.iter();
        let events: Vec<_> = events
            .map(|number| json!([number, time_of(*number), number.to_string()]))
            .collect();
        json!({ "blocks": [events], "fault": null })
    }

    /// The files hold 1 to 3, and the hub 0 to 4.
    fn newest() -> Stage {
        Stage::reads([file(&[1, 2, 3])], [0, 4], |later, hub, access| {
            JoinedRead::at_the_newest(later, hub, 10, TIMES, access)
        })
    }

    async fn step(stage: &mut Stage) -> Result<Option<Start>, JoinedReadError> {
        let given = stage.read.finds_the_first_checkpoint().await;
        given.map(Option::<&Start>::cloned)
    }

    /// The two events that come between the step and the first request for an item belong to the read.
    #[tokio::test(start_paused = true)]
    async fn the_read_begins_by_the_answer_that_the_step_has_had() {
        let mut stage = newest();
        assert_eq!(stage.read.first_checkpoint(), None);
        assert_eq!(step(&mut stage).await.unwrap(), event(BEHIND, 4));
        assert_eq!((stage.hub.questions(), stage.hub.openings()), (1, 0));
        for number in [5, 6] {
            stage.hub.gets(number, message(number));
        }
        assert_eq!(stage.now().await, "5l 6l ");
        assert_eq!((stage.hub.questions(), stage.hub.openings()), (1, 1));
        assert_eq!(stage.read.first_checkpoint(), event(BEHIND, 4).as_ref());
    }

    /// The program has never asked for the step, and gives its wait for an item up.
    #[tokio::test(start_paused = true)]
    async fn on_a_quiet_partition_the_place_is_known_without_the_step() {
        let mut stage = newest();
        assert_eq!(stage.waits(SECOND * 3).await, "");
        assert_eq!(stage.read.first_checkpoint(), event(BEHIND, 4).as_ref());
        assert_eq!(step(&mut stage).await.unwrap(), event(BEHIND, 4));
        assert_eq!(stage.hub.questions(), 1);
    }

    #[tokio::test(start_paused = true)]
    async fn a_step_that_is_given_up_goes_on_in_the_time_that_is_left() {
        let begun = Instant::now();
        let mut stage = newest();
        stage.hub.answers_no_question();
        assert!(timeout(SECOND * 3, step(&mut stage)).await.is_err());
        assert_eq!(stage.read.first_checkpoint(), None);
        // A request for an item takes the same question up, and then the step does again.
        assert_eq!(stage.waits(SECOND * 3).await, "");
        let error = step(&mut stage).await.unwrap_err();
        assert!(matches!(error, JoinedReadError::Hub(_)));
        assert_eq!(begun.elapsed(), ANSWER_TIME);
        assert_eq!((stage.hub.questions(), stage.hub.openings()), (1, 0));
    }

    #[tokio::test(start_paused = true)]
    async fn an_error_of_the_step_comes_once() {
        for is_in_the_step in [true, false] {
            let mut stage = newest();
            stage.hub.is_told_to_say([Err(NoRange::RightRefused)]);
            if is_in_the_step {
                assert!(step(&mut stage).await.is_err());
            } else {
                assert!(matches!(stage.read.next().await, Some(Err(_))));
            }
            assert!(stage.read.next().await.is_none(), "{is_in_the_step}");
            assert!(matches!(step(&mut stage).await, Ok(None)));
            assert_eq!(stage.read.first_checkpoint(), None);
        }
    }

    /// Decision 0161, point 1. The place is known, so the error waits for whoever wants an item.
    #[tokio::test(start_paused = true)]
    async fn behind_the_highest_number_the_step_gives_the_place_and_the_first_item_the_error() {
        let mut stage = newest();
        stage.hub.is_told_to_say([range_at(0, i64::MAX, 7_000)]);
        let place = Some(from(BEHIND, i64::MAX, 7_000, "secret"));
        assert_eq!(step(&mut stage).await.unwrap(), place);
        assert!(matches!(
            stage.read.next().await,
            Some(Err(JoinedReadError::Hub(_)))
        ));
        assert!(stage.read.next().await.is_none());
        assert_eq!(stage.read.first_checkpoint(), place.as_ref());
        assert_eq!((stage.hub.questions(), stage.hub.openings()), (1, 0));
    }

    #[tokio::test(start_paused = true)]
    async fn on_an_empty_partition_the_first_event_takes_the_place_of_the_earliest_start() {
        let mut stage = Stage::reads([file(&[])], [0, -1], |later, hub, access| {
            JoinedRead::at_the_newest(later, hub, 10, TIMES, access)
        });
        stage
            .hub
            .is_told_to_say([Ok(PartitionRange::NeverHadAnEvent)]);
        assert_eq!(step(&mut stage).await.unwrap(), Some(Start::Earliest));
        assert_eq!(stage.now().await, "");
        assert_eq!(stage.read.first_checkpoint(), Some(&Start::Earliest));
        stage.hub.gets(0, message(0));
        assert_eq!(stage.now().await, "0l ");
        assert_eq!(stage.read.first_checkpoint(), event(Side::At, 0).as_ref());
    }

    /// Memory runs out only once the partition is known to be empty. So it is lacking for the first event that comes after that.
    #[tokio::test(start_paused = true)]
    async fn on_an_empty_partition_the_first_event_needs_memory_for_its_checkpoint() {
        let mut stage = Stage::reads([file(&[])], [0, -1], |later, hub, access| {
            JoinedRead::at_the_newest(later, hub, 10, TIMES, access)
        });
        stage
            .hub
            .is_told_to_say([Ok(PartitionRange::NeverHadAnEvent)]);
        assert_eq!(step(&mut stage).await.unwrap(), Some(Start::Earliest));
        stage.read.has_no_memory_for_the_first_checkpoint();
        assert_eq!(stage.now().await, "");
        stage.hub.gets(0, message(0));
        assert_eq!(stage.now().await, "files");
        assert!(matches!(
            stage.error,
            Some(JoinedReadError::Files(FilesError::Read(
                ReadError::OutOfMemory
            )))
        ));
        assert!(stage.read.next().await.is_none());
        assert_eq!(stage.read.first_checkpoint(), Some(&Start::Earliest));
    }

    /// The question goes on, and its answer counts for whoever asks next.
    #[tokio::test(start_paused = true)]
    async fn an_answer_behind_a_step_that_was_given_up_is_the_place() {
        for asks_for_the_step in [true, false] {
            let mut stage = newest();
            stage.hub.answers_no_question();
            assert!(timeout(SECOND * 3, step(&mut stage)).await.is_err());
            stage.hub.answers_questions();
            for number in [5, 6] {
                stage.hub.gets(number, message(number));
            }
            if asks_for_the_step {
                assert_eq!(step(&mut stage).await.unwrap(), event(BEHIND, 4));
                assert_eq!(stage.hub.openings(), 0);
            }
            assert_eq!(stage.now().await, "5l 6l ", "{asks_for_the_step}");
            assert_eq!(stage.read.first_checkpoint(), event(BEHIND, 4).as_ref());
            assert_eq!((stage.hub.questions(), stage.hub.openings()), (1, 1));
        }
    }

    /// The files hold 3 to 6, and the hub the events from this one on to 7. Its 7 can have the offset of 5.
    fn behind_the_offset_of_five(oldest: i64, has_another: bool) -> Stage {
        let files = [file(&[3, 4]), file(&[5]), file(&[6])];
        Stage::reads(files, [oldest, 7], |later, hub, access| {
            if has_another {
                hub.holds_another(7, message_with(7, time_of(7), "5"));
                hub.had_offset(7, "5");
            }
            let start = OffsetStart::after("5".to_owned(), Some(5));
            JoinedRead::at_an_offset(later, start, hub, 10, TIMES, access)
        })
    }

    /// The hub has the event with the offset, and the files are still to be looked at. Or they have it, and their next block is still to come.
    #[tokio::test(start_paused = true)]
    async fn behind_an_offset_the_place_is_known_while_the_files_are_waited_for() {
        // The third time, the hub has another event under the offset. That one is never the place.
        for (oldest, other) in [(0, false), (7, false), (7, true)] {
            let given = Start::AfterOffset {
                offset: "5".to_owned(),
                sequence_number: Some(5),
            };
            let mut known = None;
            for answered in 0.. {
                let mut stage = behind_the_offset_of_five(oldest, other);
                stage.shelf.answers_so_many_fetches(answered);
                if !stage.now().await.is_empty() {
                    break;
                }
                if stage.read.first_checkpoint() != event(BEHIND, 5).as_ref() {
                    assert_eq!(known, None, "{oldest}: it stays once it is known");
                    assert_eq!(stage.read.first_checkpoint(), Some(&given));
                    continue;
                }
                known.get_or_insert(answered);
                assert_eq!(step(&mut stage).await.unwrap(), event(BEHIND, 5));
                stage.shelf.fails();
                assert_eq!(stage.now().await, "storage");
                assert_eq!(stage.read.first_checkpoint(), event(BEHIND, 5).as_ref());
            }
            let at_once = oldest == 0;
            assert!(
                known.is_some_and(|known| (known == 0) == at_once),
                "{oldest}"
            );
        }
    }

    /// The files' block is split in front of 8, since the hub has shown 7. What is behind the split goes too.
    #[tokio::test(start_paused = true)]
    async fn without_memory_for_the_first_checkpoint_nothing_comes_behind_the_error() {
        let begins = || {
            Stage::reads([file(&[5, 6, 8])], [7, 8], |later, hub, access| {
                JoinedRead::new(later, hub, 10, TIMES, access)
            })
        };
        let whole = begins().now().await;
        assert!(
            whole.starts_with("5f 6f known-event-missing[6..8] 8f "),
            "{whole}"
        );
        let mut stage = begins();
        stage.read.has_no_memory_for_the_first_checkpoint();
        assert!(matches!(
            stage.read.next().await,
            Some(Err(JoinedReadError::Files(_)))
        ));
        for _ in 0..3 {
            assert!(stage.read.next().await.is_none());
        }
        assert_eq!(stage.read.first_checkpoint(), Some(&Start::Earliest));
    }

    /// The strategy has panicked at a question before the first event came out. That comes, and not the lack of memory. The read of the hub still holds it then.
    #[tokio::test(start_paused = true)]
    async fn a_failure_from_before_goes_before_the_lack_of_memory() {
        for lacks_memory in [false, true] {
            let mut stage = Stage::reads([file(&[])], [0, 4], |later, hub, access| {
                let start = SoughtStart::at(Some(5)).unwrap();
                JoinedRead::at_a_number(later, start, hub, 10, TIMES, access)
            });
            assert_eq!(stage.now().await, "");
            stage.hub.answers_no_question();
            assert_eq!(stage.waits(SECOND * 61).await, "");
            let (failure, panic) = a_panic();
            stage.hub.is_told_to_say([Err(failure)]);
            stage.hub.answers_questions();
            stage.hub.gets(7, message(7));
            if lacks_memory {
                stage.read.has_no_memory_for_the_first_checkpoint();
            } else {
                assert!(matches!(stage.read.next().await, Some(Ok(_))));
            }
            let Some(Err(JoinedReadError::Hub(error))) = stage.read.next().await else {
                panic!("no error of the hub's read");
            };
            assert!(matches!(error, LiveReadError::StrategyPanicked(this) if this == panic));
            assert!(stage.read.next().await.is_none());
        }
    }

    /// The question has failed for a lack of memory. The events that are in hand don't come out, so no error may name one of them as the last that the program has had.
    #[tokio::test(start_paused = true)]
    async fn of_two_lacks_of_memory_the_one_without_a_number_comes() {
        let mut stage = Stage::reads([file(&[])], [0, 4], |later, hub, access| {
            let start = SoughtStart::at(Some(5)).unwrap();
            JoinedRead::at_a_number(later, start, hub, 10, TIMES, access)
        });
        assert_eq!(stage.now().await, "");
        stage.hub.answers_no_question();
        assert_eq!(stage.waits(SECOND * 61).await, "");
        stage.hub.is_told_to_say([Err(NoRange::OutOfMemory)]);
        stage.hub.answers_questions();
        stage.hub.gets(7, message(7));
        stage.read.has_no_memory_for_the_first_checkpoint();
        assert!(matches!(
            stage.read.next().await,
            Some(Err(JoinedReadError::Files(FilesError::Read(
                ReadError::OutOfMemory
            ))))
        ));
        assert!(stage.read.next().await.is_none());
    }

    /// A read of files and hub keeps the checkpoint of the hub's read, which then needs no memory for it.
    #[test]
    fn a_checkpoint_that_is_kept_elsewhere_is_not_copied() {
        let mut inner = FirstCheckpoint::of(Start::Earliest);
        assert_eq!(inner.take().start(), Some(&Start::Earliest));
        inner.lacks_memory = true;
        let event = Reference {
            position: EventPosition {
                sequence_number: 5,
                enqueued_time: Timestamp::new(time_of(5)),
            },
            offset: "5".to_owned(),
        };
        assert!(inner.is_behind_a_copy_of(&event).is_ok());
        assert_eq!(inner.start(), None);
    }

    #[tokio::test(start_paused = true)]
    async fn without_memory_for_the_event_behind_which_it_begins_the_read_ends() {
        for oldest in [0, 7] {
            let mut stage = behind_the_offset_of_five(oldest, false);
            stage.read.has_no_memory_for_the_first_checkpoint();
            assert_eq!(stage.now().await, "files", "{oldest}");
            assert!(matches!(
                stage.error,
                Some(JoinedReadError::Files(FilesError::Read(
                    ReadError::OutOfMemory
                )))
            ));
            assert!(stage.read.next().await.is_none());
        }
    }

    /// Nothing follows for a while. Either source can be the one that has the event.
    #[tokio::test(start_paused = true)]
    async fn behind_an_offset_the_place_is_known_before_an_event_comes() {
        for (files, [oldest, newest]) in
            [(vec![2], [0, 3]), (vec![2, 3], [4, 3]), (vec![3], [0, 3])]
        {
            let mut stage = Stage::reads([file(&files)], [oldest, newest], |later, hub, access| {
                let start = OffsetStart::after("3".to_owned(), None);
                JoinedRead::at_an_offset(later, start, hub, 10, TIMES, access)
            });
            let given = Start::AfterOffset {
                offset: "3".to_owned(),
                sequence_number: None,
            };
            assert_eq!(step(&mut stage).await.unwrap(), Some(given));
            assert_eq!(stage.hub.openings(), 0);
            assert_eq!(stage.waits(Duration::from_secs(20)).await, "", "{files:?}");
            assert_eq!(stage.read.first_checkpoint(), event(BEHIND, 3).as_ref());
            stage.hub.gets(4, message(4));
            let words = stage.waits(SECOND * 90).await;
            assert!(words.ends_with("4l "), "{files:?}: {words}");
            assert_eq!(stage.read.first_checkpoint(), event(BEHIND, 3).as_ref());
        }
    }
}
