//! What is different while a read of the hub decides a switch after a stall of Capture (decision 0187): the hub has held a later event than the files, so
//! a silent receiver and one answer aren't enough to call events lost. Nor does any answer confirm the place.

use tokio::time::Instant;

use super::{LiveRead, LiveReadError, Said};
use crate::live::hub::HubPartition;
use crate::live::hub_question::HubQuestion;
use crate::live::jump_check::RepeatedQuestion;

/// Until the switch has an outcome.
#[derive(Debug, Default)]
pub(super) struct ForcedSwitch {
    /// The hub has been asked for its newest event since the receiver was opened. From then on, the silence says when it is asked again.
    has_been_asked: bool,
    /// Two receivers, one after the other, have brought nothing, and the hub has named this. It is a loss unless something comes after all.
    both_were_silent: Option<Said>,
    /// An answer time has run out, or a try has failed.
    has_waited: bool,
}

impl ForcedSwitch {
    pub(super) fn is_opened(&mut self) {
        self.has_been_asked = false;
    }

    pub(super) fn is_asked(&mut self) {
        self.has_been_asked = true;
        self.has_waited = true;
    }

    /// The receiver has gone before it brought anything. So nothing is known of the place, and all begins anew.
    pub(super) fn try_failed(&mut self) {
        self.both_were_silent = None;
        self.has_waited = true;
    }

    /// Another answer time has run out.
    pub(super) fn has_waited_again(&mut self) {
        self.has_waited = true;
    }

    /// Nothing comes any more. What has come still decides the switch.
    pub(super) fn read_is_over(&mut self) {
        self.both_were_silent = None;
    }

    pub(super) fn is_silent_again(&mut self, said: Option<Said>) {
        self.both_were_silent = said;
    }

    /// Whether the receiver has the answer time from its opening on, and the hub is asked after that.
    pub(super) fn is_new(&self) -> bool {
        !self.has_been_asked && self.both_were_silent.is_none()
    }

    /// Whether the hub is asked again after a silence.
    pub(super) fn counts_the_silence(&self) -> bool {
        self.both_were_silent.is_none()
    }
}

impl<P: HubPartition + HubQuestion> LiveRead<P>
where
    P::Receiver: 'static,
{
    /// The read decides a switch after a stall. To be called before anything else is.
    pub(crate) fn decides_a_switch(&mut self) {
        self.forced = Some(ForcedSwitch::default());
    }

    /// Comes back once the hub's first event has been met, two receivers have brought nothing, or the read has ended. Nothing is taken by that.
    pub(crate) async fn settles_the_switch(&mut self) {
        while !self.both_were_silent() && !self.steps.has_met_an_event() && !self.is_over() {
            self.goes_on().await;
        }
    }

    /// Whether the hub's first event has come, or the read has ended.
    pub(crate) fn has_met_its_first_event(&self) -> bool {
        self.steps.has_met_an_event() || self.is_over()
    }

    pub(crate) fn is_deciding(&self) -> bool {
        self.forced.is_some()
    }

    /// Whether all that the hub has named has gone, if nothing comes after all.
    pub(crate) fn both_were_silent(&self) -> bool {
        let was_silent = |forced: &ForcedSwitch| forced.both_were_silent.is_some();
        self.forced.as_ref().is_some_and(was_silent) && !self.steps.has_met_an_event()
    }

    /// Something has come. If the program was away meanwhile, an event goes before an answer time that ran out, but that time still counts as waiting.
    pub(super) fn counts_what_ran_out(&mut self, open_since: Instant, looks: bool) {
        let Some(forced) = &mut self.forced else {
            return;
        };
        let has_run_out = |question: &RepeatedQuestion| question.has_run_out(self.answer_time);
        if self.question.as_ref().is_some_and(has_run_out)
            || ((looks || forced.is_new()) && open_since.elapsed() >= self.answer_time)
        {
            forced.has_waited_again();
        }
    }

    /// Whether the read has waited for the hub since the files were listed last.
    pub(crate) fn has_waited(&self) -> bool {
        self.forced.as_ref().is_some_and(|forced| forced.has_waited)
    }

    /// A listing of the files is through.
    pub(crate) fn files_are_listed(&mut self) {
        if let Some(forced) = &mut self.forced {
            forced.has_waited = false;
        }
    }

    /// The switch has its outcome, and the usual rules hold from here on. If both receivers were silent, the gap item for that is ready now.
    pub(crate) fn has_switched(&mut self) {
        let is_a_loss = self.both_were_silent();
        let said = self
            .forced
            .take()
            .and_then(|forced| forced.both_were_silent);
        if is_a_loss {
            match self.last_event() {
                Ok(last) => self.looked_in_vain(last, said),
                Err(error) => self.fails(LiveReadError::from(error)),
            }
        }
    }
}
