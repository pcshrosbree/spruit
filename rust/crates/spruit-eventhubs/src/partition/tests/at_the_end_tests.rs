//! What a read of files and hub does once its files have run out: which files it takes from a later list, when it looks at the hub, and when it ends. The rules on
//! time have their own tests, and so has the rule which files are new.
//!
//! The files end with event 5 in most of these tests. If a test doesn't say otherwise, a checkpoint names that event, and the program has had it.

use std::time::Duration;

use serde_json::{Value, json};
use tokio::time::Instant;

use super::joined_checkpoint_tests::{
    AFTER, AT, checkpoint, file, hidden, numbers, reads, reads_behind,
};
use super::joined_number_tests::{ANSWER_TIME, SECOND, Stage, TIMES, without_a_time, written};
use super::made_files::FileMaker;
use crate::live::hub::{EndingKind, Step};
use crate::live::hub_question::NoRange;
use crate::live::hub_tries::HubAccess;
use crate::live::live_read::LiveReadError;
use crate::live::tests::hub_question_tests::a_panic;
use crate::live::tests::messages::{message, message_with, time_of};
use crate::live::tests::stand_in::questions::{range, range_at};
use crate::live::tests::strategies::Call;
use crate::partition::joined_read::{JoinedItem, JoinedRead, JoinedReadError};
use crate::partition::listed_file::Unavailable;
use crate::question::PartitionRange;

const SILENCE: Duration = TIMES.waits.silence;
/// Longer than the silence of the files, with all the checks in between.
const LONG: Duration = Duration::from_secs(90);
/// It is over then, if the hub is silent. No file is listed meanwhile.
const FIRST_CHECK: Duration = Duration::from_secs(11);

fn made(file: &Value) -> Result<Vec<u8>, Unavailable> {
    FileMaker::new().make(file)
}

pub(super) fn with(them: &[i64]) -> Result<Vec<u8>, Unavailable> {
    made(&numbers(them))
}

/// What the stream gives for that once the files have been silent. No event has come before, so there is no mode change.
const LOST: &str = "live-position-missing[5..7] 7l 8l ";

/// The hub lacks event 5 and has 7 and 8. So the first check finds 7, and no other one comes.
fn behind_a_later_event() -> Stage {
    reads(AFTER, [numbers(&[4, 5])], [7, 8])
}

/// The hub had 5 as its last event, and has removed it.
fn behind_a_quiet_hub() -> Stage {
    reads(AFTER, [numbers(&[4, 5])], [6, 5])
}

// New files.

#[tokio::test(start_paused = true)]
async fn a_file_that_has_come_since_the_list_goes_before_the_hub() {
    let mut stage = reads(AFTER, [numbers(&[4, 5])], [0, 8]);
    stage.shelf.gets(with(&[6]));
    assert_eq!(stage.now().await, "6f live-at-6 7l 8l ");
    assert_eq!(
        (stage.shelf.fetched_later().len(), stage.hub.openings()),
        (1, 1)
    );
}

#[tokio::test(start_paused = true)]
async fn a_file_with_the_event_that_a_check_has_found_leads_to_the_hub() {
    let mut stage = behind_a_later_event();
    assert_eq!(stage.waits(5 * SECOND).await, "");
    stage.shelf.gets(with(&[6, 7]));
    assert_eq!(stage.waits(SECOND).await, "6f 7f live-at-7 8l ");
    assert_eq!(stage.hub.openings(), 2);
}

/// Files without events, and one that the read comes to only behind them.
#[tokio::test(start_paused = true)]
async fn an_empty_file_is_passed_over_and_read_once() {
    let mut stage = behind_a_later_event();
    let empty = || made(&json!({ "blocks": [[]], "fault": null }));
    stage.shelf.gets(empty());
    assert_eq!(stage.waits(5 * SECOND).await, "");
    assert_eq!(stage.shelf.fetched_later(), ["20.avro"]);
    stage.shelf.gets(empty());
    stage.shelf.gets(with(&[6, 7, 8]));
    assert_eq!(stage.waits(SECOND).await, "6f 7f 8f live-at-8 ");
    assert_eq!(
        stage.shelf.fetched_later(),
        ["20.avro", "30.avro", "40.avro"]
    );
    assert!(stage.shelf.asked_once_for_later_ones());
}

/// Each is fetched only once the events of the one before have come out.
#[tokio::test(start_paused = true)]
async fn many_new_files_are_fetched_one_by_one() {
    let mut stage = reads(AFTER, [numbers(&[4, 5])], [105, 105]);
    for number in 6..=105 {
        stage.shelf.gets(with(&[number]));
    }
    for count in 1..=100 {
        let next = stage.read.next().await;
        assert!(matches!(next, Some(Ok(_))), "{next:?}");
        assert_eq!(stage.shelf.fetched_later().len(), count);
    }
    assert!(stage.shelf.asked_once_for_later_ones());
    assert_eq!(stage.shelf.listings(), 1);
    assert_eq!(stage.now().await, "live-at-105 ");
}

#[tokio::test(start_paused = true)]
async fn a_hole_before_a_new_file_gives_an_item() {
    let mut stage = reads(AFTER, [numbers(&[4, 5])], [7, 7]);
    stage.shelf.gets(with(&[7]));
    let words = stage.now().await;
    assert_eq!(words, "files-continuity-unproven[5..7] 7f live-at-7 ");
}

/// An event before the last one was later than all that follow.
#[tokio::test(start_paused = true)]
async fn the_merge_time_goes_on_into_new_files() {
    let latest = time_of(100);
    let side = crate::partition::resume::Side::After {
        merge_time: Some(latest),
    };
    let mut stage = reads(side, [numbers(&[4, 5])], [6, 5]);
    stage.shelf.gets(with(&[6]));
    let next = stage.read.next().await.unwrap().unwrap();
    let crate::partition::joined_read::JoinedItem::Events { events, .. } = next else {
        panic!("event 6 follows");
    };
    let times: Vec<_> = events.events().map(|event| event.merge_time()).collect();
    assert_eq!(times, [crate::Timestamp::new(latest)]);
}

#[tokio::test(start_paused = true)]
async fn a_file_that_goes_past_the_found_event_brings_an_item() {
    let mut stage = behind_a_later_event();
    assert_eq!(stage.waits(5 * SECOND).await, "");
    stage.shelf.gets(with(&[6, 8]));
    let expected = "6f known-event-missing[6..8] 8f live-at-8 ";
    assert_eq!(stage.waits(SECOND).await, expected);
}

/// The read knows of 7 from its start, and a check finds 8. A file has the one, and goes past the other.
#[tokio::test(start_paused = true)]
async fn the_event_of_a_check_is_remembered_beside_that_of_the_start() {
    for (last, expected) in [
        (&[7, 9][..], "7f known-event-missing[7..9] 9f live-at-9 "),
        (&[8, 9], "known-event-missing[6..8] 8f 9f live-at-9 "),
    ] {
        // The files don't hold the checkpoint's event. So the hub is looked at, and has 7 as its first one.
        let mut stage = reads(AFTER, [numbers(&[6])], [7, 9]);
        has_the_item_and_an_event(&mut stage).await;
        stage.hub.removes_up_to(7);
        assert_eq!(stage.now().await, "");
        assert_eq!(stage.hub.openings(), 2);
        stage.shelf.gets(with(last));
        assert_eq!(stage.waits(SECOND).await, expected, "{last:?}");
    }
}

/// The time of the found event can't be used. Its number is enough to wait for it, and to say that it is missing.
#[tokio::test(start_paused = true)]
async fn a_found_event_without_a_usable_time_counts_by_its_number() {
    for (numbers_of_the_file, expected) in [
        (&[6, 7][..], "6f 7f live-at-7 8l "),
        (&[6, 8], "6f known-event-missing[6..8] 8f live-at-8 "),
    ] {
        let mut stage = behind_a_later_event();
        stage.hub.holds_another(7, without_a_time(7));
        assert_eq!(stage.waits(5 * SECOND).await, "");
        stage.hub.holds_another(7, message(7));
        stage.shelf.gets(with(numbers_of_the_file));
        assert_eq!(stage.waits(SECOND).await, expected);
    }
}

// Files that stay out, or that can't be had.

#[tokio::test(start_paused = true)]
async fn a_late_file_and_another_version_of_the_last_one_stay_out() {
    let mut stage = reads(AT, [numbers(&[4]), numbers(&[5])], [6, 5]);
    assert_eq!(stage.now().await, "5f ");
    stage.shelf.puts(5, 0, with(&[3]));
    stage.shelf.puts(20, 1, with(&[5, 6]));
    assert_eq!(stage.waits(FIRST_CHECK * 2).await, "");
    assert!(stage.shelf.fetched_later().is_empty());
    assert_eq!(stage.read.files_that_stay_out(), 2);
    // The same for a file that has come since.
    stage.hub.has_had(6, &message(6));
    stage.shelf.gets(with(&[6]));
    // A look at the hub can be under way each time.
    assert_eq!(stage.waits(FIRST_CHECK * 2).await, "6f ");
    stage.shelf.puts(30, 1, with(&[6, 7]));
    assert_eq!(stage.waits(FIRST_CHECK * 2).await, "");
    assert_eq!(stage.read.files_that_stay_out(), 3);
}

/// The new version could hold events that the read hasn't seen. A new read searches it.
#[tokio::test(start_paused = true)]
async fn a_change_of_the_checkpoints_file_before_the_first_event_ends_the_read() {
    let mut stage = behind_a_quiet_hub();
    assert_eq!(stage.waits(FIRST_CHECK).await, "");
    stage.shelf.puts(10, 1, with(&[4, 5, 6]));
    assert_eq!(stage.waits(SECOND).await, "files");
    assert!(stage.error().contains("10.avro"), "{}", stage.error());
}

#[tokio::test(start_paused = true)]
async fn a_new_file_that_cannot_be_read_ends_the_read_behind_the_events_before_it() {
    for content in [
        Err(Unavailable::Gone),
        Err(Unavailable::InArchiveTier),
        Ok(b"no Capture file".to_vec()),
    ] {
        let mut stage = behind_a_quiet_hub();
        stage.shelf.gets(with(&[6]));
        stage.shelf.gets(content);
        assert_eq!(stage.now().await, "6f files");
        assert!(stage.error().contains("30.avro"), "{}", stage.error());
        assert_eq!(stage.hub.still_open(), 0);
    }
}

#[tokio::test(start_paused = true)]
async fn a_listing_that_fails_for_good_ends_the_read() {
    let mut stage = behind_a_quiet_hub();
    assert_eq!(stage.waits(FIRST_CHECK).await, "");
    stage.shelf.fails();
    assert_eq!(stage.waits(SECOND).await, "storage");
}

#[tokio::test(start_paused = true)]
async fn a_new_file_that_cannot_be_fetched_ends_the_read() {
    let mut stage = behind_a_quiet_hub();
    stage.shelf.gets(with(&[6]));
    stage.shelf.answers_for_so_many_later_files(0);
    assert_eq!(stage.now().await, "");
    stage.shelf.fails();
    assert_eq!(stage.now().await, "storage");
}

/// Each second is a call that the program drops.
#[tokio::test(start_paused = true)]
async fn a_listing_and_a_fetch_go_on_over_dropped_calls() {
    let mut stage = behind_a_quiet_hub();
    stage.shelf.is_silent(true);
    for _ in 0..5 {
        assert_eq!(stage.waits(SECOND).await, "");
    }
    assert_eq!((stage.shelf.listings(), stage.hub.openings()), (1, 0));
    stage.shelf.gets(with(&[6]));
    stage.hub.has_given(6);
    // The list comes, and the fetch gets no answer.
    stage.shelf.answers_for_so_many_later_files(0);
    stage.shelf.is_silent(false);
    for _ in 0..5 {
        assert_eq!(stage.waits(SECOND).await, "");
    }
    stage.shelf.answers_for_so_many_later_files(1);
    assert_eq!(stage.waits(SECOND / 2).await, "6f ");
    assert_eq!(stage.shelf.fetched_later(), ["20.avro"]);
    assert!(stage.shelf.asked_once_for_later_ones());
}

/// The read has an error to give, and looks in the next file for the place where a new one can start.
#[tokio::test(start_paused = true)]
async fn if_that_search_cannot_fetch_a_file_the_first_error_stands() {
    let mut stage = behind_a_quiet_hub();
    let event = json!([6, time_of(6), "6"]);
    stage.shelf.gets(made(
        &json!({ "blocks": [[event]], "fault": "bad-sync-marker" }),
    ));
    stage.shelf.gets(with(&[9]));
    stage.shelf.answers_for_so_many_later_files(1);
    assert_eq!(stage.now().await, "6f ");
    assert_eq!(stage.shelf.fetched_later(), ["20.avro", "30.avro"]);
    stage.shelf.fails();
    assert_eq!(stage.now().await, "files");
    assert!(stage.error().contains("20.avro"), "{}", stage.error());
}

// The hub.

/// The checks stop, and the lists go on.
#[tokio::test(start_paused = true)]
async fn behind_a_found_event_the_read_goes_live_once_the_silence_is_over() {
    let mut stage = behind_a_later_event();
    assert_eq!(stage.waits(SILENCE - SECOND).await, "");
    assert_eq!((stage.hub.openings(), stage.hub.still_open()), (1, 0));
    assert!(stage.shelf.listings() >= 29);
    assert_eq!(stage.waits(SECOND).await, LOST);
    assert_eq!((stage.hub.openings(), stage.hub.still_open()), (2, 1));
}

/// A program that is away for an hour hasn't waited.
#[tokio::test(start_paused = true)]
async fn the_silence_counts_only_while_the_program_waits() {
    let mut stage = behind_a_later_event();
    assert_eq!(stage.waits(SILENCE / 2).await, "");
    tokio::time::advance(Duration::from_secs(3_600)).await;
    assert_eq!(stage.waits(SILENCE / 2 - SECOND).await, "");
    assert_eq!(stage.waits(SECOND).await, LOST);
}

/// Storage gives no answer for longer than the silence. That isn't Capture's doing.
#[tokio::test(start_paused = true)]
async fn the_silence_pauses_during_a_request_to_storage() {
    let mut stage = behind_a_later_event();
    assert_eq!(stage.waits(SILENCE / 2).await, "");
    stage.shelf.is_silent(true);
    assert_eq!(stage.waits(SILENCE * 2).await, "");
    stage.shelf.is_silent(false);
    assert_eq!(stage.waits(SILENCE / 2 - SECOND * 2).await, "");
    assert_eq!(stage.waits(SECOND * 2).await, LOST);
}

#[tokio::test(start_paused = true)]
async fn events_from_a_file_begin_the_silence_anew() {
    let mut stage = behind_a_later_event();
    assert_eq!(stage.waits(SILENCE - SECOND).await, "");
    stage.shelf.gets(with(&[6]));
    assert_eq!(stage.waits(SECOND).await, "6f ");
    assert_eq!(stage.waits(SILENCE - SECOND * 2).await, "");
    let words = stage.waits(SECOND * 2).await;
    assert_eq!(words, "stalled-at-6 live-position-missing[6..7] 7l 8l ");
}

/// One that comes at the last moment is in the list that begins after the silence.
#[tokio::test(start_paused = true)]
async fn before_the_read_goes_live_it_lists_the_files_once_more() {
    let mut stage = behind_a_later_event();
    assert_eq!(stage.waits(SILENCE - SECOND / 2).await, "");
    let before = stage.shelf.listings();
    stage.shelf.gets(with(&[6]));
    assert_eq!(stage.waits(SECOND).await, "6f ");
    assert!(stage.shelf.listings() > before);
}

/// One item says so. The files are listed on, and a check that finds the event goes live.
#[tokio::test(start_paused = true)]
async fn while_the_hub_disagrees_the_read_stays_and_says_so_once() {
    let another = || message_with(5, time_of(5) + 1, "secret");
    let mut stage = reads(AFTER, [numbers(&[4, 5])], [0, 5]);
    stage.hub.holds_another(5, another());
    assert_eq!(stage.now().await, "position-mismatch[5..-] ");
    // No number above 5 is known, so no silence counts.
    assert_eq!(stage.waits(LONG).await, "");
    assert!(stage.hub.openings() > 5);
    stage.hub.holds_another(5, message(5));
    stage.hub.gets(6, message(6));
    assert_eq!(stage.waits(TIMES.waits.check_interval).await, "6l ");

    // The same with a file in between.
    let mut stage = reads(AFTER, [numbers(&[4, 5])], [0, 5]);
    stage.hub.holds_another(5, another());
    assert_eq!(stage.now().await, "position-mismatch[5..-] ");
    stage.shelf.gets(with(&[6]));
    stage.hub.gets(6, message(6));
    assert_eq!(stage.waits(LONG).await, "6f live-at-6 ");
}

/// The read doesn't need this check, and a lower number in it doesn't end the read: it looks again later. So it doesn't hide the panic either, which does (decision 0187, point 11).
#[tokio::test(start_paused = true)]
async fn a_panic_in_a_check_is_not_lost_behind_a_number_that_does_not_rise() {
    for (panics, expected) in [(false, ""), (true, "panic")] {
        let mut stage = reads(AFTER, [numbers(&[4, 5])], [0, 5]);
        stage.hub.finds_again(5, message(3));
        if panics {
            stage.strategy.panics_in(Call::Ended);
        }
        assert_eq!(stage.now().await, expected);
        assert_eq!(stage.error.is_some(), panics);
        if !panics {
            // It goes on in the files, and nothing says what the check has met.
            let before = stage.hub.openings();
            assert_eq!(stage.waits(TIMES.waits.check_interval).await, "");
            assert_eq!(stage.hub.openings(), before + 1);
            stage.shelf.gets(with(&[6]));
            assert_eq!(stage.waits(SECOND * 2).await, "6f ");
        }
    }
}

/// The strategy panics as it hears of the other event. The item for that comes out first, unless an earlier check has given it.
#[tokio::test(start_paused = true)]
async fn a_panic_in_a_check_does_not_hide_that_the_hub_disagrees() {
    for has_said_so in [false, true] {
        let mut stage = reads(AFTER, [numbers(&[4, 5])], [0, 5]);
        let another = message_with(5, time_of(5) + 1, "secret");
        stage.hub.holds_another(5, another);
        let item = "position-mismatch[5..-] ";
        let mut expected = format!("{item}panic");
        if has_said_so {
            assert_eq!(stage.now().await, item);
            "panic".clone_into(&mut expected);
        }
        stage.strategy.panics_in(Call::Ended);
        assert_eq!(stage.waits(TIMES.waits.check_interval).await, expected);
    }
}

/// Behind each check that finds the other event, the hub is asked for its newest one. Until that is a later one, no silence counts, also if the question fails.
#[tokio::test(start_paused = true)]
async fn a_hub_that_disagrees_is_asked_for_its_newest_event_behind_each_check() {
    let mut stage = reads(AFTER, [numbers(&[4, 5])], [0, 5]);
    let another = message_with(5, time_of(5) + 1, "secret");
    stage.hub.holds_another(5, another);
    stage.hub.is_told_to_say([Err(NoRange::RightRefused)]);
    assert_eq!(stage.waits(LONG * 2).await, "position-mismatch[5..-] ");
    let checks = stage.hub.openings();
    assert!(checks > 10, "{checks}");
    assert_eq!(stage.hub.questions(), usize::try_from(checks).unwrap());
    // The silence begins with the next answer, and no check brings the event itself.
    stage.hub.gets(6, message(6));
    assert_eq!(stage.waits(SILENCE).await, "");
    assert_eq!(
        stage.waits(TIMES.waits.check_interval + SECOND).await,
        "hub"
    );
}

/// Two checks bring nothing, and the hub names 6 and then 9. One file has the first and lacks the second. Once 6 has come, its place is free for 12.
#[tokio::test(start_paused = true)]
async fn the_lowest_and_the_highest_event_that_checks_have_named_are_remembered() {
    let names = |newest| range_at(6, newest, time_of(newest));
    for (rest, expected) in [
        (
            &[7, 8, 9, 10, 11, 13][..],
            "7f 8f 9f 10f 11f known-event-missing[11..13] 13f ",
        ),
        (&[7, 8, 10], "7f 8f known-event-missing[8..10] 10f "),
        (&[7, 8, 9, 10, 11, 12, 13], "7f 8f 9f 10f 11f 12f 13f "),
    ] {
        let mut stage = behind_a_quiet_hub();
        stage.hub.is_told_to_say([names(6)]);
        // From the second question on, it names its last event.
        stage.hub.has_had(9, &message(9));
        let words = stage
            .waits(TIMES.waits.check_interval + ANSWER_TIME * 2)
            .await;
        assert_eq!(words, "");
        assert!(stage.hub.questions() >= 2);
        stage.shelf.gets(with(&[6]));
        assert_eq!(stage.waits(ANSWER_TIME * 2).await, "6f ");
        let before = stage.hub.questions();
        stage.hub.has_had(12, &message(12));
        assert_eq!(stage.waits(TIMES.waits.check_interval * 2).await, "");
        assert!(stage.hub.questions() > before);
        stage.hub.has_had(13, &message(13));
        stage.shelf.gets(with(rest));
        assert_eq!(stage.waits(ANSWER_TIME * 2).await, expected, "{rest:?}");
    }

    // Both come and go in one file.
    let mut stage = behind_a_quiet_hub();
    stage.hub.is_told_to_say([names(6)]);
    stage.hub.has_had(9, &message(9));
    let words = stage
        .waits(TIMES.waits.check_interval + ANSWER_TIME * 2)
        .await;
    assert_eq!(words, "");
    stage.hub.has_given(10);
    stage.shelf.gets(with(&[6, 7, 8, 10]));
    let words = stage.waits(ANSWER_TIME * 2).await;
    assert_eq!(words, "6f 7f 8f known-event-missing[8..10] 10f ");
}

/// Nothing of the hub's is remembered until a check finds the last event of the files, so the files may go past 7. But the hub is ahead.
#[tokio::test(start_paused = true)]
async fn a_later_event_of_a_hub_that_disagrees_is_not_remembered() {
    let mut stage = finds_as_it_disagrees([7, 8]).await;
    stage.shelf.gets(with(&[6, 8]));
    let words = stage.waits(TIMES.waits.check_interval).await;
    assert_eq!(words, "6f 8f live-at-8 ");

    // Also once it has removed them, and gives no answer to a question.
    let mut stage = finds_as_it_disagrees([7, 8]).await;
    holds_and_says_nothing(&stage);
    assert_eq!(stage.waits(LONG).await, "");
    assert_eq!(ends_at_its_next_event(&mut stage).await, "hub");
}

/// It gave 8 first, and then 7, or 7 alone. The files come as far as 7.
#[tokio::test(start_paused = true)]
async fn the_greatest_number_of_a_hub_that_disagrees_shows_that_it_is_ahead() {
    let mut stage = finds_as_it_disagrees([8]).await;
    stage.hub.finds_again(7, message(7));
    assert_eq!(stage.waits(TIMES.waits.check_interval).await, "");
    holds_and_says_nothing(&stage);
    stage.shelf.gets(with(&[6, 7]));
    assert_eq!(stage.waits(LONG).await, "6f 7f ");
    assert_eq!(ends_at_its_next_event(&mut stage).await, "hub");

    let mut stage = finds_as_it_disagrees([7]).await;
    holds_and_says_nothing(&stage);
    stage.shelf.gets(with(&[6, 7]));
    assert_eq!(stage.waits(LONG).await, "6f 7f ");
    assert_eq!(ends_at_its_next_event(&mut stage).await, "");
}

/// The example of decision 0192, point 4, with a hub that has shown 9 at the start, and named it in no answer. The files end with 3. Then the hub has another 3, and names that as its
/// newest event. It has still been ahead, so the silence of the files counts.
#[tokio::test(start_paused = true)]
async fn an_event_that_the_hub_had_shown_before_it_disagreed_shows_that_it_is_ahead() {
    let mut stage = reads_behind(2, [numbers(&[3])], [9, 9]);
    has_the_item_and_an_event(&mut stage).await;
    assert_eq!(stage.hub.questions(), 0);
    names_another_last_event(&stage, 3);
    assert_eq!(stage.waits(SECOND).await, "position-mismatch[3..-] ");
    assert_eq!(stage.waits(LONG).await, "hub");
    names_both_events(&stage, 3);
}

/// The example of decision 0192, point 4. The files end with 3, and an answer names 9. Then the hub has another 3, and names that as its newest event. The reader doesn't compare that
/// answer with the 9 from before, so one question is enough at each check (point 3). The 9 still shows that the hub has been ahead.
#[tokio::test(start_paused = true)]
async fn while_the_hub_disagrees_no_answer_is_held_against_an_earlier_one() {
    let mut stage = reads_behind(3, [numbers(&[2, 3])], [4, 3]);
    stage.hub.is_told_to_say([range_at(3, 9, time_of(9))]);
    assert_eq!(stage.waits(FIRST_CHECK).await, "");
    let before = (stage.hub.openings(), stage.hub.questions());
    names_another_last_event(&stage, 3);
    let words = stage.waits(TIMES.waits.check_interval * 2 + SECOND).await;
    assert_eq!(words, "position-mismatch[3..-] ");
    let checks = stage.hub.openings() - before.0;
    assert!(checks >= 2, "{checks}");
    let questions = stage.hub.questions() - before.1;
    assert_eq!(questions, usize::try_from(checks).unwrap());
    assert_eq!(stage.waits(LONG).await, "hub");
    names_both_events(&stage, 3);
}

/// The read has ended because the files and the hub have two events under this number.
fn names_both_events(stage: &Stage, number: i64) {
    let Some(JoinedReadError::Hub(LiveReadError::PositionMismatch(both))) = &stage.error else {
        panic!("another error");
    };
    let [files, hub] = [&both.expected, &both.found].map(|event| event.position);
    assert_eq!([files, hub].map(|at| at.sequence_number), [number; 2]);
    assert_ne!(files.enqueued_time, hub.enqueued_time);
}

/// The hub has lost all that it had, and has another event under this number.
fn names_another_last_event(stage: &Stage, number: i64) {
    let time = time_of(number) + 1;
    stage.hub.removes_up_to(i64::MAX);
    stage
        .hub
        .finds_again(number, message_with(number, time, "secret"));
    let says = (0..100).map(|_| range_at(number, number, time));
    stage.hub.is_told_to_say(says);
}

/// It gave 7 as it disagreed. Then it has the files' last event, 6, and 8 behind it. The 7 was no event of this stream, so none is missing.
#[tokio::test(start_paused = true)]
async fn once_the_read_is_live_an_event_of_a_hub_that_disagreed_is_not_missing() {
    let mut stage = finds_as_it_disagrees([7, 8]).await;
    stage.hub.removes_up_to(7);
    stage.hub.finds_again(6, message(6));
    stage.hub.is_told_to_say([range(6, 8)]);
    stage.shelf.gets(with(&[6]));
    let words = stage.waits(TIMES.waits.check_interval).await;
    assert_eq!(words, "6f live-at-6 8l ");
}

/// The hub has another event under 5, and then only these later ones. A look has found the first of them.
async fn finds_as_it_disagrees(later: impl IntoIterator<Item = i64>) -> Stage {
    let mut stage = reads(AFTER, [numbers(&[4, 5])], [0, 5]);
    let another = message_with(5, time_of(5) + 1, "secret");
    stage.hub.holds_another(5, another);
    assert_eq!(stage.now().await, "position-mismatch[5..-] ");
    stage.hub.removes_up_to(5);
    for number in later {
        stage.hub.gets(number, message(number));
    }
    assert_eq!(stage.waits(TIMES.waits.check_interval).await, "");
    assert_eq!(stage.hub.openings(), 2);
    stage
}

/// If the read waits at a switch after a stall, it hears of this event at once. A hub that disagrees ends it then. Behind the files, it only looks from time to time.
async fn ends_at_its_next_event(stage: &mut Stage) -> String {
    stage.hub.gets(9, message(9));
    stage.waits(SECOND).await
}

fn holds_and_says_nothing(stage: &Stage) {
    stage.hub.removes_up_to(8);
    let refused = || Err(NoRange::RightRefused);
    stage.hub.is_told_to_say((0..100).map(|_| refused()));
}

/// A check that finds another event under the number shows none that is later. But the hub has named one.
#[tokio::test(start_paused = true)]
async fn a_hub_that_disagrees_and_is_ahead_ends_the_read_after_the_silence() {
    let mut stage = behind_a_quiet_hub();
    let ahead = range_at(6, 9, time_of(9));
    stage.hub.is_told_to_say([ahead]);
    assert_eq!(stage.waits(ANSWER_TIME + SECOND).await, "");
    stage
        .hub
        .finds_again(5, message_with(5, time_of(5) + 1, "secret"));
    let words = stage.waits(LONG).await;
    assert_eq!(words, "position-mismatch[5..-] hub");
    let Some(JoinedReadError::Hub(LiveReadError::PositionMismatch(both))) = &stage.error else {
        panic!("{:?}", stage.error);
    };
    assert_eq!(both.found.offset, "secret");
}

/// A right that is refused, and a hub that can't be reached, end no check by choice.
#[tokio::test(start_paused = true)]
async fn a_check_that_fails_leaves_the_read_where_it_is() {
    let mut stage = reads(AFTER, [numbers(&[4, 5])], [0, 5]);
    let refusal = (EndingKind::RightRefused, Step::OpeningTheReceiver, None);
    stage.hub.fails_openings([refusal]);
    assert_eq!(stage.now().await, "");
    stage.hub.gets(6, message(6));
    assert_eq!(stage.waits(TIMES.waits.check_interval).await, "6l ");
}

/// Then there is nothing to wait for.
#[tokio::test(start_paused = true)]
async fn a_refused_place_ends_the_read() {
    for panics in [false, true] {
        let mut stage = reads(AFTER, [numbers(&[4, 5])], [0, 5]);
        let refusal = (EndingKind::PlaceRefused, Step::OpeningTheReceiver, None);
        stage.hub.fails_openings([refusal]);
        if panics {
            stage.strategy.panics_in(Call::Ended);
        }
        assert_eq!(stage.now().await, "hub", "{panics}");
    }
}

/// Nobody can tell a stalled Capture from a quiet partition then. So the hub gets the time that it has for all tries, and the files are listed on.
#[tokio::test(start_paused = true)]
async fn a_hub_that_stays_out_of_reach_is_needed_once_the_silence_is_over() {
    let limited = |limit| {
        Stage::reads([numbers(&[4, 5])], [0, 5], move |later, hub, access| {
            let access = HubAccess {
                limit: Some(limit),
                ..access
            };
            let resume = checkpoint(AFTER);
            JoinedRead::from_a_checkpoint(later, resume, hub, 10, TIMES, access)
        })
    };
    // It ends with the hub's error.
    let mut stage = limited(Duration::from_secs(50));
    stage.hub.answers_no_opening();
    let begun = Instant::now();
    assert_eq!(stage.waits(LONG * 2).await, "hub");
    // Three checks of ten seconds, thirty seconds between them, and fifty more.
    assert_eq!(begun.elapsed().as_secs(), 3 * 10 + 30 + 50);
    assert!(matches!(stage.error, Some(JoinedReadError::Hub(_))));

    // A file in the middle of that goes first.
    let mut stage = limited(Duration::from_secs(500));
    stage.hub.answers_no_opening();
    assert_eq!(stage.waits(LONG).await, "");
    stage.shelf.gets(with(&[6]));
    stage.shelf.gets(with(&[7]));
    assert!(matches!(stage.read.next().await, Some(Ok(_))));
    // The hub isn't needed any more.
    assert_eq!(
        (stage.shelf.fetched_later().len(), stage.hub.still_open()),
        (1, 0)
    );
    assert_eq!(stage.waits(ANSWER_TIME + SECOND).await, "7f ");
}

/// The hub was away for the whole silence, and can be reached again. That alone doesn't show that Capture has stalled.
#[tokio::test(start_paused = true)]
async fn a_needed_hub_that_can_be_reached_again_is_looked_at_as_in_any_check() {
    let needs = |oldest_and_newest| async move {
        let mut stage = reads(AT, [numbers(&[4, 5])], oldest_and_newest);
        stage.hub.answers_no_opening();
        assert_eq!(stage.waits(SECOND * 65).await, "5f ");
        stage
    };
    // It has the last event of the files.
    let mut stage = needs([0, 6]).await;
    stage.hub.answers_openings();
    assert_eq!(stage.waits(ANSWER_TIME).await, "live-at-5 6l ");

    // It has a later one, and another silence has to pass before the read ends.
    let mut stage = needs([7, 8]).await;
    stage.hub.answers_openings();
    assert_eq!(stage.waits(SILENCE - SECOND).await, "");
    let words = stage.waits(ANSWER_TIME + SECOND * 2).await;
    assert_eq!(words, format!("stalled-at-5 {LOST}"));

    // It gives nothing, and names no later one. So the read waits.
    let mut stage = needs([6, 5]).await;
    stage.hub.answers_openings();
    assert_eq!(stage.waits(LONG).await, "");
    stage.hub.gets(6, message(6));
    stage.shelf.gets(with(&[6]));
    assert_eq!(stage.waits(SECOND * 30).await, "6f live-at-6 ");
}

/// The program would not hear of it otherwise.
#[tokio::test(start_paused = true)]
async fn a_panic_of_the_strategy_at_the_question_behind_a_check_ends_the_read() {
    let mut stage = behind_a_quiet_hub();
    stage.hub.is_told_to_say([Err(a_panic().0)]);
    assert_eq!(stage.waits(FIRST_CHECK).await, "panic");
}

/// The receiver of a look has broken, and the next one is silent. The program is away until the time of both is over, so the link asks before the look ends. This is
/// what it hears.
async fn a_look_whose_link_asks(hears: Result<PartitionRange, NoRange>) -> Stage {
    its_link_asks(behind_a_quiet_hub(), hears).await
}

async fn its_link_asks(mut stage: Stage, hears: Result<PartitionRange, NoRange>) -> Stage {
    assert_eq!(stage.now().await, "");
    stage.hub.ends(EndingKind::ConnectionFailed, None);
    assert_eq!(stage.now().await, "");
    stage.hub.is_told_to_say([hears]);
    tokio::time::advance(FIRST_CHECK).await;
    stage
}

/// The hub names event 9 then, and only earlier ones after that.
#[tokio::test(start_paused = true)]
async fn what_a_look_has_heard_counts_also_if_it_gave_nothing() {
    let nine = || range_at(6, 9, time_of(9));
    // So the silence has counted. The read waits in the hub now, and not behind the files.
    let mut stage = a_look_whose_link_asks(nine()).await;
    assert_eq!(stage.waits(LONG).await, "");
    stage.hub.gets(9, message(9));
    assert_eq!(stage.waits(SECOND).await, "live-position-missing[5..9] 9l ");

    // The files may not go past it without a word.
    let mut stage = a_look_whose_link_asks(nine()).await;
    assert_eq!(stage.waits(SECOND).await, "");
    stage.shelf.gets(with(&[6, 7, 8, 10]));
    let expected = "6f 7f 8f known-event-missing[8..10] 10f ";
    assert_eq!(stage.waits(ANSWER_TIME * 2).await, expected);

    // The same for the look at the start, since the files don't hold the checkpoint's event.
    let mut stage = its_link_asks(reads(AFTER, [numbers(&[6])], [7, 6]), nine()).await;
    let words = stage.waits(LONG).await;
    assert!(words.ends_with("6f "), "{words}");
    stage.hub.gets(9, message(9));
    let words = stage.waits(SECOND).await;
    assert_eq!(words, "stalled-at-6 live-position-missing[6..9] 9l ");

    // And there the files may not go past it either.
    let mut stage = its_link_asks(reads(AFTER, [numbers(&[6])], [7, 6]), nine()).await;
    stage
        .hub
        .is_told_to_say((0..20).map(|_| Err(NoRange::RightRefused)));
    stage.hub.has_given(10);
    stage.shelf.gets(with(&[7, 8, 10]));
    let words = stage.waits(ANSWER_TIME * 2).await;
    let end = "6f 7f 8f known-event-missing[8..10] 10f ";
    assert!(words.ends_with(end), "{words}");
}

/// The link of the look at the start names an event. One in front of the checkpoint's is none of the read. One in front of the files' first event is covered by the item.
#[tokio::test(start_paused = true)]
async fn an_event_that_the_look_at_the_start_has_named_can_be_over_by_the_first_event() {
    for (number, files, hub, expected) in [
        // The checkpoint's file can't be read, and the next one begins with the next number. So there is no item that could cover the event.
        (4, vec![hidden(), numbers(&[6])], [7, 6], "6f "),
        (
            7,
            vec![numbers(&[8])],
            [9, 8],
            "files-position-missing[5..8] 8f ",
        ),
    ] {
        let named = range_at(0, number, time_of(number));
        let mut stage = its_link_asks(reads(AFTER, files, hub), named).await;
        stage
            .hub
            .is_told_to_say((0..20).map(|_| Err(NoRange::RightRefused)));
        let words = stage.waits(ANSWER_TIME * 2).await;
        assert_eq!(words, expected, "{number}");
    }
}

/// The link of that look names another event under the number with which the files go on. The item in front of theirs says nothing of that one.
#[tokio::test(start_paused = true)]
async fn another_event_right_behind_the_item_of_the_start_has_its_own() {
    let another = range_at(0, 6, time_of(6) + 1);
    let mut stage = its_link_asks(reads(AFTER, [numbers(&[6])], [7, 6]), another).await;
    stage
        .hub
        .is_told_to_say((0..20).map(|_| Err(NoRange::RightRefused)));
    let words = stage.waits(ANSWER_TIME * 2).await;
    let expected = "files-position-missing[5..6] known-event-missing[5..6] 6f ";
    assert_eq!(words, expected);
}

#[tokio::test(start_paused = true)]
async fn a_look_that_may_not_ask_has_only_failed_but_a_lack_of_memory_ends_the_read() {
    let mut stage = a_look_whose_link_asks(Err(NoRange::RightRefused)).await;
    assert_eq!(stage.now().await, "");
    stage.hub.finds_again(5, message(5));
    stage.hub.gets(6, message(6));
    assert_eq!(stage.waits(TIMES.waits.check_interval).await, "6l ");

    let mut stage = a_look_whose_link_asks(Err(NoRange::OutOfMemory)).await;
    assert_eq!(stage.now().await, "hub");
}

/// The strategy is asked before the first try too.
#[tokio::test(start_paused = true)]
async fn a_strategy_that_says_no_ends_only_the_check_and_one_that_panics_ends_the_read() {
    let mut stage = reads(AFTER, [numbers(&[4, 5])], [0, 5]);
    stage.strategy.gives_up_next();
    assert_eq!(stage.now().await, "");
    assert_eq!((&*stage.strategy.heard(), stage.hub.openings()), ("?0", 0));
    stage.hub.gets(6, message(6));
    assert_eq!(stage.waits(TIMES.waits.check_interval).await, "6l ");

    let mut stage = reads(AFTER, [numbers(&[4, 5])], [0, 5]);
    stage.strategy.panics_in(Call::Wait);
    assert_eq!(stage.now().await, "panic");
}

/// Nobody can say whether it is a later one.
#[tokio::test(start_paused = true)]
async fn a_check_that_meets_an_event_without_a_number_has_only_failed() {
    let mut stage = behind_a_later_event();
    let mut nameless = message(7);
    let mut names = nameless.array_windows::<21>();
    let at = names.position(|name| name == b"x-opt-sequence-number");
    nameless[at.unwrap()] = b'y';
    stage.hub.holds_another(7, nameless);
    assert_eq!(stage.waits(5 * SECOND).await, "");
    stage.hub.holds_another(7, message(7));
    stage.shelf.gets(with(&[6, 7]));
    let words = stage.waits(TIMES.waits.check_interval).await;
    assert_eq!(words, "6f 7f live-at-7 8l ");
}

/// The read knows of 7 from its start, and no check gets through to the hub. That is enough to know that the hub is ahead.
#[tokio::test(start_paused = true)]
async fn an_event_known_from_the_start_counts_also_if_the_hub_is_away() {
    let mut stage = reads(AFTER, [numbers(&[6])], [7, 9]);
    has_the_item_and_an_event(&mut stage).await;
    stage.hub.answers_no_opening();
    assert_eq!(stage.waits(LONG).await, "");
    stage.hub.answers_openings();
    let words = stage.waits(SECOND).await;
    assert_eq!(words, "stalled-at-6 live-position-missing[6..7] 7l 8l 9l ");
}

/// The hub disagrees about 6, so what it said about 7 at the start counts no more. The files may go past that one.
#[tokio::test(start_paused = true)]
async fn a_hub_that_disagrees_is_no_longer_remembered() {
    let mut stage = reads(AFTER, [numbers(&[6])], [7, 9]);
    has_the_item_and_an_event(&mut stage).await;
    let another = message_with(6, time_of(6) + 1, "secret");
    stage.hub.finds_again(6, another);
    assert_eq!(stage.now().await, "position-mismatch[6..-] ");
    stage.shelf.gets(with(&[8]));
    let words = stage.waits(SECOND).await;
    assert_eq!(words, "files-continuity-unproven[6..8] 8f ");
}

/// The read knows of 8 from its start, and a check finds 7. The files go past both.
#[tokio::test(start_paused = true)]
async fn an_item_between_two_files_covers_each_known_event() {
    let mut stage = reads(AFTER, [numbers(&[6])], [8, 9]);
    has_the_item_and_an_event(&mut stage).await;
    stage.hub.finds_again(7, message(7));
    assert_eq!(stage.now().await, "");
    stage.shelf.gets(with(&[9]));
    let words = stage.waits(SECOND).await;
    assert_eq!(words, "known-event-missing[6..9] 9f live-at-9 ");
}

/// The files hold no checkpoint's event, so an item comes before the first of their own.
async fn has_the_item_and_an_event(stage: &mut Stage) {
    for _ in ["the item", "event 6"] {
        assert!(matches!(stage.read.next().await, Some(Ok(_))));
    }
}

/// The program has had an event from this read, or not: the error says so either way.
#[tokio::test(start_paused = true)]
async fn an_error_in_a_new_file_names_the_last_event_only_if_it_has_come_out() {
    for (side, first, last) in [(AT, "5f ", Some(5)), (AFTER, "", None)] {
        let mut stage = reads(side, [numbers(&[4, 5])], [6, 5]);
        stage
            .shelf
            .gets(made(&file(&[json!([5, time_of(5), "5"])])));
        assert_eq!(stage.now().await, format!("{first}files"));
        let Some(JoinedReadError::Files(crate::partition::files_error::FilesError::Read(
            crate::ReadError::Capture(error),
        ))) = &stage.error
        else {
            panic!("{:?}", stage.error);
        };
        assert_eq!(error.last_sequence_number(), last);
    }
}

/// The hub has another event 5, and its answer of before that was found out names 7 and 9. Then it has the right 5 again. So what it had said counts for nothing, and the hub
/// still holds 5 as it goes on with 8 (decision 0191, point 4).
#[tokio::test(start_paused = true)]
async fn what_a_hub_had_said_before_it_disagreed_is_forgotten() {
    let mut stage = a_look_whose_link_asks(range_at(7, 9, time_of(9))).await;
    let another = message_with(5, time_of(5) + 1, "secret");
    stage.hub.finds_again(5, another);
    let words = stage.waits(SECOND).await;
    assert_eq!(words, "position-mismatch[5..-] ");
    stage.hub.holds_another(5, message(5));
    stage.hub.gets(8, message(8));
    assert_eq!(stage.waits(TIMES.waits.check_interval).await, "8l ");
}

/// The same for what it says until it agrees again. Capture seems to have stalled, so the read opens the hub at 5 and asks it as nothing comes. Then the right 5 comes.
#[tokio::test(start_paused = true)]
async fn what_a_hub_says_until_it_agrees_again_is_forgotten() {
    let mut stage = reads(AFTER, [numbers(&[4, 5])], [0, 5]);
    let another = message_with(5, time_of(5) + 1, "secret");
    stage.hub.holds_another(5, another);
    assert_eq!(stage.now().await, "position-mismatch[5..-] ");
    stage.hub.gets(8, message(8));
    stage.hub.removes_up_to(8);
    while !stage.read.decides_a_switch() {
        assert_eq!(stage.waits(SECOND).await, "");
        assert!(stage.hub.openings() < 20, "no switch has begun");
    }
    stage.hub.is_told_to_say([range_at(7, 8, time_of(8))]);
    assert_eq!(stage.waits(ANSWER_TIME + SECOND).await, "");
    assert_eq!(stage.hub.has_left_to_say(), 0);
    stage.hub.finds_again(5, message(5));
    assert_eq!(stage.now().await, "");
    assert!(!stage.read.decides_a_switch(), "the read is live");
    stage.hub.gets(9, message(9));
    assert_eq!(stage.now().await, "9l ");
}

/// Two events that the read knows of are missing in one block. Each has its item, and every event of the block comes out once, with its own merge time.
#[tokio::test(start_paused = true)]
async fn a_block_can_hold_more_than_one_item() {
    let mut stage = names_six_and_nine().await;
    stage.shelf.gets(with(&[7, 8, 10, 11]));
    let mut words = String::new();
    let mut times = Vec::new();
    while words.matches('f').count() < 4 {
        let item = tokio::time::timeout(ANSWER_TIME, stage.read.next()).await;
        let item = item.unwrap().unwrap().unwrap();
        if let JoinedItem::Events { events, .. } = &item {
            times.extend(events.events().map(|event| event.merge_time()));
        }
        written(&item, &mut words);
    }
    assert_eq!(
        words,
        "known-event-missing[5..7] 7f 8f known-event-missing[8..10] 10f 11f "
    );
    let expected = [7, 8, 10, 11].map(|number| crate::Timestamp::new(time_of(number)));
    assert_eq!(times, expected);
}

/// The hub has only named another 8 than the one with which the next file begins. The item between the two files doesn't cover that, unless it tells of a known event itself.
#[tokio::test(start_paused = true)]
async fn another_event_right_behind_a_break_between_two_files() {
    let another = || range_at(5, 8, time_of(8) + 1);
    for (first, expected) in [
        (
            another(),
            "files-continuity-unproven[5..8] known-event-missing[5..8] 8f ",
        ),
        (range_at(5, 6, time_of(6)), "known-event-missing[5..8] 8f "),
    ] {
        let mut stage = behind_a_quiet_hub();
        stage.hub.is_told_to_say([first, another()]);
        let time = TIMES.waits.check_interval + ANSWER_TIME * 2;
        assert_eq!(stage.waits(time).await, "");
        assert_eq!(stage.hub.has_left_to_say(), 0);
        stage.hub.has_given(11);
        stage.shelf.gets(with(&[8]));
        assert_eq!(stage.waits(ANSWER_TIME).await, expected);
    }
}

/// The hub has named 6 and then 9, and holds nothing. Its last event is 11 by now.
async fn names_six_and_nine() -> Stage {
    let mut stage = behind_a_quiet_hub();
    stage.hub.is_told_to_say([range_at(5, 6, time_of(6))]);
    stage.hub.has_had(9, &message(9));
    let time = TIMES.waits.check_interval + ANSWER_TIME * 2;
    assert_eq!(stage.waits(time).await, "");
    assert!(stage.hub.questions() >= 2);
    stage.hub.has_given(11);
    stage
}

/// The hub names 8 behind a check that brings nothing. Then a file brings 6, and the hub, which was slow, 6, 7 and 9. It has lost 8 alone by then. The read has gone on in the
/// files since the hub named 8, so the item says that a known event is missing, and nobody asks what the jump means (decision 0191, point 4).
#[tokio::test(start_paused = true)]
async fn an_event_named_behind_an_empty_check_can_be_missing_once_the_read_is_live() {
    let mut stage = behind_a_quiet_hub();
    stage.hub.is_told_to_say([range_at(5, 8, time_of(8))]);
    assert_eq!(stage.waits(FIRST_CHECK).await, "");
    assert_eq!(stage.hub.has_left_to_say(), 0);
    stage.shelf.gets(with(&[6]));
    assert_eq!(stage.waits(SECOND).await, "6f ");
    let questions = stage.hub.questions();
    for number in [6, 7, 9] {
        stage.hub.gets(number, message(number));
    }
    let words = stage.waits(TIMES.waits.check_interval).await;
    assert_eq!(words, "live-at-6 7l known-event-missing[7..9] 9l ");
    assert_eq!(stage.hub.questions(), questions);
}

/// The hub has only named 6, and a file has another event under that number. It isn't the one that the hub had.
#[tokio::test(start_paused = true)]
async fn another_event_of_a_file_under_a_named_number_brings_an_item() {
    let mut stage = names_six_and_nine().await;
    let events = [6, 7, 8, 9].map(|number| {
        let time = time_of(number) + i64::from(number == 6);
        json!([number, time, number.to_string()])
    });
    let file = json!({ "blocks": [events], "fault": null });
    stage.shelf.gets(made(&file));
    let words = stage.waits(ANSWER_TIME).await;
    assert_eq!(words, "known-event-missing[5..6] 6f 7f 8f 9f ");
}
