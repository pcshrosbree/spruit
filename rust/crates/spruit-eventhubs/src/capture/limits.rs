//! Bounds on what a file may make the decoder read.

const KIB: usize = 1024;

/// Bounds that apply whatever the file holds. Every length and count is also checked against the
/// bytes that are there. The defaults are guesses that let through every file seen so far; the final
/// names and values are open ([#20](https://github.com/pcshrosbree/spruit/issues/20)).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct Limits {
    /// Most entries in the header's metadata map.
    pub(crate) max_metadata_entries: u64,
    /// Longest metadata key or value, in bytes. The writer schema is one such value.
    pub(crate) max_metadata_entry_bytes: usize,
}

impl Default for Limits {
    fn default() -> Self {
        Self {
            max_metadata_entries: 64,
            max_metadata_entry_bytes: 64 * KIB,
        }
    }
}
