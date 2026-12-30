using System.Runtime.InteropServices;
using System.Text;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Tests.Capture;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>An event of a <see cref="SmallFile"/>.</summary>
/// <param name="Number">Its sequence number.</param>
/// <param name="Milliseconds">Its enqueued time, from the beginning of 1970 on. Null for none that can be used.</param>
/// <param name="Offset">Its offset. Null for none that can be used.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct SmallEvent(long Number, long? Milliseconds, string? Offset);

/// <summary>What is wrong with a <see cref="SmallFile"/>, behind its last block or as a whole.</summary>
internal enum SmallFault
{
    /// <summary>A damaged block. It stands for every damage.</summary>
    BadSyncMarker,

    /// <summary>A block with more records than <see cref="SmallFile.Limits"/> allow.</summary>
    LimitExceeded,

    /// <summary>A codec that Spruit does not read. It stands in the header.</summary>
    UnsupportedCodec,

    /// <summary>Storage does not have the file any more.</summary>
    FileGone,

    /// <summary>Storage has another version of it.</summary>
    FileChanged,

    /// <summary>It has to be restored first.</summary>
    FileInArchiveTier,
}

/// <summary>
/// Makes a Capture file from a few events and at most one fault. Both languages make the same ones: the README of <c>testdata/partition-lists/</c> says how.
/// </summary>
/// <param name="Blocks">The events of each block.</param>
/// <param name="Fault">What is wrong with it, or null.</param>
internal sealed record SmallFile(SmallEvent[][] Blocks, SmallFault? Fault)
{
    private const int MostRecords = 8;

    /// <summary>The number of the event in a block that no reader may let through. No list has it.</summary>
    private const long NeverSeen = 987_654_321;

    private static readonly byte[] s_header = HeaderWith("null");
    private static readonly byte[] s_otherCodec = HeaderWith("other");

    /// <summary>With these, <see cref="SmallFault.LimitExceeded"/> goes over a limit, and no other block of a list does.</summary>
    public static CaptureLimits Limits { get; } = new() { MaxBlockRecords = MostRecords };

    private static byte[] HeaderWith(string codec)
    {
        // The schema that Capture writes, from a shared case.
        byte[] file = File.ReadAllBytes(
            Path.Combine(AppContext.BaseDirectory, "testdata/stream/hole-between-two-blocks/blobs/events.avro")
        );
        string schema = CaptureHeader.Read(CaptureWindow.Whole(file), CaptureLimits.Default).Schema;
        return AvroBytes.Header(
            AvroBytes.Entry(AvroBytes.SchemaKey, schema),
            AvroBytes.Entry(AvroBytes.CodecKey, codec)
        );
    }

    /// <summary>The file at this place of a list. Its name says which place that is.</summary>
    public ListedFile At(int index)
    {
        string name = $"namespace/hub/0/{index:D3}.avro";
        return Fault switch
        {
            SmallFault.FileGone => WithoutBytes(name, Unavailable.Gone),
            SmallFault.FileChanged => WithoutBytes(name, Unavailable.Changed),
            SmallFault.FileInArchiveTier => WithoutBytes(name, Unavailable.InArchiveTier),
            SmallFault.UnsupportedCodec when Blocks.Length > 0 => throw Impossible(),
            _ => new ListedFile(name, Bytes()),
        };
    }

    private ListedFile WithoutBytes(string name, Unavailable why) =>
        Blocks.Length == 0 ? new ListedFile(name, why) : throw Impossible();

    private InvalidOperationException Impossible() => new($"No file can have blocks before {Fault}.");

    /// <summary>What the file holds. Not for one that storage doesn't give.</summary>
    public byte[] Bytes()
    {
        SmallEvent never = new(NeverSeen, 0, "never");
        IEnumerable<byte[]> behind = Fault switch
        {
            SmallFault.BadSyncMarker => [BlockOf([never], "another-sync-mrk")],
            SmallFault.LimitExceeded => [BlockOf([.. Enumerable.Repeat(never, MostRecords + 1)], AvroBytes.Marker)],
            // A file without events has one empty block, in all that we have seen of Capture. A header alone is refused.
            null when Blocks.Length == 0 => [BlockOf([], AvroBytes.Marker)],
            _ => [],
        };
        return
        [
            .. Fault is SmallFault.UnsupportedCodec ? s_otherCodec : s_header,
            .. Blocks.SelectMany(block => BlockOf(block, AvroBytes.Marker)),
            .. behind.SelectMany(block => block),
        ];
    }

    private static byte[] BlockOf(SmallEvent[] events, string marker) =>
        [
            .. AvroBytes.Long(events.Length),
            .. AvroBytes.Sized([.. events.SelectMany(RecordOf)]),
            .. Encoding.ASCII.GetBytes(marker),
        ];

    /// <summary>
    /// The six fields of a record (CAP-10). The time stands only in an annotation, since the reader takes it from there. The field for it stays empty.
    /// </summary>
    private static byte[] RecordOf(SmallEvent one)
    {
        byte[] annotations = one.Milliseconds is long time
            ?
            [
                .. AvroBytes.Long(1),
                .. AvroBytes.Sized("x-opt-enqueued-time"u8.ToArray()),
                .. AvroBytes.Long(0),
                .. AvroBytes.Long(time),
            ]
            : [];
        return
        [
            .. AvroBytes.Long(one.Number),
            .. AvroBytes.Sized(Encoding.UTF8.GetBytes(one.Offset ?? "")),
            .. AvroBytes.Sized([]),
            .. annotations,
            AvroBytes.End,
            AvroBytes.End,
            .. AvroBytes.Long(1),
            .. AvroBytes.Sized("body"u8.ToArray()),
        ];
    }
}
