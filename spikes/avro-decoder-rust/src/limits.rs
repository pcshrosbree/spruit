//! Bounds on what one file may make the decoder read, allocate or decompress.

const KIB: usize = 1024;
const MIB: usize = 1024 * KIB;

/// Bounds applied while decoding one file. Lengths and counts read from the file are also
/// checked against the bytes actually present, whatever these limits say. Both readers apply
/// them to the header and to each block's framing (its size and record count) and
/// decompression. `max_map_entries` applies inside records, and only in the specialised reader:
/// inside a generic record, `apache-avro` applies only its own allocation limit.
///
/// The defaults are guesses for a prototype, not measured values: no deflate-coded Capture file
/// has been seen yet.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Limits {
    /// Most entries in the header's metadata map.
    pub max_metadata_entries: u64,
    /// Longest metadata key or value, in bytes. The writer schema is one such value.
    pub max_metadata_entry_bytes: usize,
    /// Largest block, in bytes as stored (compressed, for `deflate`).
    pub max_block_bytes: usize,
    /// Most records one block may claim, checked before its data is read. Both readers apply
    /// it.
    ///
    /// A block's count is also checked against its data, at the fewest bytes a record can take.
    /// That check gives no bound when a record can take no bytes, as in a generic file whose
    /// datum is a `null` or an empty record. Without this limit, such a block could make the
    /// generic reader yield up to `i64::MAX` values for a few bytes of input.
    pub max_block_records: u64,
    /// Largest block after decompression.
    pub max_decompressed_block_bytes: usize,
    /// Largest ratio of a block's decompressed size to its stored size. The default, 1,032, is
    /// about deflate's own ceiling, so it refuses no valid stream: a lower cap refuses valid
    /// Capture files, such as one whose body is 200,000 zero bytes. Memory is bounded by
    /// `max_decompressed_block_bytes` and `max_file_decompressed_bytes`.
    pub max_compression_ratio: usize,
    /// Most bytes all of a file's blocks may decompress to, together.
    pub max_file_decompressed_bytes: u64,
    /// Most entries in one property map (`SystemProperties` or `Properties`), in the specialised
    /// reader. The generic reader leaves maps inside a record to `apache-avro`, which does not
    /// apply it.
    pub max_map_entries: u64,
    /// A [`Batch`](crate::Batch) ends with the event that brings it to this many bytes: its text,
    /// byte strings and bodies, and the rows that say where they are. It is not a hard bound on
    /// memory. An event is never split, so a batch can go over by one event, which can take the
    /// block's decompressed size and the rows of two maps of `max_map_entries`. The spare room of
    /// the batch's buffers and the decompression buffer are not counted.
    pub max_batch_bytes: usize,
}

impl Default for Limits {
    fn default() -> Self {
        Self {
            max_metadata_entries: 64,
            max_metadata_entry_bytes: 64 * KIB,
            max_block_bytes: 128 * MIB,
            max_block_records: 1024 * 1024,
            max_decompressed_block_bytes: 128 * MIB,
            max_compression_ratio: 1032,
            max_file_decompressed_bytes: 1024 * 1024 * 1024,
            max_map_entries: 16 * 1024,
            max_batch_bytes: 16 * MIB,
        }
    }
}
