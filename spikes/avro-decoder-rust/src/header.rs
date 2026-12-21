//! The container file's header: magic bytes, metadata map and sync marker.

use crate::cursor::Cursor;
use crate::error::DecodeError;
use crate::limits::Limits;
use crate::map_blocks::MapBlocks;

const MAGIC: &[u8; 4] = b"Obj\x01";
/// The length of the sync marker that ends the header and follows every block.
pub(crate) const SYNC_BYTES: usize = 16;
const SCHEMA_KEY: &str = "avro.schema";
const CODEC_KEY: &str = "avro.codec";

/// A block codec the decoder supports.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Codec {
    /// No compression.
    Null,
    /// Raw deflate (RFC 1951), with no zlib header or checksum.
    Deflate,
}

/// What the header holds that the decoder uses.
#[derive(Debug, Clone)]
pub(crate) struct Header<'f> {
    pub(crate) schema_json: &'f str,
    pub(crate) codec: Codec,
    pub(crate) sync: [u8; SYNC_BYTES],
    /// Where the first block starts.
    pub(crate) end: usize,
}

impl<'f> Header<'f> {
    pub(crate) fn read(input: &'f [u8], limits: &Limits) -> Result<Self, DecodeError> {
        let mut cursor = Cursor::new(input);
        let magic = cursor.take_array::<4>("magic bytes")?;
        // guard: bad-magic
        if &magic != MAGIC {
            return Err(DecodeError::BadMagic);
        }
        let (schema, codec) = read_metadata(&mut cursor, limits)?;
        // guard: missing-schema
        let (schema_offset, schema_bytes) = schema.ok_or(DecodeError::MissingSchema)?;
        // guard: schema-utf8
        let schema_json =
            std::str::from_utf8(schema_bytes).map_err(|_| DecodeError::InvalidUtf8 {
                offset: schema_offset,
                what: SCHEMA_KEY,
            })?;
        let codec = parse_codec(codec.map(|(_, name)| name))?;
        let sync = cursor.take_array::<SYNC_BYTES>("header sync marker")?;
        Ok(Self {
            schema_json,
            codec,
            sync,
            end: cursor.pos(),
        })
    }
}

/// A metadata value: where its bytes start in the file, and the bytes.
type Entry<'f> = (usize, &'f [u8]);
type Metadata<'f> = (Option<Entry<'f>>, Option<Entry<'f>>);

/// Reads the metadata map, keeping `avro.schema` and `avro.codec` and skipping the rest. Every key
/// must be UTF-8, the ones skipped included: keys are Avro strings. Values are Avro bytes.
fn read_metadata<'f>(
    cursor: &mut Cursor<'f>,
    limits: &Limits,
) -> Result<Metadata<'f>, DecodeError> {
    let mut blocks = MapBlocks::new(limits.max_metadata_entries);
    let (mut schema, mut codec) = (None, None);
    while blocks.next_entry(cursor)? {
        let (key_offset, key) = read_metadata_entry(cursor, limits)?;
        // guard: metadata-key-utf8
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
        // guard: duplicate-metadata-key
        if slot.is_some() {
            return Err(DecodeError::DuplicateMetadataKey { key: name });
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
    // guard: metadata-entry-too-large
    if length > limits.max_metadata_entry_bytes {
        return Err(DecodeError::MetadataEntryTooLarge {
            offset,
            length: u64::try_from(length).unwrap_or(u64::MAX),
            limit: limits.max_metadata_entry_bytes,
        });
    }
    let start = cursor.pos();
    Ok((start, cursor.take(length, "header metadata entry")?))
}

fn parse_codec(name: Option<&[u8]>) -> Result<Codec, DecodeError> {
    match name {
        None | Some(b"null") => Ok(Codec::Null),
        Some(b"deflate") => Ok(Codec::Deflate),
        // guard: unsupported-codec
        Some(other) => Err(DecodeError::UnsupportedCodec {
            // into_owned: the error outlives the file's buffer; this is the error path only.
            name: String::from_utf8_lossy(other).into_owned(),
        }),
    }
}
