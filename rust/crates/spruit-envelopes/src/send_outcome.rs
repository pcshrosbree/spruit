//! How a send ended, if it didn't fail.

/// What became of a batch or a closing event, if the program's function didn't end with an error.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[must_use = "it says whether anything was sent"]
pub enum SendOutcome {
    /// The program's function wasn't called: the batch had no event, or there was nothing to close. Nothing has changed.
    NothingSent,
    /// The program's function ended with `Ok`. By that, it says that the hub has confirmed everything.
    Confirmed,
}
