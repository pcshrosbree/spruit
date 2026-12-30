//! Finds out what a jump in the numbers of a live read means, by asking the hub (decision 0163).
//!
//! What follows from an answer stands in `steps.rs`. This has the times: how long the hub is asked, how often, and when it is left alone.

use std::pin::Pin;
use std::time::Duration;

use tokio::time::Instant;

use super::hub_question::{AfterNoRange, HubQuestion, NoRange};
use super::steps::Known;
use crate::question::PartitionRange;
use crate::retry::clock::passes;

/// At least so long lies between the beginnings of two tries at one jump.
const BETWEEN_TWO_QUESTIONS: Duration = Duration::from_secs(1);

/// So long no question goes out once it is clear that no answer helps.
const REST: Duration = Duration::from_secs(30);

type Answer = Pin<Box<dyn Future<Output = Result<PartitionRange, NoRange>> + Send>>;

/// See the module. It has one question under way at most.
pub(super) struct JumpCheck {
    /// So long the hub is asked at one jump, all tries together.
    answer_time: Duration,
    /// What is known for all jumps among the messages in hand.
    known: Option<Known>,
    /// When it last turned out that nothing can be proven. A jump that brings no question doesn't change it.
    unproven_since: Option<Instant>,
    heard: Heard,
    question: Option<RepeatedQuestion>,
}

/// What all answers of the read have named so far, also those that were too old to decide anything. They can still show a loss.
#[derive(Default)]
struct Heard {
    greatest_oldest: Option<i64>,
    greatest_newest: Option<i64>,
}

impl Heard {
    fn takes(&mut self, oldest: i64, newest: i64) {
        self.greatest_oldest = self.greatest_oldest.max(Some(oldest));
        self.greatest_newest = self.greatest_newest.max(Some(newest));
    }
}

impl JumpCheck {
    pub(super) fn new(answer_time: Duration) -> Self {
        Self {
            answer_time,
            known: None,
            unproven_since: None,
            heard: Heard::default(),
            question: None,
        }
    }

    /// More messages are about to come. An answer from before can't show that nothing is missing among them.
    pub(super) fn forgets_the_answer(&mut self) {
        self.known = None;
    }

    /// Comes back once it is known what the jumps among the messages in hand mean. `greatest` gives the greatest number in hand.
    ///
    /// If the future is dropped, a question that is under way goes on, and so does its time. But no other one goes out until the next call.
    ///
    /// # Errors
    ///
    /// The read has to end with this.
    pub(super) async fn settles<Q: HubQuestion>(
        &mut self,
        hub: &Q,
        greatest: impl FnOnce() -> i64,
    ) -> Result<Known, NoRange> {
        if let Some(known) = self.known {
            return Ok(known);
        }
        if (self.unproven_since).is_some_and(|since| since.elapsed() < REST) {
            return Ok(Known::NotProven);
        }
        let question =
            (self.question).get_or_insert_with(|| RepeatedQuestion::begins(hub, greatest()));
        let outcome = question.ends(hub, self.answer_time, &mut self.heard).await;
        self.question = None;
        let known = outcome?;
        if known == Known::NotProven {
            self.unproven_since = Some(Instant::now());
        }
        Ok(*self.known.insert(known))
    }
}

/// One question that is asked until an answer helps, or none can.
struct RepeatedQuestion {
    /// The number that an answer has to reach. The event with it is in hand, so a lower answer is older than that event, and doesn't say
    /// what the hub had removed by then.
    reach: i64,
    /// When the first try went out.
    began: Instant,
    /// When the last one did.
    last_try: Instant,
    /// `None` between two tries.
    answer: Option<Answer>,
}

impl RepeatedQuestion {
    fn begins(hub: &impl HubQuestion, reach: i64) -> Self {
        let now = Instant::now();
        Self {
            reach,
            began: now,
            last_try: now,
            answer: Some(Box::pin(hub.asks())),
        }
    }

    async fn ends(
        &mut self,
        hub: &impl HubQuestion,
        answer_time: Duration,
        heard: &mut Heard,
    ) -> Result<Known, NoRange> {
        loop {
            let Some(answer) = &mut self.answer else {
                tokio::select! {
                    // If both are over, no other question goes out.
                    biased;
                    () = passes(self.began, answer_time) => return Ok(Known::NotProven),
                    () = passes(self.last_try, BETWEEN_TWO_QUESTIONS) => {}
                }
                self.last_try = Instant::now();
                self.answer = Some(Box::pin(hub.asks()));
                continue;
            };
            let answer = tokio::select! {
                // An answer that is there counts, however late the program looks.
                biased;
                answer = answer.as_mut() => answer,
                () = passes(self.began, answer_time) => return Ok(Known::NotProven),
            };
            self.answer = None;
            match answer {
                Ok(PartitionRange::HadEvents { oldest, newest, .. }) => {
                    // This answer goes past every jump, so it must not cover up what one before it has named inside.
                    let named_before = heard.greatest_newest;
                    heard.takes(oldest, newest);
                    // One that names less than an answer before it is older than that one.
                    let is_older = named_before.is_some_and(|named| newest < named);
                    if newest >= self.reach && !is_older {
                        return Ok(Known::Answered {
                            oldest: heard.greatest_oldest.unwrap_or(oldest),
                            named_before,
                        });
                    }
                }
                Ok(PartitionRange::NeverHadAnEvent) => {}
                Err(why) => match why.then() {
                    AfterNoRange::AskAgain => {}
                    AfterNoRange::GiveUp => return Ok(Known::NotProven),
                    AfterNoRange::EndTheRead => return Err(why),
                },
            }
        }
    }
}
