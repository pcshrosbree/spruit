//! Which endings of a receiver allow another try, and what the retry strategy hears of them (decision 0110, ITEM-25).

use super::hub::{Condition, Ending, EndingKind, Step};
use crate::retry::{RetryFailure, StorageMemory};

/// What the strategy hears of an ending. `None` if there is no other try: only a person can mend it, or the hub has refused the place.
pub(super) fn failure_of(ending: &Ending) -> Option<RetryFailure> {
    let was_open = ending.step == Step::Receiving;
    Some(match ending.kind {
        EndingKind::TakenOver
        | EndingKind::RightRefused
        // By decision 0110, point 7, if it was fetched for this try. The opening has to see to that.
        | EndingKind::TokenRefused
        | EndingKind::PlaceRefused
        | EndingKind::OffsetTooLong
        | EndingKind::BrokenAnswer
        | EndingKind::AnotherLink(_)
        | EndingKind::MessageTooLarge
        | EndingKind::NoRuntime
        | EndingKind::SpruitIsAtFault => return None,
        EndingKind::NotFound if ending.step == Step::FindingTheName => RetryFailure::HostNotFound,
        EndingKind::NotFound => return None,
        EndingKind::NoToken => RetryFailure::NoToken,
        EndingKind::TokenRanOut if was_open => RetryFailure::BrokenOff,
        EndingKind::TokenRanOut => RetryFailure::NoToken,
        EndingKind::TooManyReaders => RetryFailure::TooManyReaders,
        EndingKind::TooBusy => RetryFailure::Busy,
        // The wait for a token is part of the login, but has no connection yet.
        EndingKind::ConnectionFailed | EndingKind::OutOfMemory
            if ending.step == Step::SigningIn && ending.connection.is_none() =>
        {
            RetryFailure::NoConnection
        }
        EndingKind::ConnectionFailed | EndingKind::OutOfMemory => match ending.step {
            Step::FindingTheName | Step::Connecting | Step::SecuringTheConnection => {
                RetryFailure::NoConnection
            }
            Step::SigningIn | Step::OpeningTheReceiver | Step::Receiving => RetryFailure::BrokenOff,
        },
        EndingKind::OpeningTookTooLong => RetryFailure::NoAnswer,
        EndingKind::ClosedWithoutReason if was_open => RetryFailure::BrokenOff,
        EndingKind::ClosedWithoutReason => RetryFailure::Unknown,
        EndingKind::Other => by_condition(ending.condition, was_open),
    })
}

/// The kind alone doesn't say why.
fn by_condition(condition: Option<Condition>, was_open: bool) -> RetryFailure {
    match condition {
        Some(Condition::InternalError | Condition::Timeout) => RetryFailure::ServerError,
        Some(Condition::ServerBusy) => RetryFailure::Busy,
        // It ends the whole connection.
        Some(Condition::ConnectionForced) => RetryFailure::BrokenOff,
        None | Some(Condition::DetachForced | Condition::EntityUpdated) if was_open => {
            RetryFailure::BrokenOff
        }
        None
        | Some(
            Condition::DetachForced
            | Condition::EntityUpdated
            | Condition::LinkStolen
            | Condition::UnauthorizedAccess
            | Condition::NotFound
            | Condition::ResourceLimitExceeded
            | Condition::MessageSizeExceeded
            | Condition::ArgumentError
            | Condition::InvalidOffset
            | Condition::Unknown,
        ) => RetryFailure::Unknown,
    }
}

/// Writes down what has worked before this ending: an opening needs a token first, and then the host's name. The wait for the token counts as part of
/// the login, but has no connection yet.
pub(super) fn notes_what_worked(ending: &Ending, hub: &StorageMemory) {
    if ending.step == Step::SigningIn && ending.connection.is_none() {
        return;
    }
    hub.token_came();
    if ending.step != Step::FindingTheName {
        hub.name_was_found();
    }
}
