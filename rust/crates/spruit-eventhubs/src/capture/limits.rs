//! Bounds on what a file may make the decoder read.

use std::fmt;

const KIB: usize = 1024;
const MIB: usize = 1024 * KIB;

/// Bounds that apply whatever the file holds. Every length and count is also checked against the
/// bytes that are there. The defaults are guesses that let through every file seen so far, and are still open
/// ([#20](https://github.com/pcshrosbree/spruit/issues/20)).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct Limits {
    /// Most entries in the header's metadata map.
    pub(crate) max_metadata_entries: u64,
    /// Longest metadata key or value, in bytes. The writer schema is one such value.
    pub(crate) max_metadata_entry_bytes: usize,
    /// Most records in one block.
    pub(crate) max_block_records: u64,
    /// Largest block, in bytes as stored.
    pub(crate) max_block_bytes: usize,
    /// Largest `deflate` block, in bytes once decompressed.
    pub(crate) max_decompressed_block_bytes: usize,
    /// Most bytes that all blocks of a `deflate` file may take together once decompressed. It bounds the work that a
    /// small file can cause, not the memory: one block is in memory at a time.
    pub(crate) max_decompressed_file_bytes: u64,
    /// Most entries in one of an event's two property maps.
    pub(crate) max_map_entries: u64,
    /// Most that the events of one block may count: their values, and a charge for each event and property.
    pub(crate) max_batch_bytes: usize,
}

/// The limits' names (CAP-31). There can be more later.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[non_exhaustive]
pub(crate) enum LimitName {
    /// [`Limits::max_metadata_entries`].
    MetadataEntries,
    /// [`Limits::max_metadata_entry_bytes`].
    MetadataEntryBytes,
    /// [`Limits::max_block_records`].
    BlockRecords,
    /// [`Limits::max_block_bytes`].
    BlockBytes,
    /// [`Limits::max_decompressed_block_bytes`].
    DecompressedBlockBytes,
    /// [`Limits::max_decompressed_file_bytes`].
    DecompressedFileBytes,
    /// [`Limits::max_map_entries`].
    MapEntries,
    /// [`Limits::max_batch_bytes`].
    BatchBytes,
}

impl fmt::Display for LimitName {
    /// The name in the specification.
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(match self {
            Self::MetadataEntries => "metadata-entries",
            Self::MetadataEntryBytes => "metadata-entry-bytes",
            Self::BlockRecords => "block-records",
            Self::BlockBytes => "block-bytes",
            Self::DecompressedBlockBytes => "decompressed-block-bytes",
            Self::DecompressedFileBytes => "decompressed-file-bytes",
            Self::MapEntries => "map-entries",
            Self::BatchBytes => "batch-bytes",
        })
    }
}

impl Default for Limits {
    fn default() -> Self {
        Self {
            max_metadata_entries: 64,
            max_metadata_entry_bytes: 64 * KIB,
            max_block_records: 1024 * 1024,
            max_block_bytes: 128 * MIB,
            max_decompressed_block_bytes: 128 * MIB,
            max_decompressed_file_bytes: 1024 * 1024 * 1024,
            max_map_entries: 16 * 1024,
            max_batch_bytes: 512 * MIB,
        }
    }
}

/// A size as an error gives it.
pub(crate) fn to_u64(bytes: usize) -> u64 {
    u64::try_from(bytes).unwrap_or(u64::MAX)
}
