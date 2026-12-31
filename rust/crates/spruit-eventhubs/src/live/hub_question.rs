//! What the reader needs of a hub beside its messages: how far the partition goes.

use crate::question::PartitionRange;
use crate::retry::run::SharedPanic;

/// Asks a hub how far a partition goes.
///
/// It is a trait for the same two reasons as [`HubPartition`](super::hub::HubPartition): tests answer in the hub's place, and a layer for
/// faults can stand here (decision 0118). It can wait before it passes a question on, refuse it, or pass it on and lose the answer.
/// `a_layer_can_stand_around_a_question` shows it.
pub(crate) trait HubQuestion {
    /// Asks once. It tries nothing again, and has no time limit of its own.
    ///
    /// - It is called inside a runtime. The question begins with the call, and not only with the first poll. From then on it goes on by itself,
    ///   also while nobody polls the future, and an answer that has come waits there.
    /// - To drop the future ends the question with all that belongs to it, such as a task or a connection. That is over at once, and works
    ///   where no runtime is running any more, too.
    fn asks(&self) -> impl Future<Output = Result<PartitionRange, NoRange>> + Send + 'static;
}

/// Why a question has no answer. It has no text of the hub's, nor of a library's.
#[derive(Debug, Clone, PartialEq, Eq, thiserror::Error)]
pub(crate) enum NoRange {
    #[error("the credential gave no token")]
    NoToken,
    #[error("there was no connection to the hub")]
    NoConnection,
    #[error("the connection broke off before the answer was whole")]
    BrokenOff,
    #[error("the hub does not know the request")]
    RequestUnknown,
    /// The hub, the group or the partition.
    #[error("there is nothing under this name")]
    NotFound,
    #[error("the hub refused the right to ask, or the token")]
    RightRefused,
    #[error("the hub is too busy")]
    TooBusy,
    #[error("the hub had a fault of its own")]
    FaultOfTheHub,
    #[error("the hub's answer was not valid")]
    NotValid,
    #[error("memory ran out")]
    OutOfMemory,
    /// The one with which the token is fetched. Its panic goes on to the program.
    #[error("the program's own retry strategy panicked")]
    StrategyPanicked(SharedPanic),
    #[error("the question failed")]
    Other,
}

/// What a failed question means for the read.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum AfterNoRange {
    /// Another try can bring an answer.
    AskAgain,
    /// No other try would change anything.
    GiveUp,
    /// The read can't go on: this is no matter of the hub's.
    EndTheRead,
}

impl NoRange {
    /// By ITEM-18, "A jump in a live read".
    pub(crate) const fn then(&self) -> AfterNoRange {
        match self {
            Self::NoConnection
            | Self::BrokenOff
            | Self::TooBusy
            | Self::FaultOfTheHub
            | Self::NotValid => AfterNoRange::AskAgain,
            Self::NoToken
            | Self::RequestUnknown
            | Self::NotFound
            | Self::RightRefused
            | Self::Other => AfterNoRange::GiveUp,
            Self::OutOfMemory | Self::StrategyPanicked(_) => AfterNoRange::EndTheRead,
        }
    }
}
