//! How the stand-in answers the question how far its partition goes: by what it holds, or by what the test has told it to say.

use std::collections::{BTreeMap, VecDeque};
use std::pin::{Pin, pin};
use std::task::{Context, Poll, Waker};

use tokio::task::consume_budget;

use super::{StandIn, World};
use crate::Timestamp;
use crate::live::hub_question::{HubQuestion, NoRange};
use crate::live::reader::event_of;
use crate::question::PartitionRange;

pub(crate) type Answer = Result<PartitionRange, NoRange>;

#[derive(Debug, Default)]
pub(super) struct Questions {
    asked: usize,
    /// When the newest event was enqueued.
    newest_time: i64,
    /// Its offset.
    newest_offset: String,
    is_silent: bool,
    /// What the next questions get, in place of the truth.
    told: VecDeque<Answer>,
    under_way: BTreeMap<usize, UnderWay>,
}

#[derive(Debug, Default)]
struct UnderWay {
    answer: Option<Answer>,
    waits: Option<Waker>,
}

/// One question. It goes on in the hub, whether it is polled or not.
#[derive(Debug)]
pub(crate) struct StandInQuestion {
    hub: StandIn,
    number: usize,
}

/// An answer with these numbers.
pub(crate) fn range(oldest: i64, newest: i64) -> Answer {
    range_at(oldest, newest, 0)
}

/// The same with the time of the newest event.
pub(crate) fn range_at(oldest: i64, newest: i64, time: i64) -> Answer {
    Ok(PartitionRange::HadEvents {
        oldest,
        newest,
        offset: "secret".to_owned(),
        enqueued_time: Timestamp::new(time),
    })
}

impl Questions {
    /// A message without a usable time leaves the one before.
    pub(super) fn newest_is(&mut self, message: &[u8]) {
        if let Ok(event) = event_of(message) {
            self.newest_time = event.position.enqueued_time.unix_milliseconds();
            self.newest_offset = event.offset;
        }
    }
}

impl StandIn {
    /// The next questions get these answers, one each.
    pub(crate) fn is_told_to_say(&self, answers: impl IntoIterator<Item = Answer>) {
        self.world().questions.told.extend(answers);
    }

    /// From now on, no question gets an answer.
    pub(crate) fn answers_no_question(&self) {
        self.world().questions.is_silent = true;
    }

    /// Every question gets its answer now, and later ones at once.
    pub(crate) fn answers_questions(&self) {
        let mut world = self.world();
        world.questions.is_silent = false;
        let waiting: Vec<usize> = world.questions.under_way.keys().copied().collect();
        for number in waiting {
            world.answers(number);
        }
    }

    /// So many questions have been asked.
    pub(crate) fn questions(&self) -> usize {
        self.world().questions.asked
    }

    /// So many answers that it was told to give are still to come.
    pub(crate) fn has_left_to_say(&self) -> usize {
        self.world().questions.told.len()
    }

    /// So many are under way, or have an answer that nobody has taken.
    pub(crate) fn questions_under_way(&self) -> usize {
        self.world().questions.under_way.len()
    }
}

impl World {
    fn answers(&mut self, number: usize) {
        let truth = self.how_far_it_goes();
        let questions = &mut self.questions;
        let question = questions.under_way.get_mut(&number).unwrap();
        if question.answer.is_none() {
            question.answer = Some(questions.told.pop_front().unwrap_or(truth));
        }
        if let Some(waker) = question.waits.take() {
            waker.wake();
        }
    }

    /// By the table in `testdata/live/README.md`.
    fn how_far_it_goes(&self) -> Answer {
        if self.last_given < 0 {
            return Ok(PartitionRange::NeverHadAnEvent);
        }
        let oldest = self.held.keys().next().copied();
        Ok(PartitionRange::HadEvents {
            oldest: oldest.unwrap_or(self.last_given),
            newest: self.last_given,
            offset: self.questions.newest_offset.clone(),
            enqueued_time: Timestamp::new(self.questions.newest_time),
        })
    }
}

impl HubQuestion for StandIn {
    fn asks(&self) -> impl Future<Output = Answer> + Send + 'static {
        let mut world = self.world();
        let number = world.questions.asked;
        world.questions.asked += 1;
        (world.questions.under_way).insert(number, UnderWay::default());
        if !world.questions.is_silent {
            world.answers(number);
        }
        StandInQuestion {
            hub: self.clone(),
            number,
        }
    }
}

impl Future for StandInQuestion {
    type Output = Answer;

    fn poll(self: Pin<&mut Self>, context: &mut Context<'_>) -> Poll<Answer> {
        // The real one waits for a task, and tokio lets no such wait end once the turn is used up.
        if pin!(consume_budget()).poll(context).is_pending() {
            return Poll::Pending;
        }
        let mut world = self.hub.world();
        let question = world.questions.under_way.get_mut(&self.number).unwrap();
        if let Some(answer) = question.answer.take() {
            return Poll::Ready(answer);
        }
        question.waits = Some(context.waker().clone());
        Poll::Pending
    }
}

impl Drop for StandInQuestion {
    fn drop(&mut self) {
        self.hub.world().questions.under_way.remove(&self.number);
    }
}
