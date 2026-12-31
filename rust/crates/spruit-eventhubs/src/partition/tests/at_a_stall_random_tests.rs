//! Whatever the hub and storage do at the end of the files, no event goes missing without a sign, and the stream goes on.
//!
//! The hub numbers its events without a hole here, and removes the oldest ones. So the stream may leave out a number only behind a gap item, however the two sources
//! take turns. That needs none of the reader's own rules.

use std::time::Duration;

use proptest::collection::vec;
use proptest::prelude::*;
use tokio::runtime::Builder;

use super::at_the_end_tests::with;
use super::joined_checkpoint_tests::{AT, numbers, reads};
use super::joined_number_tests::{SECOND, Stage, TIMES};
use crate::live::hub::EndingKind;
use crate::live::tests::messages::message;

#[derive(Debug, Clone, Copy)]
enum Step {
    /// The program waits for so many tenths of a second.
    Waits(u64),
    /// The program is away for so many seconds.
    IsAway(u64),
    HubGets,
    /// All but so many of its last events.
    HubRemoves(i64),
    HubBreaks,
    HubFallsSilent,
    HubGoesOn,
    HubOpens(bool),
    StorageAnswers(bool),
    /// So many events that no file has yet. Capture has lost those before them if `leaves_out` says so.
    FileComes {
        count: i64,
        leaves_out: bool,
    },
}

fn step() -> impl Strategy<Value = Step> {
    prop_oneof![
        6 => (1_u64..150).prop_map(Step::Waits),
        1 => (1_u64..100).prop_map(Step::IsAway),
        3 => Just(Step::HubGets),
        2 => (0_i64..3).prop_map(Step::HubRemoves),
        1 => Just(Step::HubBreaks),
        1 => Just(Step::HubFallsSilent),
        1 => Just(Step::HubGoesOn),
        2 => any::<bool>().prop_map(Step::HubOpens),
        2 => any::<bool>().prop_map(Step::StorageAnswers),
        2 => (1_i64..4, prop::bool::weighted(0.2)).prop_map(|(count, leaves_out)| Step::FileComes { count, leaves_out }),
    ]
}

/// The last events that each side has had.
struct World {
    stage: Stage,
    newest: i64,
    in_the_files: i64,
    files_have_a_hole: bool,
    words: String,
}

impl World {
    /// The files end with 5. The hub has had the events up to this one, and holds nothing or only the last.
    fn new(newest: i64, holds_the_last: bool) -> Self {
        let oldest = newest + i64::from(!holds_the_last);
        Self {
            stage: reads(AT, [numbers(&[4, 5])], [oldest, newest]),
            newest,
            in_the_files: 5,
            files_have_a_hole: false,
            words: String::new(),
        }
    }

    async fn waits(&mut self, time: Duration) {
        if self.stage.error.is_none() {
            self.words += &self.stage.waits(time).await;
        }
    }

    async fn does(&mut self, step: Step) {
        let hub = &self.stage.hub;
        match step {
            Step::Waits(tenths) => {
                self.waits(SECOND * u32::try_from(tenths).unwrap() / 10)
                    .await
            }
            Step::IsAway(seconds) => tokio::time::advance(Duration::from_secs(seconds)).await,
            Step::HubGets => {
                self.newest += 1;
                hub.gets(self.newest, message(self.newest));
            }
            Step::HubRemoves(but) => hub.removes_up_to(self.newest - but),
            Step::HubBreaks => hub.ends(EndingKind::ConnectionFailed, None),
            Step::HubFallsSilent => hub.falls_silent(),
            Step::HubGoesOn => hub.goes_on(),
            Step::HubOpens(true) => hub.answers_openings(),
            Step::HubOpens(false) => hub.answers_no_opening(),
            Step::StorageAnswers(answers) => self.stage.shelf.is_silent(!answers),
            Step::FileComes { count, leaves_out } => {
                let first = self.in_the_files + 1 + i64::from(leaves_out);
                let last = self.newest.min(first + count - 1);
                if first <= last {
                    self.stage
                        .shelf
                        .gets(with(&(first..=last).collect::<Vec<_>>()));
                    self.in_the_files = last;
                    self.files_have_a_hole |= leaves_out;
                }
            }
        }
    }
}

/// The last number of the stream. A number that is left out needs a gap item before it that begins at the one before. If the item names the next event, that one follows.
fn last_of(words: &str) -> Result<i64, TestCaseError> {
    let (mut last, mut gap, mut changes) = (4, None, 0);
    for word in words.split_whitespace() {
        if let Some((_, places)) = word.split_once('[') {
            prop_assert!(places.starts_with(&format!("{last}..")), "{words}");
            gap = places
                .trim_end_matches(']')
                .split_once("..")
                .map(|(_, next)| next);
        } else if let Some((_, reference)) = word.split_once("-at-") {
            changes += 1;
            prop_assert_eq!(reference, last.to_string(), "{}", words);
        } else if let Ok(number) = word.trim_end_matches(['f', 'l']).parse::<i64>() {
            prop_assert!(number > last, "{words}");
            let follows = match gap {
                Some("-") => true,
                Some(next) => next == number.to_string(),
                None => number == last + 1,
            };
            prop_assert!(follows, "{words}");
            (last, gap) = (number, None);
        }
    }
    prop_assert!(changes <= 1, "{words}");
    Ok(last)
}

proptest! {
    #[test]
    fn no_event_goes_missing_without_a_sign(
        newest in 5_i64..9,
        holds_the_last in any::<bool>(),
        steps in vec(step(), 1..40),
    ) {
        let runtime = Builder::new_current_thread().enable_time().start_paused(true).build().unwrap();
        runtime.block_on(async {
            let mut world = World::new(newest, holds_the_last);
            world.waits(Duration::ZERO).await;
            for step in steps {
                world.does(step).await;
            }
            // All is well again, and stays so.
            for step in [Step::HubGoesOn, Step::HubOpens(true), Step::StorageAnswers(true)] {
                world.does(step).await;
            }
            for _ in 0..3 {
                world.does(Step::HubGets).await;
                world.waits(TIMES.waits.silence * 4).await;
            }
            let last = last_of(&world.words)?;
            if let Some(error) = &world.stage.error {
                // So far, the read ends where the files go past an event that they lack and the hub has shown.
                prop_assert!(world.files_have_a_hole && world.words.ends_with("would-miss"), "{} {error}", world.words);
            } else {
                prop_assert_eq!(last, world.newest, "{}", world.words);
            }
            Ok(())
        })?;
    }
}
