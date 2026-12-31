//! A read whose connection breaks at any moment, and one of the same hub that never breaks: both have to give the same stream. The hub loses nothing
//! here, so a break may leave no sign at all.

use proptest::collection::vec;
use proptest::prelude::*;
use serde_json::json;
use tokio::runtime::Builder;

use super::live_case_tests::takes;
use super::messages::{message, unreadable};
use super::stand_in::{HandsOver, StandIn};
use super::strategies::at_once;
use crate::live::hub::{EndingKind, Step as Place};
use crate::live::live_read::LiveRead;
use crate::live::steps::LiveStart;
use std::time::Duration;

#[derive(Debug, Clone, Copy)]
enum Step {
    /// So many numbers are left out, and an event comes.
    Comes {
        left_out: i64,
        is_readable: bool,
    },
    Breaks,
    /// The next openings fail, so many.
    Fails {
        times: usize,
    },
    /// The program takes all that there is.
    Takes,
}

fn step() -> impl Strategy<Value = Step> {
    prop_oneof![
        4 => (0..2_i64, prop::bool::weighted(0.7)).prop_map(|(left_out, is_readable)| Step::Comes { left_out, is_readable }),
        2 => Just(Step::Breaks),
        1 => (1..3_usize).prop_map(|times| Step::Fails { times }),
        3 => Just(Step::Takes),
    ]
}

fn read_of(hub: &StandIn) -> LiveRead<StandIn> {
    LiveRead::new(
        hub.clone(),
        LiveStart::Earliest,
        10,
        Duration::from_secs(10),
        at_once(),
    )
}

async fn plays(steps: &[Step], hands_over: HandsOver) -> Result<(), TestCaseError> {
    let (broken, sound) = (StandIn::new(hands_over, 3), StandIn::new(hands_over, 3));
    let (mut read, mut other) = (read_of(&broken), read_of(&sound));
    // Whole items, in the form of the shared cases.
    let (mut lines, mut expected) = (Vec::new(), Vec::new());
    let asked = json!({ "include_offset": true });
    let mut number = -1;
    for step in steps.iter().chain([&Step::Takes]) {
        match *step {
            Step::Comes {
                left_out,
                is_readable,
            } => {
                number += 1 + left_out;
                let message = if is_readable {
                    message(number)
                } else {
                    unreadable(number)
                };
                broken.gets(number, message.clone());
                sound.gets(number, message);
            }
            Step::Breaks => broken.ends(EndingKind::ConnectionFailed, None),
            Step::Fails { times } => {
                let failure = (EndingKind::TooBusy, Place::OpeningTheReceiver, None);
                broken.fails_openings(std::iter::repeat_n(failure, times));
            }
            Step::Takes => {
                prop_assert!(takes(&mut read, &asked, &mut lines).await);
                prop_assert!(takes(&mut other, &asked, &mut expected).await);
                prop_assert_eq!(&lines, &expected);
            }
        }
    }
    Ok(())
}

proptest! {
    #[test]
    fn breaks_leave_no_sign(steps in vec(step(), 1..60), one in any::<bool>()) {
        let hands_over = if one { HandsOver::One } else { HandsOver::All };
        let runtime = Builder::new_current_thread().enable_time().start_paused(true).build().unwrap();
        runtime.block_on(plays(&steps, hands_over))?;
    }
}
