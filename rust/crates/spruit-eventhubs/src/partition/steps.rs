//! The rules by which a read goes over a partition's files, as a machine: it says what it needs next, and is told what came.
//!
//! It asks for two things, a file and its next block, and it waits for neither: whoever drives it does. So the rules are the same for files in memory
//! and in storage, and a read that is given up in the middle of a wait loses nothing. It knows how many files there are and the place of each, and
//! nothing of names, bytes, requests or clocks.

use super::{Gap, GapReason};
use crate::event::error::EventError;
use crate::event::judge::Head;
use crate::event::position::EventPosition;

/// What is to be done now. It changes only when the machine is told something.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum FilesStep {
    /// Open this file of the list from its beginning. The one that was open is not needed any more.
    OpenFile(usize),
    /// Get the next block of the open file.
    NextBlock,
    /// Hand this to the program, without waiting for anything. Once the program asks for more, [`FilesSteps::goes_on`] follows.
    Give(Given),
    /// The list is over.
    End,
    /// The read ends with the error that [`FilesSteps::take_failure`] gives.
    Failed,
}

/// What comes out.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Given {
    Gap(Gap),
    /// Events of the block that the machine was told of last.
    Events(Span),
}

/// Good events that follow each other in a block, at least one.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct Span {
    pub(crate) first: usize,
    /// The place behind the last one.
    pub(crate) end: usize,
    /// The merge time before the first one (MERGE-2): the greatest of the enqueued times of all events before it in this read, and of the merge time that a checkpoint has brought.
    /// `None` if there is neither.
    pub(crate) merge_time_before: Option<i64>,
}

/// Why a file, or the rest of it, cannot be had.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum FailureKind {
    ChangedOrGone,
    /// It has a schema or a codec that Spruit does not read.
    Refused,
    /// The decoder has gone over a limit, or storage needs somebody to act.
    SomebodyHasToAct,
    /// A request has failed for good.
    RequestFailed,
    Damaged,
    InArchiveTier,
    /// Nothing is wrong with the file: there is no memory, or the runtime has ended.
    CannotGoOn,
}

/// Why the read ends.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct Failure<E> {
    /// The place in the list of the file at fault.
    pub(crate) file: usize,
    pub(crate) cause: Cause<E>,
    pub(crate) new_start: Option<NewStart>,
}

/// What is wrong with the file.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) enum Cause<E> {
    /// The error with which the machine was told so. It never looks into it.
    File(FailureKind, E),
    /// An event cannot come out.
    Event(EventError),
}

/// The number at which a new read can start (ITEM-22).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum NewStart {
    /// The first event behind the file has it. If the program has had an event, it counts only if it is greater than that one's number. The machine
    /// does not know what the program has had.
    Behind(i64),
    /// The numbers seem to begin again at the event that is at fault, and this is its own (decision 0097). It counts as it is.
    BeginsAgain(i64),
}

/// See the module. `E` is the error of a file.
#[derive(Debug, Clone)]
pub(crate) struct FilesSteps<E> {
    files: usize,
    step: FilesStep,
    /// The place of the file that was asked for last.
    file: usize,
    /// Whether an event of that file has been seen. The first one is compared with the last event of an earlier file.
    has_begun: bool,
    /// The event with which the next one is compared.
    reference: Option<EventPosition>,
    merge_time: Option<i64>,
    waiting: Waiting<E>,
    /// The end of the read. While a new start is looked for behind the file, it is there already.
    failure: Option<Failure<E>>,
}

/// What a block has brought and is not given yet. It comes out in the order of the fields.
#[derive(Debug, Clone)]
struct Waiting<E> {
    gap: Option<Gap>,
    events: Option<Span>,
    failure: Option<Failure<E>>,
    /// A file that has to be opened then. Only a read that begins behind a search has one.
    file: Option<usize>,
}

impl FailureKind {
    /// Whether the file cannot be used, so that a new read has to start behind it. Otherwise it is not to be left out (ITEM-22).
    fn makes_the_file_useless(self) -> bool {
        match self {
            Self::ChangedOrGone | Self::Refused | Self::Damaged => true,
            Self::SomebodyHasToAct
            | Self::RequestFailed
            | Self::InArchiveTier
            | Self::CannotGoOn => false,
        }
    }
}

impl<E> Cause<E> {
    fn makes_the_file_useless(&self) -> bool {
        match self {
            Self::File(kind, _) => kind.makes_the_file_useless(),
            Self::Event(_) => true,
        }
    }
}

impl<E> Default for Waiting<E> {
    fn default() -> Self {
        Self {
            gap: None,
            events: None,
            failure: None,
            file: None,
        }
    }
}

impl<E> FilesSteps<E> {
    /// A read of so many files from the first event on.
    pub(crate) fn from_the_earliest(files: usize) -> Self {
        let mut steps = Self {
            files,
            step: FilesStep::End,
            file: 0,
            has_begun: false,
            reference: None,
            merge_time: None,
            waiting: Waiting::default(),
            failure: None,
        };
        steps.needs_file(0);
        steps
    }

    /// A read of so many files that goes on behind this event of an earlier one. The first event is compared with it, as at any step from one file to the next.
    #[cfg(feature = "storage")]
    pub(crate) fn behind(event: EventPosition, merge_time: Option<i64>, files: usize) -> Self {
        Self {
            reference: Some(event),
            merge_time,
            ..Self::from_the_earliest(files)
        }
    }

    /// A read that begins behind a search, in the file that is open at `file`. `reference` is the event behind which it goes on, and the gap item comes out first. What follows is the
    /// rest of a block, a failure, or [`FilesSteps::goes_on_with_file`].
    pub(crate) fn inside(
        files: usize,
        file: usize,
        reference: Option<EventPosition>,
        merge_time: Option<i64>,
        gap: Option<Gap>,
    ) -> Self {
        Self {
            step: FilesStep::NextBlock,
            file,
            has_begun: true,
            reference,
            merge_time,
            waiting: Waiting {
                gap,
                ..Waiting::default()
            },
            ..Self::from_the_earliest(files)
        }
    }

    /// The read that has begun behind a search goes on with this file of the list, and with no open one.
    pub(crate) fn goes_on_with_file(&mut self, file: usize) {
        if self.asked_for(self.step == FilesStep::NextBlock) {
            self.waiting.file = Some(file);
            self.gives_what_waits();
        }
    }

    /// The events that come out next, if any do before something else is needed.
    pub(crate) fn events_that_wait(&self) -> Option<Span> {
        match self.step {
            FilesStep::Give(Given::Events(span)) => Some(span),
            FilesStep::Give(Given::Gap(_)) => self.waiting.events,
            FilesStep::OpenFile(_) | FilesStep::NextBlock | FilesStep::End | FilesStep::Failed => {
                None
            }
        }
    }

    /// What to do now.
    pub(crate) fn step(&self) -> FilesStep {
        self.step
    }

    /// Why the read has ended. `None` before that, after an end without an error, and once it was taken.
    pub(crate) fn take_failure(&mut self) -> Option<Failure<E>> {
        if self.step == FilesStep::Failed {
            self.failure.take()
        } else {
            None
        }
    }

    /// The error that is to come, if it is one of these, without what stands in front of it and without a new start that is still looked for. The read has ended then.
    pub(crate) fn take_what_waits(
        &mut self,
        is_one: impl FnOnce(&Cause<E>) -> bool,
    ) -> Option<Failure<E>> {
        let failure = if self.failure.is_some() {
            &mut self.failure
        } else {
            &mut self.waiting.failure
        };
        failure.take_if(|failure| is_one(&failure.cause))
    }

    /// Why the read ends, while only a new start is still looked for behind the file.
    #[cfg(feature = "storage")]
    pub(crate) fn why_it_fails(&self) -> Option<&Cause<E>> {
        self.failure.as_ref().map(|failure| &failure.cause)
    }

    /// Whether the read has its error already, and only a new start is still looked for behind the file.
    pub(crate) fn has_failed(&self) -> bool {
        self.failure.is_some()
    }

    /// The file is open, and none of its blocks has been read.
    pub(crate) fn opened(&mut self) {
        if self.asked_for(matches!(self.step, FilesStep::OpenFile(_))) {
            self.step = FilesStep::NextBlock;
        }
    }

    /// The next block, whole, with its events as they are stored. There can be none.
    pub(crate) fn block<'e>(&mut self, events: impl IntoIterator<Item = Head<'e>>) {
        self.block_from(0, events);
    }

    /// The same, and the read begins at this place of the block.
    pub(crate) fn block_from<'e>(
        &mut self,
        from: usize,
        events: impl IntoIterator<Item = Head<'e>>,
    ) {
        if !self.asked_for(self.step == FilesStep::NextBlock) {
            return;
        }
        let mut events = events.into_iter().enumerate().skip(from).peekable();
        let Some((_, first)) = events.peek().copied() else {
            return;
        };
        if self.failure.is_some() {
            self.has_found_behind(first);
            return;
        }
        let mut new_start = None;
        if !self.has_begun {
            self.has_begun = true;
            self.waiting.gap = self.gap_before(first);
            new_start = self.begins_again_at(first);
        }
        let merge_time_before = self.merge_time;
        let mut end = from;
        for (place, event) in events {
            let last = self.reference.map(|last| last.sequence_number);
            match event.judge(last) {
                Ok(position) => {
                    self.merge_time = self
                        .merge_time
                        .max(Some(position.enqueued_time.unix_milliseconds()));
                    self.reference = Some(position);
                    end = place.saturating_add(1);
                }
                Err(unfit) => {
                    let cause = Cause::Event(EventError {
                        fault: unfit.fault,
                        place,
                        sequence_number: event.sequence_number,
                        enqueued_time: unfit.enqueued_time,
                    });
                    self.waiting.failure = Some(self.failure_of_the_file(cause, new_start));
                    break;
                }
            }
        }
        self.waiting.events = (end > from).then_some(Span {
            first: from,
            end,
            merge_time_before,
        });
        self.gives_what_waits();
    }

    /// The file has no further block.
    pub(crate) fn file_is_over(&mut self) {
        if self.asked_for(self.step == FilesStep::NextBlock) {
            self.needs_file(self.file.saturating_add(1));
        }
    }

    /// The file could not be opened, or its next block could not be had.
    pub(crate) fn file_fails(&mut self, kind: FailureKind, error: E) {
        let is_asked = matches!(self.step, FilesStep::OpenFile(_) | FilesStep::NextBlock);
        if !self.asked_for(is_asked) {
            return;
        }
        if self.failure.is_some() {
            // The search behind a file gives up at the first thing that goes wrong, and the first error stands.
            self.step = FilesStep::Failed;
        } else {
            self.waiting.failure = Some(self.failure_of_the_file(Cause::File(kind, error), None));
            self.gives_what_waits();
        }
    }

    /// The program has what was given, and asks for more.
    pub(crate) fn goes_on(&mut self) {
        if self.asked_for(matches!(self.step, FilesStep::Give(_))) {
            self.gives_what_waits();
        }
    }

    /// If the machine is told something that it has not asked for, whoever drives it has a fault. Then nothing changes.
    fn asked_for(&self, is_asked: bool) -> bool {
        debug_assert!(is_asked, "it asked for {:?}", self.step);
        is_asked
    }

    fn needs_file(&mut self, file: usize) {
        self.step = if file < self.files {
            self.file = file;
            self.has_begun = false;
            FilesStep::OpenFile(file)
        } else if self.failure.is_some() {
            FilesStep::Failed
        } else {
            FilesStep::End
        };
    }

    fn gives_what_waits(&mut self) {
        if let Some(gap) = self.waiting.gap.take() {
            self.step = FilesStep::Give(Given::Gap(gap));
        } else if let Some(events) = self.waiting.events.take() {
            self.step = FilesStep::Give(Given::Events(events));
        } else if let Some(failure) = self.waiting.failure.take() {
            self.fails(failure);
        } else if let Some(file) = self.waiting.file.take() {
            self.needs_file(file);
        } else {
            self.step = FilesStep::NextBlock;
        }
    }

    fn failure_of_the_file(&self, cause: Cause<E>, new_start: Option<NewStart>) -> Failure<E> {
        Failure {
            file: self.file,
            cause,
            new_start,
        }
    }

    /// The read ends. If the file cannot be used, a new start is looked for behind it first.
    fn fails(&mut self, failure: Failure<E>) {
        let looks_behind = failure.new_start.is_none() && failure.cause.makes_the_file_useless();
        self.failure = Some(failure);
        if looks_behind {
            self.needs_file(self.file.saturating_add(1));
        } else {
            self.step = FilesStep::Failed;
        }
    }

    /// The first event behind the failed file. Its number is not compared with anything here (see [`NewStart::Behind`]).
    fn has_found_behind(&mut self, first: Head<'_>) {
        if let (Ok(position), Some(failure)) = (first.judge(None), &mut self.failure) {
            failure.new_start = Some(NewStart::Behind(position.sequence_number));
        }
        self.step = FilesStep::Failed;
    }

    /// The gap item before the first event of a file, if a number lies between it and the event before it (ITEM-18, "From blob to blob").
    fn gap_before(&self, first: Head<'_>) -> Option<Gap> {
        let last_known = self.reference?;
        // There is no number after the greatest, and so none that could be missing.
        let next = last_known.sequence_number.checked_add(1)?;
        (first.sequence_number > next).then_some(Gap {
            reason: GapReason::FilesContinuityUnproven,
            last_known: Some(last_known),
            next_found: first.position(),
        })
    }

    /// Whether the numbers seem to begin again at the first event of a file: it is later than the event before it, by any time, and its number is
    /// not greater (ITEM-22).
    fn begins_again_at(&self, first: Head<'_>) -> Option<NewStart> {
        let last = self.reference?;
        let position = first.judge(None).ok()?;
        let begins_again = position.sequence_number <= last.sequence_number
            && position.enqueued_time > last.enqueued_time;
        begins_again.then_some(NewStart::BeginsAgain(position.sequence_number))
    }
}
