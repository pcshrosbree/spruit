using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;

namespace Spruit.EventHubs.Capture;

/// <summary>How the blocks of a Capture file are compressed (CAP-15).</summary>
internal enum CaptureCodec
{
    /// <summary>Not at all.</summary>
    Null,

    /// <summary>With raw deflate (RFC 1951), which has no zlib header or checksum.</summary>
    Deflate,
}

/// <summary>
/// What the header of a Capture file holds (CAP-6 to CAP-9): the writer schema's text, the codec and the sync marker.
/// Whether the schema is one that Spruit expects is for <see cref="CaptureSchemaText"/> to say.
/// </summary>
/// <param name="Schema">The writer schema's text.</param>
/// <param name="SchemaStart">Where that text starts in the file, after its length.</param>
/// <param name="Codec">The codec of the blocks.</param>
/// <param name="Sync">The 16 bytes that end the header and every block, as one number, to compare without a copy.</param>
/// <param name="End">Where the first block starts.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct CaptureHeader(
    string Schema,
    long SchemaStart,
    CaptureCodec Codec,
    UInt128 Sync,
    long End
)
{
    /// <summary>The length of a sync marker.</summary>
    public const int SyncBytes = 16;

    /// <summary>How much of the name of an unknown codec an error keeps. The names that Avro defines are shorter.</summary>
    private const int CodecNameBytes = 32;

    /// <summary>The bytes that a file starts with.</summary>
    public static ReadOnlySpan<byte> Magic => "Obj\u0001"u8;

    /// <summary>The key of the schema in the metadata.</summary>
    public static ReadOnlySpan<byte> SchemaKey => "avro.schema"u8;

    /// <summary>The key of the codec in the metadata.</summary>
    public static ReadOnlySpan<byte> CodecKey => "avro.codec"u8;

    /// <summary>
    /// Reads the header at the start of <paramref name="file"/>. The window starts with the file. If it is not the whole file,
    /// it has to hold what <see cref="CaptureHeaderNeeds"/> asked for.
    /// </summary>
    /// <exception cref="CaptureFormatException">The header is damaged, goes over a limit or names another codec.</exception>
    public static CaptureHeader Read(in CaptureWindow file, CaptureLimits limits)
    {
        AvroCursor cursor = new(file, 0);
        if (!cursor.Take(Magic.Length, "magic number").SequenceEqual(Magic))
        {
            CaptureFormatException.Throw(CaptureError.BadMagic, 0, $"The file is not an Avro object container file.");
        }
        ReadMetadata(ref cursor, limits, out Entry schema, out Entry codec);
        if (!schema.IsPresent)
        {
            CaptureFormatException.Throw(CaptureError.MissingSchema, null, $"The header has no avro.schema.");
        }
        ReadOnlySpan<byte> text = cursor.TakenAt(schema.Start, schema.Length);
        if (!Utf8.IsValid(text))
        {
            AvroCursor.ThrowNotUtf8(schema.Start, "avro.schema");
        }
        CaptureCodec parsed = codec.IsPresent
            ? ParseCodec(cursor.TakenAt(codec.Start, codec.Length), codec.Start)
            : CaptureCodec.Null;
        UInt128 sync = BinaryPrimitives.ReadUInt128LittleEndian(cursor.Take(SyncBytes, "header's sync marker"));
        return new CaptureHeader(Encoding.UTF8.GetString(text), schema.Start, parsed, sync, cursor.Position);
    }

    /// <summary>
    /// Reads the metadata, keeps the schema and the codec, and passes over the rest. Every key has to be UTF-8, those
    /// passed over included.
    /// </summary>
    /// <exception cref="CaptureFormatException">The metadata is damaged, has <c>avro.schema</c> or <c>avro.codec</c> twice, or goes over a limit.</exception>
    private static void ReadMetadata(ref AvroCursor cursor, CaptureLimits limits, out Entry schema, out Entry codec)
    {
        schema = default;
        codec = default;
        AvroMapBlocks blocks = new(CaptureLimitName.MetadataEntries, limits.MaxMetadataEntries);
        while (blocks.NextEntry(ref cursor))
        {
            ReadOnlySpan<byte> key = ReadEntry(ref cursor, limits, out Entry keyPlace);
            if (!Utf8.IsValid(key))
            {
                AvroCursor.ThrowNotUtf8(keyPlace.Start, "metadata key");
            }
            ReadEntry(ref cursor, limits, out Entry value);
            if (key.SequenceEqual(SchemaKey))
            {
                Keep(ref schema, value, "avro.schema", keyPlace.Start);
            }
            else if (key.SequenceEqual(CodecKey))
            {
                Keep(ref codec, value, "avro.codec", keyPlace.Start);
            }
        }
    }

    /// <exception cref="CaptureFormatException">The slot is taken: the header has the key twice.</exception>
    private static void Keep(ref Entry slot, Entry value, string key, long keyStart)
    {
        if (slot.IsPresent)
        {
            CaptureFormatException.Throw(
                CaptureError.DuplicateMetadataKey,
                keyStart,
                $"The header has {key} again at byte {keyStart}."
            );
        }
        slot = value;
    }

    /// <summary>Reads a metadata key or value. Both are a length and that many bytes.</summary>
    /// <exception cref="CaptureFormatException">The length is damaged, negative, more than the bytes left or over its limit.</exception>
    private static ReadOnlySpan<byte> ReadEntry(ref AvroCursor cursor, CaptureLimits limits, out Entry place)
    {
        long start = cursor.Position;
        long length = cursor.ReadLength("metadata entry");
        if (length > limits.MaxMetadataEntryBytes)
        {
            CaptureFormatException.ThrowLimit(
                CaptureLimitName.MetadataEntryBytes,
                limits.MaxMetadataEntryBytes,
                start,
                "The metadata entry"
            );
        }
        place = new Entry(cursor.Position, (int)length, IsPresent: true); // At most the limit, which is an int.
        return cursor.Take(place.Length, "metadata entry");
    }

    /// <exception cref="CaptureFormatException">Spruit does not read this codec.</exception>
    private static CaptureCodec ParseCodec(ReadOnlySpan<byte> name, long start)
    {
        if (!TryParseCodec(name, out CaptureCodec codec))
        {
            CaptureFormatException.Throw(
                CaptureError.UnsupportedCodec,
                start,
                $"The codec \"{Escape(name[..Math.Min(name.Length, CodecNameBytes)])}\" at byte {start} is not supported."
            );
        }
        return codec;
    }

    /// <summary>The codec of this name, if Spruit reads it.</summary>
    public static bool TryParseCodec(ReadOnlySpan<byte> name, out CaptureCodec codec)
    {
        codec = name.SequenceEqual("deflate"u8) ? CaptureCodec.Deflate : CaptureCodec.Null;
        return codec == CaptureCodec.Deflate || name.SequenceEqual("null"u8);
    }

    /// <summary>
    /// The bytes as text, on one line and without a loose quotation mark: written as in a string literal, with every byte
    /// escaped that is not printable ASCII. For an error's message only.
    /// </summary>
    private static string Escape(ReadOnlySpan<byte> bytes)
    {
        StringBuilder text = new();
        foreach (byte b in bytes)
        {
            _ = b switch
            {
                (byte)'\t' => text.Append("\\t"),
                (byte)'\r' => text.Append("\\r"),
                (byte)'\n' => text.Append("\\n"),
                (byte)'\'' or (byte)'"' or (byte)'\\' => text.Append('\\').Append((char)b),
                >= (byte)' ' and <= (byte)'~' => text.Append((char)b),
                _ => text.Append(CultureInfo.InvariantCulture, $"\\x{b:x2}"),
            };
        }
        return text.ToString();
    }

    /// <summary>Where a metadata key's or value's bytes are in the file.</summary>
    [StructLayout(LayoutKind.Auto)]
    private readonly record struct Entry(long Start, int Length, bool IsPresent);
}
