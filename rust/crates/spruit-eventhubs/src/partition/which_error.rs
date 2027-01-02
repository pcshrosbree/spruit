//! Which error ends a read that has several in hand (ITEM-21, decision 0200).
//!
//! It makes no difference which of them came first, and nobody waits for one of them.

/// The first of these that there is comes.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
pub(crate) enum Rank {
    /// The partition may have another history. A later read may never meet that again.
    Sign,
    /// The program's own retry strategy has panicked.
    Strategy,
    /// Memory has run out.
    Memory,
    /// Mostly, the next read meets it again. The error behind a gap item `position-mismatch` is here too: the item has said it.
    Other,
}

/// An error with which a read can end.
pub(crate) trait Ranked {
    fn rank(&self) -> Rank;
}

/// The one with which the read ends. Of two with one rank, it is the first. The program doesn't get the other one.
pub(crate) fn first_of<E: Ranked>(error: E, other: Option<E>) -> E {
    match other {
        Some(other) if other.rank() < error.rank() => other,
        Some(_) | None => error,
    }
}
