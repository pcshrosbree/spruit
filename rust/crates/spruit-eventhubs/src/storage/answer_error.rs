//! The end of a request that has not brought what was asked for.

use super::Unusable;
use super::answer_head::AnswerHead;

/// Another try would not help: storage has answered with something else, or the request could not go out.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct AnswerError {
    pub(crate) why: Unusable,
    /// `None` if the request did not go out.
    pub(crate) head: Option<AnswerHead>,
}
