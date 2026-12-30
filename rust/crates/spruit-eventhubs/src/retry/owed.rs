//! What the strategy is owed for a wait that it has granted: one call of `ended` (decision 0090, point 8).

use std::fmt;

use super::programs_own::Shared;
use super::run::{PanicPayload, caught};
use super::strategy::RetryStrategy;
use super::{RetryContext, TryResult};

/// One call of `ended`, not made yet. Whoever has this makes it, or its drop does. So it is made once, whatever becomes of the request.
pub(crate) struct OwedEnd(Option<Call>);

struct Call {
    strategy: Shared<dyn RetryStrategy>,
    /// Those of the last question before it.
    words: RetryContext,
    result: TryResult,
}

impl OwedEnd {
    /// The strategy has granted a wait when it was asked with these words. As long as nothing else is known, the wait was abandoned.
    pub(crate) fn for_a_wait(strategy: Shared<dyn RetryStrategy>, words: RetryContext) -> Self {
        Self(Some(Call {
            strategy,
            words,
            result: TryResult::Abandoned,
        }))
    }

    /// The strategy was asked again, whether the try may go out.
    pub(crate) fn was_asked(&mut self, words: RetryContext) {
        if let Some(call) = &mut self.0 {
            call.words = words;
        }
    }

    /// What has come of the try. It counts from here on, also if nobody gets as far as [`OwedEnd::tell`].
    pub(crate) fn came_to(&mut self, result: TryResult) {
        if let Some(call) = &mut self.0 {
            call.result = result;
        }
    }

    /// Makes the call. If the strategy panics, that is the error.
    pub(crate) fn tell(mut self) -> Result<(), PanicPayload> {
        // It is used up before the call: that can panic, or never come back.
        self.0.take().map_or(Ok(()), Call::make)
    }
}

impl Drop for OwedEnd {
    /// Nobody is left who could hear of a panic.
    fn drop(&mut self) {
        if let Some(call) = self.0.take() {
            drop(call.make());
        }
    }
}

impl Call {
    fn make(self) -> Result<(), PanicPayload> {
        let Self {
            strategy,
            words,
            result,
        } = self;
        caught(|| strategy.ended(&words, result))
    }
}

impl fmt::Debug for OwedEnd {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        let result = self.0.as_ref().map(|call| call.result);
        formatter.debug_tuple("OwedEnd").field(&result).finish()
    }
}
