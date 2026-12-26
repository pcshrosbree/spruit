using System.Globalization;
using System.Text;
using Shouldly;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Tests.Capture;

namespace Spruit.EventHubs.Fuzz;

/// <summary>Takes an input as the blocks of a file, behind a sound header that no input can change.</summary>
/// <remarks>
/// <b>What has to hold:</b> each block is read or refused with a <see cref="CaptureFormatException"/>. In pieces the file gives the
/// same events and the same error as whole. A refused block gives no event, and gives the same error when it is asked for again.
/// Each block takes some bytes, and the end comes only where the file ends.
/// <para>
/// Each input is read behind two headers, one for each schema that Spruit reads. Both are of uncompressed files, so .NET's
/// decompressor sees no byte. .NET's JSON reader sees only their two schemas, once, when the first input arrives.
/// </para>
/// </remarks>
internal sealed class BlocksTarget
{
    private readonly (byte[] Bytes, CaptureHeader Header, CaptureSchema Schema)[] _headers =
    [
        Fixed("documented-schema.avro"),
        Fixed("two-blocks.avro"),
    ];

    /// <summary>The decoder asks for one, and never uses it for an uncompressed file.</summary>
    private readonly CaptureInflater _inflater = new();

    public BlocksTarget()
    {
        _headers
            .Select(header => header.Schema)
            .Distinct()
            .Count()
            .ShouldBe(_headers.Length, "one header for each schema");
    }

    /// <summary>The marker that ends each header, and has to end each block behind it.</summary>
    public IEnumerable<byte[]> SyncMarkers => _headers.Select(header => header.Bytes[^CaptureHeader.SyncBytes..]);

    /// <summary>The blocks of an uncompressed file, once for each header, with that header's marker in place of the file's own.</summary>
    /// <remarks>Also where the same bytes are in a body. A seed only has to be a good start.</remarks>
    /// <returns>Nothing, if the file is compressed or its header is refused.</returns>
    public IEnumerable<byte[]> SeedsOf(byte[] file)
    {
        CaptureHeader header;
        try
        {
            header = CaptureHeader.Read(CaptureWindow.Whole(file), CaptureLimits.Default);
        }
        catch (CaptureFormatException)
        {
            return [];
        }
        int end = checked((int)header.End);
        return header.Codec == CaptureCodec.Null
            ? SyncMarkers.Select(marker => Replaced(file[end..], file[(end - CaptureHeader.SyncBytes)..end], marker))
            : [];
    }

    public void Run(byte[] blocks)
    {
        foreach ((byte[] bytes, CaptureHeader header, CaptureSchema schema) in _headers)
        {
            Run([.. bytes, .. blocks], header, schema);
        }
    }

    private void Run(byte[] file, CaptureHeader header, CaptureSchema schema)
    {
        CaptureLimits limits = CaptureLimits.Default;
        CaptureBlockReader reader = new(header, schema, limits, _inflater);
        CaptureBlockReader other = new(header, schema, limits, _inflater);
        Pieces whole = Pieces.Whole(file);
        Pieces pieces = Pieces.Arriving(file);
        pieces.ReadHeader(limits).ShouldBe(header);
        CaptureBatch batch = new();
        CaptureBatch otherBatch = new();
        EventResolver resolver = new();
        List<EventHubsEvent> events = [];
        // An event that cannot be used ends a program's read. The blocks behind it are still tested.
        bool isResolving = true;
        long passed = header.End;
        while (true)
        {
            (bool isThere, string? fault) = Read(whole, reader, batch);
            Read(pieces, other, otherBatch).ShouldBe((isThere, fault), "in pieces");
            otherBatch.Events.Select(Written).ShouldBe(batch.Events.Select(Written), "in pieces");
            other.Blocks.Offset.ShouldBe(reader.Blocks.Offset, "in pieces");
            if (fault is not null)
            {
                batch.Events.ShouldBeEmpty();
                Read(whole, reader, batch).ShouldBe((isThere, fault), "asked for again");
                Read(pieces, other, otherBatch).ShouldBe((isThere, fault), "asked for again, in pieces");
                batch.Events.ShouldBeEmpty("asked for again");
                otherBatch.Events.ShouldBeEmpty("asked for again, in pieces");
                reader.Blocks.Offset.ShouldBe(passed, "a refused block stays the next one");
                other.Blocks.Offset.ShouldBe(passed, "a refused block stays the next one, in pieces");
                return;
            }
            if (!isThere)
            {
                batch.Events.ShouldBeEmpty();
                passed.ShouldBe(file.Length, "the end of the file");
                reader.Blocks.Offset.ShouldBe(file.Length, "after the end of the file");
                passed.ShouldBeGreaterThan(header.End, "a file has a block");
                return;
            }
            reader.Blocks.Offset.ShouldBeGreaterThan(passed, "each block takes some bytes");
            passed = reader.Blocks.Offset;
            batch.CountBlock();
            otherBatch.CountBlock();
            events.Clear();
            isResolving = isResolving && resolver.ResolveBlock(batch.Events, events) is null;
            if (isResolving)
            {
                events.Count.ShouldBe(batch.Events.Count);
            }
        }
    }

    private static (bool IsThere, string? Fault) Read(Pieces source, CaptureBlockReader reader, CaptureBatch batch)
    {
        try
        {
            return (source.ReadBlock(reader, batch), null);
        }
        catch (CaptureFormatException fault)
        {
            return (false, Pieces.Written(fault));
        }
    }

    /// <summary>All of an event, to compare it with another one. A text comes with its length, so that no two events look the same.</summary>
    private static string Written(StoredEvent stored) =>
        $"{stored.SequenceNumber} {Sized(stored.Offset)} {Hex(stored.EnqueuedTimeUtc)} [{Written(stored.SystemProperties.Span)}] [{Written(stored.Properties)}] {(stored.Body is ReadOnlyMemory<byte> body ? Hex(body) : "none")}";

    private static string Written(ReadOnlySpan<StoredProperty> properties)
    {
        StringBuilder text = new();
        foreach (StoredProperty property in properties)
        {
            // A double is compared by its bits, since a NaN is equal to nothing.
            string value = property.Kind switch
            {
                PropertyKind.String => Sized(property.Text),
                PropertyKind.Bytes => Hex(property.Bytes),
                _ => $"{property.Long:x}",
            };
            text.Append(CultureInfo.InvariantCulture, $"{Sized(property.Key)} {property.Kind} {value}, ");
        }
        return text.ToString();
    }

    private static string Sized(string text) => $"{text.Length}:{text}";

    private static string Hex(ReadOnlyMemory<byte> bytes) => Convert.ToHexString(bytes.Span);

    private static byte[] Replaced(byte[] bytes, byte[] old, byte[] next)
    {
        for (int at = 0; bytes.AsSpan(at).IndexOf(old) is int found and >= 0; at += found + old.Length)
        {
            next.CopyTo(bytes, at + found);
        }
        return bytes;
    }

    /// <summary>The header of a sound, uncompressed file.</summary>
    private static (byte[] Bytes, CaptureHeader Header, CaptureSchema Schema) Fixed(string name)
    {
        byte[] file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "headers", name));
        CaptureHeader header = CaptureHeader.Read(CaptureWindow.Whole(file), CaptureLimits.Default);
        header.Codec.ShouldBe(CaptureCodec.Null, "only our own code is tested");
        return (file[..checked((int)header.End)], header, CaptureSchemaText.Identify(header));
    }
}
