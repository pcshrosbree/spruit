//! Finds out what a jump in the numbers of a live read means, by asking the hub (decision 0163).
//!
//! What follows from an answer stands in `steps.rs`. This has the times: how long the hub is asked, how often, and when it is left alone.

use std::pin::{Pin, pin};
use std::task::{Context, Poll, Waker};
use std::time::Duration;

use tokio::task::unconstrained;
use tokio::time::Instant;

use super::hub_question::{AfterNoRange, HubQuestion, NoRange};
use super::names::Names;
use super::silence::newest_of;
use super::steps::Known;
use crate::partition::known_events::{KnownEvent, LowestAndHighest};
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
    /// The oldest number and the newest event of the answer that `known` has come from. They count as named only once the messages in hand are through: the answer goes past
    /// every jump among them, so it could push out the very event that a jump passes over.
    settled_by: Option<(i64, KnownEvent)>,
    question: Option<RepeatedQuestion>,
}

/// What all answers so far have named, also those that were too old to decide anything. They can still show a loss.
#[derive(Debug, Default, Clone, Copy)]
pub(crate) struct Heard {
    greatest_oldest: Option<i64>,
    greatest_newest: Option<i64>,
    /// Only events behind this number are still to come. `None` if all are.
    behind: Option<i64>,
    /// Of the events that answers have named, as the newest one or the oldest.
    to_come: Names,
}

impl Heard {
    /// Whether the hub has ever named an event with a greater number.
    pub(crate) fn has_named_more_than(self, number: i64) -> bool {
        self.greatest_newest.is_some_and(|newest| newest > number)
    }

    /// The greatest number that the hub has ever named.
    pub(crate) fn greatest_newest(self) -> Option<i64> {
        self.greatest_newest
    }

    /// The hub has said nothing yet that counts for a stream that has begun.
    pub(crate) fn nothing_since_the_stream_began() -> Self {
        let mut heard = Self::default();
        heard.to_come.goes_on_behind(i64::MIN);
        heard
    }

    /// Nothing up to this number is to come, and the stream hasn't given an event yet.
    pub(crate) fn starts_behind(&mut self, number: i64) {
        self.behind = Some(number);
        self.to_come.lets_go_up_to(number);
    }

    /// The stream goes on behind this number: that of the last event that it has given, or of the one from which it goes on.
    pub(crate) fn goes_on_behind(&mut self, number: i64) {
        self.behind = Some(number);
        self.to_come.goes_on_behind(number);
    }

    /// Whether the stream has given an event, or goes on from one.
    pub(crate) fn has_begun(&self) -> bool {
        self.to_come.has_begun()
    }

    /// The events that are still to come and that the hub has named, the lowest one and the highest. They exist, whatever a later answer says. They count only once the stream
    /// has begun.
    pub(crate) fn still_to_come(&self) -> LowestAndHighest {
        self.to_come.lowest_and_highest()
    }

    /// Gives the number of the newest event, if there has been one.
    ///
    /// This comes before a look can refute the answer (decision 0188, point 2). Only a start at a time has such looks, and once it is over, only what it has let count
    /// stays.
    pub(super) fn takes(&mut self, range: &PartitionRange) -> Option<i64> {
        let (oldest, newest) = named_by(range)?;
        self.has_named(oldest, newest);
        Some(newest.number())
    }

    /// An answer gives no time of the oldest event. If it names one number as both, that is one event.
    pub(super) fn has_named(&mut self, oldest: i64, newest: KnownEvent) {
        self.greatest_oldest = self.greatest_oldest.max(Some(oldest));
        self.greatest_newest = self.greatest_newest.max(Some(newest.number()));
        let oldest = (oldest != newest.number()).then_some(KnownEvent::Number(oldest));
        for event in oldest.into_iter().chain([newest]) {
            if self.behind.is_none_or(|behind| event.number() > behind) {
                self.to_come.adds(event);
            }
        }
    }

    /// Within one history the oldest number never falls, so a lower one is older.
    pub(super) fn oldest(self) -> Option<i64> {
        self.greatest_oldest
    }
}

/// The oldest number of an answer, and its newest event. `None` if the partition never had one.
fn named_by(range: &PartitionRange) -> Option<(i64, KnownEvent)> {
    let PartitionRange::HadEvents { oldest, newest, .. } = *range else {
        return None;
    };
    let event = newest_of(range).map_or(KnownEvent::Number(newest), KnownEvent::Event);
    Some((oldest, event))
}

impl JumpCheck {
    pub(super) fn new(answer_time: Duration) -> Self {
        Self {
            answer_time,
            known: None,
            unproven_since: None,
            heard: Heard::default(),
            settled_by: None,
            question: None,
        }
    }

    /// Where the answers to other questions of the read go too.
    pub(super) fn heard(&mut self) -> &mut Heard {
        &mut self.heard
    }

    /// What the hub has named and is still to come. For the messages in hand, an answer that has settled a jump among them doesn't count yet.
    pub(super) fn named(&self) -> LowestAndHighest {
        self.heard.still_to_come()
    }

    /// More messages are about to come. An answer from before can't show that nothing is missing among them. But what it has named can be to come from here on.
    pub(super) fn forgets_the_answer(&mut self) {
        self.known = None;
        if let Some((oldest, newest)) = self.settled_by.take() {
            self.heard.has_named(oldest, newest);
        }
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
            (self.question).get_or_insert_with(|| RepeatedQuestion::begins(hub, Some(greatest())));
        let outcome = question
            .ends(hub, self.answer_time, &mut self.heard, |_| ())
            .await;
        self.question = None;
        let known = match outcome? {
            Ok(Useful { range, before }) => named_by(&range).map_or(Known::NotProven, |named| {
                self.settled_by = Some(named);
                self.heard.to_come = Names::Begun(before);
                Known::Answered {
                    oldest: self.heard.greatest_oldest.unwrap_or(named.0),
                }
            }),
            Err(_) => Known::NotProven,
        };
        if known == Known::NotProven {
            self.unproven_since = Some(Instant::now());
        }
        Ok(*self.known.insert(known))
    }
}

/// An answer that helps.
pub(crate) struct Useful {
    pub(crate) range: PartitionRange,
    /// What was still to come before it, of all that the hub had named.
    before: LowestAndHighest,
}

/// Why there is no answer that helps.
#[derive(Debug, Clone, PartialEq, Eq, thiserror::Error)]
pub(crate) enum NotUseful {
    /// The last try had no answer.
    #[error(transparent)]
    Failed(NoRange),
    /// The last answer was older than an event that the hub had given, or than an answer before it.
    #[error("its last answer was too old")]
    TooOld,
    #[error("no answer came in time")]
    NoneCame,
}

/// One question that is asked until an answer helps, or none can.
pub(crate) struct RepeatedQuestion {
    /// The number that an answer has to reach. The event with it is in hand, so a lower answer is older than that event, and doesn't say
    /// what the hub had removed by then. Without such a number, each answer helps as it is.
    reach: Option<i64>,
    /// When the first try went out.
    began: Instant,
    /// When the last one did.
    last_try: Instant,
    /// `None` between two tries.
    answer: Option<Answer>,
    /// What has come of the last try that is over.
    so_far: NotUseful,
}

impl RepeatedQuestion {
    pub(crate) fn begins(hub: &impl HubQuestion, reach: Option<i64>) -> Self {
        let now = Instant::now();
        Self {
            reach,
            began: now,
            last_try: now,
            answer: Some(Box::pin(hub.asks())),
            so_far: NotUseful::NoneCame,
        }
    }

    /// Whether the hub has been asked for the whole of this time.
    pub(super) fn has_run_out(&self, answer_time: Duration) -> bool {
        self.began.elapsed() >= answer_time
    }

    /// Nobody needs an answer any more. One that is there by now is still heard, also by `each`, and no other question goes out.
    ///
    /// # Errors
    ///
    /// The question had failed in a way that ends the read.
    pub(super) fn gives_up(
        self,
        heard: &mut Heard,
        each: impl FnOnce(&PartitionRange),
    ) -> Result<(), NoRange> {
        let Some(answer) = self.answer else {
            return Ok(());
        };
        // One look, also if the task has used up its turn. Nobody waits for more, so nobody has to be woken.
        let look = pin!(unconstrained(answer)).poll(&mut Context::from_waker(Waker::noop()));
        let Poll::Ready(there) = look else {
            return Ok(());
        };
        match there {
            Ok(range) => {
                heard.takes(&range);
                each(&range);
                Ok(())
            }
            Err(why) if why.then() == AfterNoRange::EndTheRead => Err(why),
            Err(_) => Ok(()),
        }
    }

    /// The answer that helps, or why there is none within the answer time. `each` hears all answers, also those that don't help. If the future is dropped, the
    /// question goes on.
    ///
    /// # Errors
    ///
    /// The read has to end with this.
    pub(crate) async fn ends(
        &mut self,
        hub: &impl HubQuestion,
        answer_time: Duration,
        heard: &mut Heard,
        mut each: impl FnMut(&PartitionRange),
    ) -> Result<Result<Useful, NotUseful>, NoRange> {
        loop {
            let Some(answer) = &mut self.answer else {
                tokio::select! {
                    // If both are over, no other question goes out.
                    biased;
                    () = passes(self.began, answer_time) => return Ok(Err(self.so_far.clone())),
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
                () = passes(self.began, answer_time) => return Ok(Err(self.so_far.clone())),
            };
            self.answer = None;
            match answer {
                Ok(range) => {
                    let (before, greatest) = (heard.still_to_come(), heard.greatest_newest);
                    let newest = heard.takes(&range);
                    each(&range);
                    let helps = self.reach.is_none_or(|reach| {
                        // One that names less than an answer before it is older than that one.
                        newest.is_some_and(|newest| newest >= reach && Some(newest) >= greatest)
                    });
                    if helps {
                        return Ok(Ok(Useful { range, before }));
                    }
                    self.so_far = NotUseful::TooOld;
                }
                Err(why) => match why.then() {
                    AfterNoRange::AskAgain => self.so_far = NotUseful::Failed(why),
                    AfterNoRange::GiveUp => return Ok(Err(NotUseful::Failed(why))),
                    AfterNoRange::EndTheRead => return Err(why),
                },
            }
        }
    }
}
