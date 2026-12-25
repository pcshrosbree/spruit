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
    pub(crate) max_decompressed_block_bytes: DecompressedBlockBytes,
    /// Most bytes that all blocks of a `deflate` file may take together once decompressed. It bounds what a small
    /// file can grow to, not the memory: one block is in memory at a time.
    pub(crate) max_decompressed_file_bytes: u64,
    /// Most entries in one of an event's two property maps.
    pub(crate) max_map_entries: u64,
    /// Most that the events of one block may count: their values, and a charge for each event and property.
    pub(crate) max_batch_bytes: usize,
}

/// A limit on the bytes of a decompressed block. It is a type of its own because it has a highest value (CAP-31), so that a
/// higher one is refused where it is set.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct DecompressedBlockBytes(usize);

impl DecompressedBlockBytes {
    /// One byte less than the longest array in .NET, which has the same limit. Decompression needs that byte to see whether
    /// a stream goes on after the limit.
    #[cfg_attr(
        not(test),
        expect(
            dead_code,
            reason = "for the public options, which are not written yet"
        )
    )]
    pub(crate) const HIGHEST: usize = 2_147_483_590;

    /// `None` if `bytes` is more than [`HIGHEST`](Self::HIGHEST).
    #[cfg_attr(
        not(test),
        expect(
            dead_code,
            reason = "for the public options, which are not written yet"
        )
    )]
    pub(crate) fn new(bytes: usize) -> Option<Self> {
        (bytes <= Self::HIGHEST).then_some(Self(bytes))
    }

    pub(crate) fn get(self) -> usize {
        self.0
    }
}

/// The names of the decoder's limits. There can be more later.
///
/// [`BatchBytes`](Self::BatchBytes) is a count, and not the memory in use. A block can need far more memory than it counts, and
/// far more than its bytes in the file.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
#[non_exhaustive]
pub enum CaptureLimitName {
    /// Entries in the header's metadata.
    /// Today 64; this can change before the first release.
    MetadataEntries,
    /// Bytes in one key or value of the header's metadata. The schema is one such value.
    /// Today 64 KiB; this can change before the first release.
    MetadataEntryBytes,
    /// Records in one block.
    /// Today 1,048,576; this can change before the first release.
    BlockRecords,
    /// Bytes in one block, as stored.
    /// Today 128 MiB; this can change before the first release.
    BlockBytes,
    /// Bytes in one `deflate` block, decompressed.
    /// Today 128 MiB; this can change before the first release.
    DecompressedBlockBytes,
    /// Bytes in all blocks of a `deflate` file together, decompressed.
    /// Today 1 GiB; this can change before the first release.
    DecompressedFileBytes,
    /// Entries in one of an event's two property maps.
    /// Today 16,384; this can change before the first release.
    MapEntries,
    /// What the events of one block count: their values, and a fixed charge for each event and each property.
    /// Today 512 MiB; this can change before the first release.
    BatchBytes,
}

impl fmt::Display for CaptureLimitName {
    /// The name in Spruit's specification, such as `batch-bytes`.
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
            max_decompressed_block_bytes: DecompressedBlockBytes(128 * MIB),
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
