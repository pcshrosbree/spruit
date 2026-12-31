//! What the check says to an event with a number.

/// Whether an event with this number has arrived in this run before (CHECK-2). None of the three is a reason to leave the event out.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Answer {
    /// None has.
    New,
    /// One has. It can be another event with the same number, since the number alone doesn't tell.
    CameBefore,
    /// The number lies below those that the check still judges.
    CannotTell,
}
