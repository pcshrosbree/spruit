//! Test files and the comparison with the general library.
//!
//! Valid files are written by `apache-avro` at run time, with a fixed sync marker. They are the
//! same on every run except for the order of entries in a map of more than one entry: the library
//! writes a map from a `HashMap`, whose order changes from run to run. The comparisons sort map
//! entries, so no outcome depends on it.
//!
//! Files the library cannot write (an empty-window block, maps in negative-count blocks,
//! malformed files), and the files the damage tests change byte by byte, are put together by hand
//! from the small encoder below. Its bytes depend only on the values given: map entries are written
//! in the order given, and deflate data comes from `flate2` at its default level.

use std::collections::HashMap;
use std::io::Write as _;

use apache_avro::types::Value;
use apache_avro::{Codec, DeflateSettings, Schema, Writer};
use avro_decoder_spike::{
    CaptureRecord, ContainerReader, DecodeError, FileReader, Limits, PropertyValue, SchemaForm,
    ValueKind, read_file,
};

pub const MARKER: [u8; 16] = *b"spruit-sync-mark";

/// The documented schema as Microsoft prints it, with the `Properties` union's extra `null` when
/// `form` is the observed one.
pub fn capture_schema_json(form: SchemaForm) -> String {
    let properties = match form {
        SchemaForm::Documented => r#"["long","double","string","bytes"]"#,
        SchemaForm::Observed => r#"["long","double","string","bytes","null"]"#,
    };
    format!(
        r#"{{
  "type": "record",
  "name": "EventData",
  "namespace": "Microsoft.ServiceBus.Messaging",
  "fields": [
    {{"name": "SequenceNumber", "type": "long"}},
    {{"name": "Offset", "type": "string"}},
    {{"name": "EnqueuedTimeUtc", "type": "string"}},
    {{"name": "SystemProperties", "type": {{"type": "map", "values": ["long", "double", "string", "bytes"]}}}},
    {{"name": "Properties", "type": {{"type": "map", "values": {properties}}}}},
    {{"name": "Body", "type": ["null", "bytes"]}}
  ]
}}"#
    )
}

pub const FORMS: [SchemaForm; 2] = [SchemaForm::Documented, SchemaForm::Observed];

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum TestCodec {
    Null,
    Deflate,
}

pub const CODECS: [TestCodec; 2] = [TestCodec::Null, TestCodec::Deflate];

impl TestCodec {
    fn avro(self) -> Codec {
        match self {
            Self::Null => Codec::Null,
            Self::Deflate => Codec::Deflate(DeflateSettings::default()),
        }
    }

    pub fn name(self) -> &'static str {
        match self {
            Self::Null => "null",
            Self::Deflate => "deflate",
        }
    }
}

/// A property value to write.
#[derive(Debug, Clone)]
pub enum Gen {
    Long(i64),
    Double(f64),
    Str(String),
    Bytes(Vec<u8>),
    Null,
}

impl Gen {
    fn kind(&self) -> ValueKind {
        match self {
            Self::Long(_) => ValueKind::Long,
            Self::Double(_) => ValueKind::Double,
            Self::Str(_) => ValueKind::String,
            Self::Bytes(_) => ValueKind::Bytes,
            Self::Null => ValueKind::Null,
        }
    }
}

/// A record to write. Map keys must be unique: the library writes maps from a `HashMap`.
#[derive(Debug, Clone)]
pub struct GenRecord {
    pub sequence_number: i64,
    pub offset: String,
    pub enqueued_time_utc: String,
    pub system_properties: Vec<(String, Gen)>,
    pub properties: Vec<(String, Gen)>,
    pub body: Option<Vec<u8>>,
}

/// A record like the ones spike A saw.
pub fn capture_like(sequence_number: i64) -> GenRecord {
    GenRecord {
        sequence_number,
        offset: (sequence_number * 1000).to_string(),
        enqueued_time_utc: "12/17/2026 10:21:14 PM".to_owned(),
        system_properties: vec![
            (
                "x-opt-sequence-number".to_owned(),
                Gen::Long(sequence_number),
            ),
            (
                "x-opt-offset".to_owned(),
                Gen::Str((sequence_number * 1000).to_string()),
            ),
            (
                "x-opt-enqueued-time".to_owned(),
                // 2026-12-17 22:21:14 UTC, in milliseconds: the same instant as the text above.
                Gen::Long(1_797_546_074_000),
            ),
            (
                "x-opt-partition-key".to_owned(),
                Gen::Str("pk-1".to_owned()),
            ),
        ],
        properties: vec![("p-kind".to_owned(), Gen::Str("plain".to_owned()))],
        body: Some(format!("event {sequence_number}").into_bytes()),
    }
}

fn union_index(union: &[ValueKind], kind: ValueKind) -> u32 {
    let index = union.iter().position(|k| *k == kind).unwrap();
    u32::try_from(index).unwrap()
}

fn gen_to_value(value: &Gen) -> Value {
    match value {
        Gen::Long(v) => Value::Long(*v),
        Gen::Double(v) => Value::Double(*v),
        Gen::Str(v) => Value::String(v.clone()),
        Gen::Bytes(v) => Value::Bytes(v.clone()),
        Gen::Null => Value::Null,
    }
}

fn map_to_value(entries: &[(String, Gen)], union: &[ValueKind]) -> Value {
    let map: HashMap<String, Value> = entries
        .iter()
        .map(|(k, v)| {
            let branch = union_index(union, v.kind());
            (k.clone(), Value::Union(branch, Box::new(gen_to_value(v))))
        })
        .collect();
    assert_eq!(
        map.len(),
        entries.len(),
        "generated map keys must be unique"
    );
    Value::Map(map)
}

pub fn record_to_value(record: &GenRecord, form: SchemaForm) -> Value {
    let body = match &record.body {
        None => Value::Union(0, Box::new(Value::Null)),
        Some(bytes) => Value::Union(1, Box::new(Value::Bytes(bytes.clone()))),
    };
    Value::Record(vec![
        (
            "SequenceNumber".to_owned(),
            Value::Long(record.sequence_number),
        ),
        ("Offset".to_owned(), Value::String(record.offset.clone())),
        (
            "EnqueuedTimeUtc".to_owned(),
            Value::String(record.enqueued_time_utc.clone()),
        ),
        (
            "SystemProperties".to_owned(),
            map_to_value(&record.system_properties, form.system_properties_union()),
        ),
        (
            "Properties".to_owned(),
            map_to_value(&record.properties, form.properties_union()),
        ),
        ("Body".to_owned(), body),
    ])
}

/// Writes `values` with `apache-avro` under `schema_json`, flushing a block after every
/// `per_block` values (or only at the end).
pub fn write_values(
    schema_json: &str,
    codec: TestCodec,
    values: &[Value],
    per_block: Option<usize>,
) -> Vec<u8> {
    let schema = Schema::parse_str(schema_json).unwrap();
    let mut writer = Writer::builder()
        .schema(&schema)
        .writer(Vec::new())
        .codec(codec.avro())
        .marker(MARKER)
        .build()
        .unwrap();
    for (i, value) in values.iter().enumerate() {
        writer.append_value_ref(value).unwrap();
        if per_block.is_some_and(|n| (i + 1) % n == 0) {
            writer.flush().unwrap();
        }
    }
    writer.into_inner().unwrap()
}

/// Writes Capture records with `apache-avro`.
pub fn write_capture(
    form: SchemaForm,
    codec: TestCodec,
    records: &[GenRecord],
    per_block: Option<usize>,
) -> Vec<u8> {
    let values: Vec<Value> = records.iter().map(|r| record_to_value(r, form)).collect();
    write_values(&capture_schema_json(form), codec, &values, per_block)
}

/// Appends a block of zero records, as Capture writes for an empty window. The library writes no
/// block when there is nothing to write, so this is done by hand.
pub fn append_empty_block(file: &mut Vec<u8>, codec: TestCodec) {
    let data = match codec {
        TestCodec::Null => Vec::new(),
        TestCodec::Deflate => deflate_raw(&[]),
    };
    file.extend(block(0, &data));
}

// ---- A small hand encoder -------------------------------------------------------------------

pub fn long(value: i64) -> Vec<u8> {
    let mut out = Vec::new();
    let mut v = ((value << 1) ^ (value >> 63)) as u64;
    loop {
        let byte = (v & 0x7f) as u8;
        v >>= 7;
        if v == 0 {
            out.push(byte);
            return out;
        }
        out.push(byte | 0x80);
    }
}

pub fn bytes(value: &[u8]) -> Vec<u8> {
    let mut out = long(i64::try_from(value.len()).unwrap());
    out.extend_from_slice(value);
    out
}

/// A header with the given metadata entries, in one map block, and [`MARKER`].
pub fn header_with(entries: &[(&[u8], &[u8])]) -> Vec<u8> {
    let mut out = b"Obj\x01".to_vec();
    if !entries.is_empty() {
        out.extend(long(i64::try_from(entries.len()).unwrap()));
        for (key, value) in entries {
            out.extend(bytes(key));
            out.extend(bytes(value));
        }
    }
    out.push(0);
    out.extend_from_slice(&MARKER);
    out
}

pub fn header(form: SchemaForm, codec: TestCodec) -> Vec<u8> {
    let schema = capture_schema_json(form);
    header_with(&[
        (b"avro.schema", schema.as_bytes()),
        (b"avro.codec", codec.name().as_bytes()),
    ])
}

/// A block: count, size, data and [`MARKER`].
pub fn block(count: i64, data: &[u8]) -> Vec<u8> {
    let mut out = long(count);
    out.extend(bytes(data));
    out.extend_from_slice(&MARKER);
    out
}

pub fn deflate_raw(data: &[u8]) -> Vec<u8> {
    let mut encoder =
        flate2::write::DeflateEncoder::new(Vec::new(), flate2::Compression::default());
    encoder.write_all(data).unwrap();
    encoder.finish().unwrap()
}

/// How the hand encoder writes a map.
#[derive(Debug, Clone, Copy)]
pub enum MapStyle {
    /// One block with a positive count.
    OneBlock,
    /// Blocks of at most this many entries, each with a negative count and a byte size.
    SizedBlocks(usize),
}

pub fn map_entry(key: &str, value: &Gen, union: &[ValueKind]) -> Vec<u8> {
    let mut out = bytes(key.as_bytes());
    out.extend(long(i64::from(union_index(union, value.kind()))));
    match value {
        Gen::Long(v) => out.extend(long(*v)),
        Gen::Double(v) => out.extend_from_slice(&v.to_le_bytes()),
        Gen::Str(v) => out.extend(bytes(v.as_bytes())),
        Gen::Bytes(v) => out.extend(bytes(v)),
        Gen::Null => {}
    }
    out
}

pub fn map(entries: &[(String, Gen)], union: &[ValueKind], style: MapStyle) -> Vec<u8> {
    let mut out = Vec::new();
    match style {
        MapStyle::OneBlock => {
            if !entries.is_empty() {
                out.extend(long(i64::try_from(entries.len()).unwrap()));
                for (k, v) in entries {
                    out.extend(map_entry(k, v, union));
                }
            }
        }
        MapStyle::SizedBlocks(per_block) => {
            for chunk in entries.chunks(per_block) {
                let body: Vec<u8> = chunk
                    .iter()
                    .flat_map(|(k, v)| map_entry(k, v, union))
                    .collect();
                out.extend(long(-i64::try_from(chunk.len()).unwrap()));
                out.extend(bytes(&body));
            }
        }
    }
    out.push(0);
    out
}

/// A record's encoding in parts, so that a test can replace one part.
#[derive(Debug, Clone)]
pub struct RecordParts {
    pub sequence_number: Vec<u8>,
    pub offset: Vec<u8>,
    pub enqueued_time_utc: Vec<u8>,
    pub system_properties: Vec<u8>,
    pub properties: Vec<u8>,
    pub body: Vec<u8>,
}

impl RecordParts {
    pub fn new(record: &GenRecord, form: SchemaForm, style: MapStyle) -> Self {
        let body = match &record.body {
            None => long(0),
            Some(b) => {
                let mut out = long(1);
                out.extend(bytes(b));
                out
            }
        };
        Self {
            sequence_number: long(record.sequence_number),
            offset: bytes(record.offset.as_bytes()),
            enqueued_time_utc: bytes(record.enqueued_time_utc.as_bytes()),
            system_properties: map(
                &record.system_properties,
                form.system_properties_union(),
                style,
            ),
            properties: map(&record.properties, form.properties_union(), style),
            body,
        }
    }

    pub fn encode(&self) -> Vec<u8> {
        [
            &self.sequence_number,
            &self.offset,
            &self.enqueued_time_utc,
            &self.system_properties,
            &self.properties,
            &self.body,
        ]
        .into_iter()
        .flatten()
        .copied()
        .collect()
    }
}

/// Writes Capture records with the hand encoder, in the layout `write_capture` gives: a block
/// after every `per_block` records (or one block). For no records it writes one empty block, as
/// Capture does. Map entries are written in the order given, so the bytes depend only on `records`.
pub fn write_capture_by_hand(
    form: SchemaForm,
    codec: TestCodec,
    records: &[GenRecord],
    per_block: Option<usize>,
) -> Vec<u8> {
    let mut file = header(form, codec);
    let per_block = per_block.unwrap_or(records.len()).max(1);
    for chunk in records.chunks(per_block) {
        let data: Vec<u8> = chunk
            .iter()
            .flat_map(|r| RecordParts::new(r, form, MapStyle::OneBlock).encode())
            .collect();
        let data = match codec {
            TestCodec::Null => data,
            TestCodec::Deflate => deflate_raw(&data),
        };
        file.extend(block(i64::try_from(chunk.len()).unwrap(), &data));
    }
    if records.is_empty() {
        append_empty_block(&mut file, codec);
    }
    file
}

/// `file` with the bytes `old` at `at` replaced by `new`. Panics if the bytes at `at` are not
/// `old`, so that a test changes the field it names and nothing else.
pub fn splice(file: &[u8], at: usize, old: &[u8], new: &[u8]) -> Vec<u8> {
    assert_eq!(&file[at..at + old.len()], old, "the bytes to replace");
    [&file[..at], new, &file[at + old.len()..]].concat()
}

/// In a header from [`header`]: where the metadata map's count is, and where the first key's
/// (`avro.schema`'s) length is.
pub const METADATA_COUNT_AT: usize = 4;
pub const SCHEMA_KEY_LENGTH_AT: usize = 5;

/// A whole null-codec file of the documented form holding the given encoded records in one block.
pub fn file_with_records(records: &[Vec<u8>]) -> Vec<u8> {
    let data: Vec<u8> = records.concat();
    let mut file = header(SchemaForm::Documented, TestCodec::Null);
    file.extend(block(i64::try_from(records.len()).unwrap(), &data));
    file
}

/// `capture_like(1)`, documented form, with its maps in sized blocks of at most two entries:
/// `SystemProperties`, four entries, takes two blocks.
pub fn two_entry_blocks() -> RecordParts {
    RecordParts::new(
        &capture_like(1),
        SchemaForm::Documented,
        MapStyle::SizedBlocks(2),
    )
}

// ---- Comparison -----------------------------------------------------------------------------

/// A decoded value in a form both readers can produce. Doubles are compared by their bits, so
/// that NaN equals itself and -0.0 differs from 0.0.
#[derive(Debug, Clone, PartialEq, Eq, PartialOrd, Ord)]
pub enum Owned {
    Long(i64),
    Double(u64),
    Str(String),
    Bytes(Vec<u8>),
    Null,
}

/// A property: its union branch and value.
pub type OwnedEntry = (String, u32, Owned);

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct OwnedRecord {
    pub sequence_number: i64,
    pub offset: String,
    pub enqueued_time_utc: String,
    pub system_properties: Vec<OwnedEntry>,
    pub properties: Vec<OwnedEntry>,
    pub body: Option<Vec<u8>>,
}

fn owned_property(value: PropertyValue<'_>) -> (ValueKind, Owned) {
    match value {
        PropertyValue::Long(v) => (ValueKind::Long, Owned::Long(v)),
        PropertyValue::Double(v) => (ValueKind::Double, Owned::Double(v.to_bits())),
        PropertyValue::String(v) => (ValueKind::String, Owned::Str(v.to_owned())),
        PropertyValue::Bytes(v) => (ValueKind::Bytes, Owned::Bytes(v.to_vec())),
        PropertyValue::Null => (ValueKind::Null, Owned::Null),
    }
}

fn owned_map(
    map: &avro_decoder_spike::PropertyMap<'_>,
    union: &[ValueKind],
) -> Result<Vec<OwnedEntry>, DecodeError> {
    let mut out = Vec::new();
    for entry in map {
        let (key, value) = entry?;
        let (kind, owned) = owned_property(value);
        out.push((key.to_owned(), union_index(union, kind), owned));
    }
    assert_eq!(u64::try_from(out.len()).unwrap(), map.len());
    out.sort();
    Ok(out)
}

pub fn owned_from_ours(
    record: &CaptureRecord<'_>,
    form: SchemaForm,
) -> Result<OwnedRecord, DecodeError> {
    Ok(OwnedRecord {
        sequence_number: record.sequence_number,
        offset: record.offset.to_owned(),
        enqueued_time_utc: record.enqueued_time_utc.to_owned(),
        system_properties: owned_map(&record.system_properties, form.system_properties_union())?,
        properties: owned_map(&record.properties, form.properties_union())?,
        body: record.body.map(<[u8]>::to_vec),
    })
}

/// Decodes a whole file with the specialised reader.
pub fn decode_ours(file: &[u8], limits: Limits) -> Result<Vec<OwnedRecord>, DecodeError> {
    let mut reader = ContainerReader::open(file, limits)?;
    let form = reader.form();
    let mut out = Vec::new();
    while let Some(block) = reader.next_block()? {
        for record in block.records() {
            out.push(owned_from_ours(&record?, form)?);
        }
    }
    Ok(out)
}

/// The first error the specialised reader reports for a file; panics if there is none.
pub fn decode_error(file: &[u8], limits: Limits) -> DecodeError {
    match decode_ours(file, limits) {
        Ok(records) => panic!("expected an error, decoded {} records", records.len()),
        Err(error) => error,
    }
}

fn owned_from_value(value: &Value) -> Owned {
    match value {
        Value::Long(v) => Owned::Long(*v),
        Value::Double(v) => Owned::Double(v.to_bits()),
        Value::String(v) => Owned::Str(v.clone()),
        Value::Bytes(v) => Owned::Bytes(v.clone()),
        Value::Null => Owned::Null,
        other => panic!("unexpected property value {other:?}"),
    }
}

fn owned_map_from_value(value: &Value) -> Vec<OwnedEntry> {
    let Value::Map(map) = value else {
        panic!("expected a map, got {value:?}")
    };
    let mut out: Vec<OwnedEntry> = map
        .iter()
        .map(|(k, v)| {
            let Value::Union(branch, inner) = v else {
                panic!("expected a union, got {v:?}")
            };
            (k.clone(), *branch, owned_from_value(inner))
        })
        .collect();
    out.sort();
    out
}

pub fn owned_from_avro(value: &Value) -> OwnedRecord {
    let Value::Record(fields) = value else {
        panic!("expected a record, got {value:?}")
    };
    let field = |name: &str| {
        &fields
            .iter()
            .find(|(n, _)| n == name)
            .unwrap_or_else(|| panic!("no field {name}"))
            .1
    };
    let string = |name: &str| match field(name) {
        Value::String(s) => s.clone(),
        other => panic!("{name}: expected a string, got {other:?}"),
    };
    OwnedRecord {
        sequence_number: match field("SequenceNumber") {
            Value::Long(v) => *v,
            other => panic!("SequenceNumber: {other:?}"),
        },
        offset: string("Offset"),
        enqueued_time_utc: string("EnqueuedTimeUtc"),
        system_properties: owned_map_from_value(field("SystemProperties")),
        properties: owned_map_from_value(field("Properties")),
        body: match field("Body") {
            Value::Union(0, inner) if **inner == Value::Null => None,
            Value::Union(1, inner) => match &**inner {
                Value::Bytes(b) => Some(b.clone()),
                other => panic!("Body: {other:?}"),
            },
            other => panic!("Body: {other:?}"),
        },
    }
}

/// Decodes a whole file with `apache-avro`.
pub fn decode_avro(file: &[u8]) -> Vec<OwnedRecord> {
    apache_avro::Reader::new(file)
        .unwrap()
        .map(|value| owned_from_avro(&value.unwrap()))
        .collect()
}

fn owned_entries(entries: &[(String, Gen)], union: &[ValueKind]) -> Vec<OwnedEntry> {
    let mut out: Vec<OwnedEntry> = entries
        .iter()
        .map(|(k, v)| {
            let owned = match v {
                Gen::Long(x) => Owned::Long(*x),
                Gen::Double(x) => Owned::Double(x.to_bits()),
                Gen::Str(x) => Owned::Str(x.clone()),
                Gen::Bytes(x) => Owned::Bytes(x.clone()),
                Gen::Null => Owned::Null,
            };
            (k.clone(), union_index(union, v.kind()), owned)
        })
        .collect();
    out.sort();
    out
}

/// What a record written from `record` should decode to.
pub fn expected(record: &GenRecord, form: SchemaForm) -> OwnedRecord {
    OwnedRecord {
        sequence_number: record.sequence_number,
        offset: record.offset.clone(),
        enqueued_time_utc: record.enqueued_time_utc.clone(),
        system_properties: owned_entries(&record.system_properties, form.system_properties_union()),
        properties: owned_entries(&record.properties, form.properties_union()),
        body: record.body.clone(),
    }
}

/// Checks two decodings record by record and field by field, naming the first difference.
pub fn assert_records_equal(ours: &[OwnedRecord], theirs: &[OwnedRecord], what: &str) {
    assert_eq!(ours.len(), theirs.len(), "{what}: record count");
    for (i, (a, b)) in ours.iter().zip(theirs).enumerate() {
        assert_eq!(
            a.sequence_number, b.sequence_number,
            "{what}: record {i} SequenceNumber"
        );
        assert_eq!(a.offset, b.offset, "{what}: record {i} Offset");
        assert_eq!(
            a.enqueued_time_utc, b.enqueued_time_utc,
            "{what}: record {i} EnqueuedTimeUtc"
        );
        assert_eq!(
            a.system_properties, b.system_properties,
            "{what}: record {i} SystemProperties"
        );
        assert_eq!(a.properties, b.properties, "{what}: record {i} Properties");
        assert_eq!(a.body, b.body, "{what}: record {i} Body");
    }
}

/// Decodes `file` with both readers, checks they agree, and checks both against `written` when
/// given. Returns the number of records.
pub fn check_against_library(file: &[u8], written: Option<&[OwnedRecord]>, what: &str) -> usize {
    let ours = decode_ours(file, Limits::default())
        .unwrap_or_else(|error| panic!("{what}: the prototype failed: {error}"));
    let theirs = decode_avro(file);
    assert_records_equal(&ours, &theirs, what);
    if let Some(written) = written {
        assert_records_equal(&ours, written, what);
    }
    ours.len()
}

// ---- Hand-built files of other schemas, for the generic reader ------------------------------

/// A small schema unrelated to Capture's.
pub const OTHER_SCHEMA: &str = r#"{"type":"record","name":"Other","fields":[{"name":"a","type":"int"},{"name":"b","type":"string"}]}"#;

/// The datum `{a: 1, b: "x"}` of [`OTHER_SCHEMA`]: three bytes.
pub fn other_datum() -> Vec<u8> {
    [long(1), bytes(b"x")].concat()
}

/// The value of [`other_datum`].
pub fn other_value() -> Value {
    Value::Record(vec![
        ("a".to_owned(), Value::Int(1)),
        ("b".to_owned(), Value::String("x".to_owned())),
    ])
}

/// A file of `schema` with the given blocks, each a record count and its data; deflate data is
/// compressed here.
pub fn generic_file(schema: &str, codec: TestCodec, blocks: &[(i64, Vec<u8>)]) -> Vec<u8> {
    let mut file = header_with(&[
        (b"avro.schema", schema.as_bytes()),
        (b"avro.codec", codec.name().as_bytes()),
    ]);
    for (count, data) in blocks {
        let data = match codec {
            TestCodec::Null => data.clone(),
            TestCodec::Deflate => deflate_raw(data),
        };
        file.extend(block(*count, &data));
    }
    file
}

/// Schemas whose datum takes no bytes, with that datum's value.
pub fn zero_byte_schemas() -> [(&'static str, Value); 2] {
    [
        (r#""null""#, Value::Null),
        (
            r#"{"type":"record","name":"Empty","fields":[]}"#,
            Value::Record(Vec::new()),
        ),
    ]
}

/// The record limit that the tests of blocks of zero-byte records set.
pub const RECORD_LIMIT: u64 = 4;

/// `Limits::max_block_records` by default. The tests state it rather than read it, so that a
/// change of the default fails them.
pub const DEFAULT_RECORD_LIMIT: u64 = 1 << 20;

/// A file of [`OTHER_SCHEMA`] with the given blocks.
pub fn other_file(codec: TestCodec, blocks: &[(i64, Vec<u8>)]) -> Vec<u8> {
    generic_file(OTHER_SCHEMA, codec, blocks)
}

/// Everything the generic reader yields, up to and including the first error.
pub fn read_generic(file: &[u8], limits: Limits) -> Vec<Result<Value, DecodeError>> {
    let Ok(FileReader::Generic(reader)) = read_file(file, limits) else {
        panic!("expected the generic reader");
    };
    reader.collect()
}

/// The generic reader's first error; panics if it reads the whole file.
pub fn generic_error(file: &[u8], limits: Limits) -> DecodeError {
    let items = read_generic(file, limits);
    match items.into_iter().find_map(Result::err) {
        Some(error) => error,
        None => panic!("expected an error"),
    }
}
