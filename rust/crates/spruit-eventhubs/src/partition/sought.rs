//! What a search for a start has found out, and what follows from it, wherever the files are. `resume.rs` and `search.rs` have the rules.

use super::first_checkpoint::FirstCheckpoint;
#[cfg(feature = "storage")]
use super::search::LastInTheFiles;
#[cfg(feature = "storage")]
use crate::live::time_start::MetInTheFiles;

#[derive(Debug)]
pub(super) struct Sought {
    /// How many files the list has.
    pub(super) files: usize,
    /// The place in the list of the file behind the one that was opened last, or could not be.
    pub(super) next: usize,
    /// That of a checkpoint (MERGE-3).
    pub(super) merge_time: Option<i64>,
    /// That of the read, if no other one gives its items out.
    pub(super) first_checkpoint: FirstCheckpoint,
    /// The place in the list of the file with the last event that came out, or with the checkpoint's, as long as none has.
    #[cfg(feature = "storage")]
    pub(super) last_event_in: Option<usize>,
    /// The last event of the files, once a search for a number or a time has found none from there on.
    #[cfg(feature = "storage")]
    pub(super) last: Option<LastInTheFiles>,
    /// What the search has met, at a start at a time.
    #[cfg(feature = "storage")]
    pub(super) met: MetInTheFiles,
}

impl Sought {
    /// In a list of so many files.
    pub(super) fn among(files: usize) -> Self {
        Self {
            files,
            next: 0,
            merge_time: None,
            first_checkpoint: FirstCheckpoint::kept_elsewhere(),
            #[cfg(feature = "storage")]
            last_event_in: None,
            #[cfg(feature = "storage")]
            last: None,
            #[cfg(feature = "storage")]
            met: MetInTheFiles::default(),
        }
    }
}
