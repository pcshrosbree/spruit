//! The container file's header: magic bytes, metadata map and sync marker.

use super::cursor::Cursor;
use super::error::DecodeError;
use super::limits::{self, CaptureLimitName, Limits};
use super::map_blocks::MapBlocks;
use super::window::Window;

pub(super) const MAGIC: &[u8; 4] = b"Obj\x01";
/// The length of the sync marker that ends the header and follows every block.
pub(crate) const SYNC_BYTES: usize = 16;
pub(super) const SCHEMA_KEY: &str = "avro.schema";
pub(super) const CODEC_KEY: &str = "avro.codec";
/// How much of the name of an unknown codec an error keeps. The names that Avro defines are shorter.
const CODEC_NAME_BYTES: usize = 32;

/// A block codec the decoder supports.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Codec {
    /// No compression.
    Null,
    /// Raw deflate (RFC 1951), with no zlib header or checksum.
    Deflate,
}

/// What the header holds that the decoder uses.
#[derive(Debug, PartialEq, Eq)]
pub(crate) struct Header<'f> {
    pub(crate) schema_json: &'f str,
    /// Where the schema's text starts, after its length.
    pub(crate) schema_offset: usize,
    pub(crate) framing: Framing,
}

/// What the header says about the blocks after it. It borrows nothing, so it can outlive the header's bytes.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct Framing {
    pub(crate) codec: Codec,
    pub(crate) sync: [u8; SYNC_BYTES],
    /// Where the first block starts.
    pub(crate) end: usize,
}

impl<'f> Header<'f> {
    /// Reads the header at the start of a file. The schema comes back as its text: whether it is one
    /// that Spruit expects is for [`identify`](super::schema::identify) to say.
    ///
    /// The window starts with the file. If it is not the whole file, it has to hold what
    /// [`HeaderNeeds`](super::header_needs::HeaderNeeds) asked for.
    pub(crate) fn read(file: Window<'f>, limits: &Limits) -> Result<Self, DecodeError> {
        let mut cursor = file.cursor(0);
        let magic = cursor.take_array::<{ MAGIC.len() }>("magic bytes")?;
        if &magic != MAGIC {
            return Err(DecodeError::BadMagic);
        }
        let (schema, codec) = read_metadata(&mut cursor, limits)?;
        let (schema_offset, schema_json, codec) = check_metadata(schema, codec)?;
        let sync = cursor.take_array::<SYNC_BYTES>("header sync marker")?;
        Ok(Self {
            schema_json,
            schema_offset,
            framing: Framing {
                codec,
                sync,
                end: cursor.pos(),
            },
        })
    }
}

/// A metadata value: where its bytes start in the file, and the bytes.
pub(super) type Entry<'f> = (usize, &'f [u8]);
type Metadata<'f> = (Option<Entry<'f>>, Option<Entry<'f>>);

/// The checks between the metadata and the sync marker, in the order of CAP-2: that there is a schema, that it is UTF-8, and
/// the codec. Returns where the schema's text starts, that text and the codec.
pub(super) fn check_metadata<'f>(
    schema: Option<Entry<'f>>,
    codec: Option<Entry<'f>>,
) -> Result<(usize, &'f str, Codec), DecodeError> {
    let (offset, bytes) = schema.ok_or(DecodeError::MissingSchema)?;
    let text = std::str::from_utf8(bytes).map_err(|_| DecodeError::InvalidUtf8 {
        offset,
        what: SCHEMA_KEY,
    })?;
    Ok((offset, text, parse_codec(codec)?))
}

/// Reads the metadata map, keeping `avro.schema` and `avro.codec` and skipping the rest. Every key
/// must be UTF-8, the ones skipped included: keys are Avro strings. Values are Avro bytes.
fn read_metadata<'f>(
    cursor: &mut Cursor<'f>,
    limits: &Limits,
) -> Result<Metadata<'f>, DecodeError> {
    let mut blocks = MapBlocks::new(
        CaptureLimitName::MetadataEntries,
        limits.max_metadata_entries,
    );
    let (mut schema, mut codec) = (None, None);
    while blocks.next_entry(cursor)? {
        let (key_offset, key) = read_metadata_entry(cursor, limits)?;
        let key = std::str::from_utf8(key).map_err(|_| DecodeError::InvalidUtf8 {
            offset: key_offset,
            what: "header metadata key",
        })?;
        let value = read_metadata_entry(cursor, limits)?;
        let (slot, name) = match key {
            SCHEMA_KEY => (&mut schema, SCHEMA_KEY),
            CODEC_KEY => (&mut codec, CODEC_KEY),
            _ => continue,
        };
        if slot.is_some() {
            return Err(DecodeError::DuplicateMetadataKey {
                offset: key_offset,
                key: name,
            });
        }
        *slot = Some(value);
    }
    Ok((schema, codec))
}

/// Reads a metadata key or value: a length and that many bytes, which is the encoding of both an
/// Avro string and Avro bytes. Returns where the bytes start, after the length, and the bytes.
fn read_metadata_entry<'f>(
    cursor: &mut Cursor<'f>,
    limits: &Limits,
) -> Result<Entry<'f>, DecodeError> {
    let offset = cursor.pos();
    let length = cursor.read_len("header metadata entry")?;
    if length > limits.max_metadata_entry_bytes {
        return Err(DecodeError::LimitExceeded {
            offset,
            limit: CaptureLimitName::MetadataEntryBytes,
            value: limits::to_u64(limits.max_metadata_entry_bytes),
        });
    }
    let start = cursor.pos();
    Ok((start, cursor.take(length, "header metadata entry")?))
}

fn parse_codec(codec: Option<Entry<'_>>) -> Result<Codec, DecodeError> {
    match codec {
        None | Some((_, b"null")) => Ok(Codec::Null),
        Some((_, b"deflate")) => Ok(Codec::Deflate),
        Some((offset, name)) => {
            let start = name.get(..CODEC_NAME_BYTES).unwrap_or(name);
            Err(DecodeError::UnsupportedCodec {
                offset,
                name: start.escape_ascii().to_string(),
            })
        }
    }
}
