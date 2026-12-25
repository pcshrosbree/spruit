using System.Buffers.Binary;
using System.Text;
using CsCheck;
using Shouldly;
using Spruit.EventHubs.Capture;
using Xunit;
using static Spruit.EventHubs.Tests.Capture.AvroBytes;

namespace Spruit.EventHubs.Tests.Capture;

/// <summary>
/// The file's header, beside what the shared cases cover. The tests of an order break two rules at once, on purpose; the
/// others break one at most.
/// </summary>
public sealed class CaptureHeaderTests
{
    private const string SchemaText = "\"long\"";
    private static readonly byte[] s_schema = Entry(SchemaKey, SchemaText);
    private static readonly byte[] s_codec = Entry(CodecKey, "null");
    private static readonly byte[] s_other = Entry("k", "v");

    /// <summary>The key <c>avro.schema</c> has eleven bytes, so it is within this limit too.</summary>
    private static readonly CaptureLimits s_elevenBytes = new() { MaxMetadataEntries = 2, MaxMetadataEntryBytes = 11 };

    private static CaptureHeader Read(byte[] file, CaptureLimits? limits = null) =>
        Pieces.FromEach(file, source => source.ReadHeader(limits ?? CaptureLimits.Default), header => $"{header}");

    [Fact]
    public void Read_SoundHeader_GivesSchemaCodecMarkerAndEnd()
    {
        byte[] header = Header(Entry(SchemaKey, "\"\u00E9\""), Entry(CodecKey, "deflate"));
        UInt128 sync = BinaryPrimitives.ReadUInt128LittleEndian(Encoding.ASCII.GetBytes(Marker));
        CaptureHeader expected = new("\"\u00E9\"", 18, CaptureCodec.Deflate, sync, header.Length);
        Read([.. header, 1, 2, 3]).ShouldBe(expected);
    }

    [Fact]
    public void Read_NoCodecOrTheCodecNull_MeanTheSame()
    {
        Read(Header(s_schema)).Codec.ShouldBe(CaptureCodec.Null);
        Read(Header(s_schema, s_codec)).Codec.ShouldBe(CaptureCodec.Null);
    }

    /// <summary>Its value may be any bytes: only keys are text.</summary>
    [Fact]
    public void Read_UnknownKeyTwice_IsPassedOver()
    {
        byte[] other = Entry("writer", [0xFF]);
        Read(Header(other, s_schema, other)).Schema.ShouldBe(SchemaText);
    }

    /// <summary>Empty is not the same as absent: the schema is there, and is refused later as no JSON.</summary>
    [Fact]
    public void Read_EmptySchema_IsASchema()
    {
        Read(Header(Entry(SchemaKey, ""))).Schema.ShouldBe("");
    }

    /// <summary>Empty is not the same as absent, which would mean <c>null</c>.</summary>
    [Fact]
    public void Read_EmptyCodec_IsRefused()
    {
        ShouldRefuse(() => Read(Header(Entry(CodecKey, ""), s_schema)), CaptureError.UnsupportedCodec, 17);
    }

    /// <summary>A value that is passed over has the same limit as one that is kept.</summary>
    [Fact]
    public void Read_UnknownKeysValueLongerThanTheLimit_IsRefused()
    {
        byte[] header = Header(Entry("k", new string(' ', 12)), s_schema);
        ShouldExceed(() => Read(header, s_elevenBytes), CaptureLimitName.MetadataEntryBytes, 11, 7);
    }

    /// <summary>The place is where the schema starts, wherever in it the bad byte is.</summary>
    [Fact]
    public void Read_SchemaNotUtf8AfterAGoodByte_IsRefusedAtItsFirstByte()
    {
        ShouldRefuse(() => Read(Header(Entry(SchemaKey, [(byte)'{', 0xFF]))), CaptureError.InvalidUtf8, 18);
    }

    /// <summary>The place is where the key starts, wherever in it the bad byte is.</summary>
    [Fact]
    public void Read_KeyNotUtf8AfterAGoodByte_IsRefusedAtItsFirstByte()
    {
        byte[] entry = [.. Sized([(byte)'k', 0xFF]), .. Sized([])];
        ShouldRefuse(() => Read(Header(entry, s_schema)), CaptureError.InvalidUtf8, 6);
    }

    [Fact]
    public void Read_NoMetadata_HasNoSchema()
    {
        ShouldRefuse(() => Read(Header()), CaptureError.MissingSchema, null);
    }

    [Theory]
    [InlineData(SchemaKey)]
    [InlineData(CodecKey)]
    public void Read_KeyTwice_IsRefusedAtTheSecondKey(string key)
    {
        // Before the second key are its length, and what ends the header after the first two entries.
        int offset = Header(s_schema, s_codec).Length - CaptureHeader.SyncBytes;
        byte[] header = Header(s_schema, s_codec, Entry(key, ""));
        ShouldRefuse(() => Read(header), CaptureError.DuplicateMetadataKey, offset);
    }

    /// <summary>A message keeps the start of the name only, and nothing in it that could disturb a log.</summary>
    [Fact]
    public void Read_UnknownCodec_IsNamedInShortAndEscaped()
    {
        byte[] name = [(byte)'a', (byte)'\n', 0xFF, (byte)'"', (byte)'\\', .. Enumerable.Repeat((byte)'z', 50)];
        byte[] header = Header(Entry(CodecKey, name), s_schema);
        string expected = "\"a\\n\\xff\\\"\\\\" + new string('z', 27) + "\"";
        ShouldRefuse(() => Read(header), CaptureError.UnsupportedCodec, 17).Message.ShouldContain(expected);
    }

    [Fact]
    public void Read_EntryAsLongAsTheLimit_IsRead()
    {
        Read(Header(Entry(SchemaKey, new string(' ', 11))), s_elevenBytes).Schema.Length.ShouldBe(11);
    }

    [Fact]
    public void Read_ValueLongerThanTheLimit_IsRefused()
    {
        byte[] header = Header(Entry(SchemaKey, new string(' ', 12)));
        ShouldExceed(() => Read(header, s_elevenBytes), CaptureLimitName.MetadataEntryBytes, 11, 17);
    }

    [Fact]
    public void Read_KeyLongerThanTheLimit_IsRefused()
    {
        byte[] header = Header(Entry(new string('k', 12), ""), s_schema);
        ShouldExceed(() => Read(header, s_elevenBytes), CaptureLimitName.MetadataEntryBytes, 11, 5);
    }

    /// <summary>Order: a length is compared with the bytes that are left before it is compared with its limit.</summary>
    [Fact]
    public void Read_LengthPastTheEndAndOverTheLimit_IsRefusedForTheEnd()
    {
        byte[] input = [.. Magic, .. Long(1), .. Long(12), 0, 0, 0];
        ShouldRefuse(() => Read(input, s_elevenBytes), CaptureError.LengthExceedsInput, 5);
    }

    [Fact]
    public void Read_AsManyEntriesAsTheLimit_AreRead()
    {
        Read(Header(s_schema, s_other), s_elevenBytes).Schema.ShouldBe(SchemaText);
    }

    [Fact]
    public void Read_MoreEntriesThanTheLimit_IsRefused()
    {
        ShouldExceed(
            () => Read(Header(s_schema, s_other, s_other), s_elevenBytes),
            CaptureLimitName.MetadataEntries,
            2,
            4
        );
    }

    /// <summary>The Rust decoder has the same ones.</summary>
    [Fact]
    public void Default_Limits_AreThese()
    {
        CaptureLimits expected = new()
        {
            MaxMetadataEntries = 64,
            MaxMetadataEntryBytes = 65_536,
            MaxBlockRecords = 1_048_576,
            MaxBlockBytes = 134_217_728,
            MaxDecompressedBlockBytes = 134_217_728,
            MaxDecompressedFileBytes = 1_073_741_824,
            MaxMapEntries = 16_384,
            MaxBatchBytes = 536_870_912,
        };
        CaptureLimits.Default.ShouldBe(expected);
    }

    /// <summary>Order: the schema's text is checked before the codec.</summary>
    [Fact]
    public void Read_SchemaNotUtf8AndUnknownCodec_IsRefusedForTheSchema()
    {
        byte[] header = Header(Entry(SchemaKey, [0xFF]), Entry(CodecKey, "snappy"));
        ShouldRefuse(() => Read(header), CaptureError.InvalidUtf8, 18);
    }

    /// <summary>Order: the codec is checked before the marker.</summary>
    [Fact]
    public void Read_UnknownCodecAndMarkerCutShort_IsRefusedForTheCodec()
    {
        byte[] header = Header(s_schema, Entry(CodecKey, "snappy"));
        CaptureFormatException refusal = Should.Throw<CaptureFormatException>(() => Read(header[..^1]));
        refusal.Error.ShouldBe(CaptureError.UnsupportedCodec);
    }

    [Theory]
    [InlineData("obj\u0001")]
    [InlineData("OBj\u0001")]
    [InlineData("ObJ\u0001")]
    [InlineData("Obj\u0002")]
    public void Read_OtherMagicBytes_AreRefused(string other)
    {
        ShouldRefuse(() => Read(Encoding.ASCII.GetBytes(other)), CaptureError.BadMagic, 0);
    }

    /// <summary>Order: a key is checked before its value is read.</summary>
    [Fact]
    public void Read_KeyNotUtf8AndBadValue_IsRefusedForTheKey()
    {
        byte[] input = [.. Magic, .. Long(1), .. Sized([0xFF]), .. Long(-1)];
        ShouldRefuse(() => Read(input), CaptureError.InvalidUtf8, 6);
    }

    /// <summary>Order: a missing schema comes before an unknown codec and before a marker that is cut short.</summary>
    [Fact]
    public void Read_NoSchemaAndUnknownCodecAndMarkerCutShort_IsRefusedForTheSchema()
    {
        byte[] header = Header(Entry(CodecKey, "snappy"));
        ShouldRefuse(() => Read(header[..^1]), CaptureError.MissingSchema, null);
    }

    [Fact]
    public void Read_KeyNotUtf8_IsRefusedAtItsFirstByte()
    {
        byte[] entry = [.. Sized([0xFF]), .. Sized([])];
        ShouldRefuse(() => Read(Header(entry, s_schema)), CaptureError.InvalidUtf8, 6);
    }

    /// <summary>The error and its place for a cut in each part of the metadata.</summary>
    [Theory]
    [InlineData(4, nameof(CaptureError.Truncated), 4)]
    [InlineData(8, nameof(CaptureError.MapCountExceedsData), 4)]
    [InlineData(9, nameof(CaptureError.LengthExceedsInput), 5)]
    [InlineData(17, nameof(CaptureError.Truncated), 17)]
    [InlineData(20, nameof(CaptureError.LengthExceedsInput), 17)]
    [InlineData(40, nameof(CaptureError.Truncated), 40)]
    public void Read_CutInTheMetadata_IsRefusedWhereItShows(int length, string error, int offset)
    {
        byte[] cut = Header(s_schema, s_codec)[..length];
        ShouldRefuse(() => Read(cut), Enum.Parse<CaptureError>(error), offset);
    }

    /// <summary>No part of a header can be missing without a sign: every cut is refused, as bytes that ran out.</summary>
    [Fact]
    public void Read_HeaderCutAnywhere_IsRefused()
    {
        byte[] sound = Header(s_schema, s_codec);
        int marker = sound.Length - CaptureHeader.SyncBytes;
        CaptureError[] ranOut =
        [
            CaptureError.Truncated,
            CaptureError.LengthExceedsInput,
            CaptureError.MapCountExceedsData,
        ];
        for (int length = 0; length < sound.Length; length++)
        {
            byte[] cut = sound[..length];
            if (length < Magic.Length || length >= marker)
            {
                ShouldRefuse(() => Read(cut), CaptureError.Truncated, length < Magic.Length ? 0 : marker);
            }
            else
            {
                ranOut.ShouldContain(Should.Throw<CaptureFormatException>(() => Read(cut)).Error);
            }
        }
    }

    /// <summary>A damaged header is read or refused with the documented exception, and never another one.</summary>
    /// <remarks>
    /// <para>
    /// <b>What this proves:</b> whatever is wrong with a header, reading it ends, and a header that is read, or the place
    /// of its fault, lies inside the input.
    /// </para>
    /// <para>
    /// <b>Why random inputs matter:</b> nobody thinks of every way to damage a file. Changes to a sound header also get
    /// past its first checks, which bytes that are random altogether seldom do.
    /// </para>
    /// <para>
    /// <b>Parameters:</b> <c>changes</c>: 0 to 3 bytes, each set to any value at any place. <c>length</c>: where the input
    /// ends, from no bytes to all of them. As many bytes follow the header as it has itself, so that about half of the cuts
    /// leave it whole.
    /// </para>
    /// </remarks>
    [Fact]
    public void Read_DamagedHeader_IsReadOrRefused()
    {
        byte[] header = Header(s_schema, s_codec, s_other);
        byte[] sound = [.. header, .. new byte[header.Length]];
        Gen.Select(Gen.Select(Gen.Int[0, sound.Length - 1], Gen.Byte).Array[0, 3], Gen.Int[0, sound.Length])
            .Sample(
                (changes, length) =>
                {
                    byte[] file = [.. sound];
                    foreach ((int place, byte value) in changes)
                    {
                        file[place] = value;
                    }
                    try
                    {
                        Read(file[..length]).End.ShouldBeLessThanOrEqualTo(length);
                    }
                    catch (CaptureFormatException refusal)
                    {
                        (refusal.Offset ?? 0).ShouldBeInRange(0, length);
                    }
                }
            );
    }
}
