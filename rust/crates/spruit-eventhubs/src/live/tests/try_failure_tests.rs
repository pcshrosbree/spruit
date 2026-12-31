//! Which endings allow another try, by the table of decision 0110.

use crate::live::hub::{Condition, ConnectionNumber, Ending, EndingKind, NotAsAsked, Step};
use crate::live::try_failure::{failure_of, notes_what_worked};
use crate::retry::RetryFailure::{
    self, BrokenOff, Busy, HostNotFound, NoAnswer, NoConnection, NoToken, ServerError,
    TooManyReaders, Unknown,
};
use crate::retry::StorageMemory;

const OPENING: Step = Step::OpeningTheReceiver;
const OPEN: Step = Step::Receiving;

fn ending(kind: EndingKind, step: Step, condition: Option<Condition>) -> Ending {
    Ending {
        kind,
        step,
        condition,
        connection: matches!(step, Step::SigningIn | OPENING | OPEN).then_some(ConnectionNumber(1)),
    }
}

const OTHER: EndingKind = EndingKind::Other;

/// An ending, and what the strategy hears of it.
type Row = (EndingKind, Step, Option<Condition>, Option<RetryFailure>);

const ROWS: &[Row] = &[
    (
        EndingKind::TakenOver,
        OPEN,
        Some(Condition::LinkStolen),
        None,
    ),
    (EndingKind::RightRefused, OPENING, None, None),
    (EndingKind::TokenRefused, Step::SigningIn, None, None),
    (EndingKind::PlaceRefused, OPENING, None, None),
    (EndingKind::OffsetTooLong, OPENING, None, None),
    (EndingKind::BrokenAnswer, OPEN, None, None),
    (
        EndingKind::AnotherLink(NotAsAsked::Place),
        OPENING,
        None,
        None,
    ),
    (EndingKind::MessageTooLarge, OPEN, None, None),
    (EndingKind::NoRuntime, Step::SigningIn, None, None),
    (EndingKind::SpruitIsAtFault, OPEN, None, None),
    (
        EndingKind::NotFound,
        Step::FindingTheName,
        None,
        Some(HostNotFound),
    ),
    (
        EndingKind::NotFound,
        OPENING,
        Some(Condition::NotFound),
        None,
    ),
    (EndingKind::NoToken, Step::SigningIn, None, Some(NoToken)),
    (EndingKind::TokenRanOut, OPENING, None, Some(NoToken)),
    (EndingKind::TokenRanOut, OPEN, None, Some(BrokenOff)),
    (
        EndingKind::TooManyReaders,
        OPENING,
        None,
        Some(TooManyReaders),
    ),
    (EndingKind::TooBusy, OPENING, None, Some(Busy)),
    (
        EndingKind::ConnectionFailed,
        Step::FindingTheName,
        None,
        Some(NoConnection),
    ),
    (
        EndingKind::ConnectionFailed,
        Step::Connecting,
        None,
        Some(NoConnection),
    ),
    (
        EndingKind::ConnectionFailed,
        Step::SecuringTheConnection,
        None,
        Some(NoConnection),
    ),
    (
        EndingKind::ConnectionFailed,
        Step::SigningIn,
        None,
        Some(BrokenOff),
    ),
    (EndingKind::ConnectionFailed, OPENING, None, Some(BrokenOff)),
    (EndingKind::ConnectionFailed, OPEN, None, Some(BrokenOff)),
    (
        EndingKind::OutOfMemory,
        Step::Connecting,
        None,
        Some(NoConnection),
    ),
    (EndingKind::OutOfMemory, OPEN, None, Some(BrokenOff)),
    (
        EndingKind::OpeningTookTooLong,
        OPENING,
        None,
        Some(NoAnswer),
    ),
    (
        EndingKind::ClosedWithoutReason,
        OPENING,
        None,
        Some(Unknown),
    ),
    (EndingKind::ClosedWithoutReason, OPEN, None, Some(BrokenOff)),
    (
        OTHER,
        OPEN,
        Some(Condition::InternalError),
        Some(ServerError),
    ),
    (OTHER, OPENING, Some(Condition::Timeout), Some(ServerError)),
    (OTHER, OPENING, Some(Condition::ServerBusy), Some(Busy)),
    (
        OTHER,
        OPENING,
        Some(Condition::ConnectionForced),
        Some(BrokenOff),
    ),
    (OTHER, OPENING, Some(Condition::DetachForced), Some(Unknown)),
    (OTHER, OPEN, Some(Condition::DetachForced), Some(BrokenOff)),
    (
        OTHER,
        OPENING,
        Some(Condition::EntityUpdated),
        Some(Unknown),
    ),
    (OTHER, OPEN, Some(Condition::EntityUpdated), Some(BrokenOff)),
    (OTHER, OPENING, None, Some(Unknown)),
    (OTHER, OPEN, None, Some(BrokenOff)),
    (OTHER, OPEN, Some(Condition::Unknown), Some(Unknown)),
    (
        OTHER,
        OPEN,
        Some(Condition::ResourceLimitExceeded),
        Some(Unknown),
    ),
];

#[test]
fn each_ending_is_told_to_the_strategy_by_the_table() {
    for &(kind, step, condition, expected) in ROWS {
        let found = failure_of(&ending(kind, step, condition));
        assert_eq!(found, expected, "{kind:?}, {step:?}, {condition:?}");
    }
}

/// The wait for a token counts as part of the login, but there is no connection yet that could break.
#[test]
fn nothing_breaks_off_before_there_is_a_connection() {
    let ending = Ending {
        connection: None,
        ..ending(EndingKind::ConnectionFailed, Step::SigningIn, None)
    };
    assert_eq!(failure_of(&ending), Some(NoConnection));
}

/// The token comes first, and then the name. Only what has come before the ending has worked.
#[test]
fn an_ending_says_what_had_worked_before_it() {
    let connected = Some(ConnectionNumber(1));
    for (step, connection, has_token, has_name) in [
        (Step::SigningIn, None, false, false),
        (Step::FindingTheName, None, true, false),
        (Step::Connecting, None, true, true),
        (Step::SecuringTheConnection, None, true, true),
        (Step::SigningIn, connected, true, true),
        (OPENING, connected, true, true),
    ] {
        let hub = StorageMemory::default();
        let ending = Ending {
            connection,
            ..ending(EndingKind::ConnectionFailed, step, None)
        };
        notes_what_worked(&ending, &hub);
        let found = (
            hub.allows_another_try(NoToken),
            hub.allows_another_try(HostNotFound),
        );
        assert_eq!(found, (has_token, has_name), "{step:?}, {connection:?}");
    }
}
