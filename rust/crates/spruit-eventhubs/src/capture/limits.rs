//! Bounds on what a file may make the decoder read.

const KIB: usize = 1024;
const MIB: usize = 1024 * KIB;

/// Bounds that apply whatever the file holds. Every length and count is also checked against the
/// bytes that are there. The defaults are guesses that let through every file seen so far; the final
/// names and values are open ([#20](https://github.com/pcshrosbree/spruit/issues/20)).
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
    /// Most that a `deflate` block may grow when it is decompressed, as a multiple of its stored size. The default is the
    /// most that deflate can reach, so it refuses no valid block.
    pub(crate) max_compression_ratio: usize,
    /// Most bytes that all blocks of a `deflate` file may take together once decompressed. It bounds the work that a
    /// small file can cause, not the memory: one block is in memory at a time.
    pub(crate) max_decompressed_file_bytes: u64,
    /// Most entries in one of an event's two property maps.
    pub(crate) max_map_entries: u64,
    /// Most that the events of one block may count: their values, and a charge for each event and property.
    pub(crate) max_batch_bytes: usize,
}

impl Default for Limits {
    fn default() -> Self {
        Self {
            max_metadata_entries: 64,
            max_metadata_entry_bytes: 64 * KIB,
            max_block_records: 1024 * 1024,
            max_block_bytes: 128 * MIB,
            max_decompressed_block_bytes: 128 * MIB,
            max_compression_ratio: 1032,
            max_decompressed_file_bytes: 1024 * 1024 * 1024,
            max_map_entries: 16 * 1024,
            max_batch_bytes: 512 * MIB,
        }
    }
}
