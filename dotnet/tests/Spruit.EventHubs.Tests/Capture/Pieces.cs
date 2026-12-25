using Shouldly;
using Spruit.EventHubs.Capture;

namespace Spruit.EventHubs.Tests.Capture;

/// <summary>
/// A source that never fails, for a file from memory. It brings what the decoder asks for, and a fixed number of bytes ahead
/// of that. Or it brings one byte at a time, whatever it is asked for, so that the decoder has to ask again within an item.
/// </summary>
/// <remarks>
/// The decoder sees no byte that has not been brought, so a step that needs more than was asked for gives another result than
/// the whole file. When more is brought, the bytes move to a new array and the old one is wiped, so that a step cannot use
/// what it saw before.
/// </remarks>
internal sealed class Pieces
{
    /// <summary>For the source that reads ahead: more than the items of a small file, and less than a large block.</summary>
    private const int SomeAhead = 100;

    private readonly byte[] _file;

    /// <summary>How far it reads ahead. Null if the file is there from the start, and then stays, as a file from memory does.</summary>
    private readonly int? _ahead;
    private byte[] _there;
    private int _start;

    private Pieces(byte[] file, int there, int? ahead)
    {
        _file = file;
        _ahead = ahead;
        _there = file[..there];
        Brought = there;
    }

    private bool OneByOne { get; init; }

    /// <summary>Where the bytes end that have been brought.</summary>
    public int Brought { get; private set; }

    /// <summary>A file that is there from the start.</summary>
    public static Pieces Whole(byte[] file) => new(file, file.Length, ahead: null);

    /// <summary>A file of which nothing is there yet.</summary>
    public static Pieces Arriving(byte[] file, int ahead = 0) => new(file, 0, ahead);

    /// <summary>A file that arrives one byte at a time.</summary>
    public static Pieces ByteByByte(byte[] file) => new(file, 0, 0) { OneByOne = true };

    /// <summary>
    /// The three sources of <c>testdata/capture/README.md</c>: memory, one that brings only what it is asked for, and one that
    /// reads ahead.
    /// </summary>
    public static Pieces[] Sources(byte[] file) => [Whole(file), Arriving(file), Arriving(file, SomeAhead)];

    /// <summary>Reads the file from each of <see cref="Sources"/>, which have to give the same result or the same error.</summary>
    public static T FromEach<T>(byte[] file, Func<Pieces, T> read, Func<T, string> written)
    {
        string[] outcomes = [.. Sources(file).Select(source => Outcome(source, read, written))];
        outcomes[1].ShouldBe(outcomes[0], "only what was asked for");
        outcomes[2].ShouldBe(outcomes[0], "read ahead");
        return read(Whole(file));
    }

    /// <summary>All that an error says.</summary>
    public static string Written(CaptureFormatException? fault) =>
        fault is null
            ? "no error"
            : $"{fault.Error}, {fault.Offset}, {fault.Record}, {fault.DataOffset}, {fault.Limit}, {fault.LimitValue}: {fault.Message}";

    public CaptureHeader ReadHeader(CaptureLimits limits)
    {
        CaptureHeaderNeeds needs = new(limits);
        while (_ahead is not null && needs.Next(Window()) is long to)
        {
            Bring(to);
        }
        return CaptureHeader.Read(Window(), limits);
    }

    /// <summary>Reads the next block, and lets go of the bytes before it.</summary>
    public bool ReadBlock(CaptureBlockReader reader, CaptureBatch batch)
    {
        if (_ahead is not null)
        {
            Move(checked((int)reader.Blocks.Offset), Brought);
        }
        while (_ahead is not null && reader.Blocks.Needs(Window()) is long to)
        {
            Bring(to);
        }
        return reader.ReadBlock(Window(), batch);
    }

    private static string Outcome<T>(Pieces source, Func<Pieces, T> read, Func<T, string> written)
    {
        try
        {
            return written(read(source));
        }
        catch (CaptureFormatException fault)
        {
            return Written(fault);
        }
    }

    private CaptureWindow Window() => new(_there, _start, _file.Length);

    private void Bring(long to)
    {
        to.ShouldBeGreaterThan(Brought, "asked for bytes that are there");
        to.ShouldBeLessThanOrEqualTo(_file.Length, "asked for more than the file");
        int ahead = _ahead.ShouldNotBeNull("the whole file is there");
        Move(_start, OneByOne ? Brought + 1 : (int)Math.Min(to + ahead, _file.Length));
    }

    private void Move(int start, int end)
    {
        Array.Clear(_there);
        _there = _file[start..end];
        _start = start;
        Brought = end;
    }
}
