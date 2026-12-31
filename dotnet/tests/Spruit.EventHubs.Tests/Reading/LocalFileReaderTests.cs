using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CsCheck;
using Shouldly;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Tests.Capture;
using Xunit;
using static Spruit.EventHubs.Tests.Capture.AvroBytes;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// The read of a local file from a disk that does as it is told. What real files, folders and pipes give is in
/// <see cref="LocalFileTests"/>.
/// </summary>
[Collection(MeasuringTests.Name)]
public sealed class LocalFileReaderTests
{
    /// <summary>What one read asks for if it may.</summary>
    private const int ReadBytes = 64 * 1024;
    private const string Name = "/files/events.avro";
    private const string Changed = "The file has changed since it was opened.";

    /// <summary>The text of a schema that Spruit reads.</summary>
    private static readonly string s_schema = CaptureHeader
        .Read(
            CaptureWindow.Whole(
                File.ReadAllBytes(
                    Path.Combine(
                        AppContext.BaseDirectory,
                        "testdata",
                        "stream",
                        "hole-between-two-blocks",
                        "blobs",
                        "events.avro"
                    )
                )
            ),
            CaptureLimits.Default
        )
        .Schema;

    private static readonly int s_headerLength = CaptureFileOf("null").Length;

    private static byte[] CaptureFileOf(string codec, params byte[][] blocks) =>
        [.. Header(Entry(SchemaKey, s_schema), Entry(CodecKey, codec)), .. blocks.SelectMany(block => block)];

    /// <summary>A block of one event whose body has so many bytes.</summary>
    private static byte[] EventBlock(long number, int body = 5) => Block(1, EventRecord(number, body));

    private static byte[] EventRecord(long number, int body)
    {
        StoredEvent stored = StoredEvents.Sample(number);
        // They differ from their neighbours, and from those of other events.
        stored.Body = Enumerable.Range((int)number, body).Select(place => (byte)(place % 251)).ToArray();
        return StoredEvents.Record(stored);
    }

    private static byte[][] SmallEvents(int count) => [.. Enumerable.Range(1, count).Select(n => EventBlock(n))];

    private static (List<long> Numbers, Exception? Error) Read(Told told, CaptureLimits? limits = null) =>
        Read(CaptureFile.ReadEventsFromFile(new ToldDisk(told), Name, limits ?? CaptureLimits.Default));

    private static (List<long> Numbers, Exception? Error) Read(IEnumerable<EventHubsEvent> events) =>
        Loop.Run(events, found => found.SequenceNumber);

    /// <summary>So that a file of many small blocks does not cost a call each.</summary>
    [Fact]
    public void Read_SmallBlocks_ComeWithOneRead()
    {
        Told told = new(CaptureFileOf("null", SmallEvents(9)));

        (List<long> numbers, Exception? error) = Read(told);

        error.ShouldBeNull();
        numbers.ShouldBe([1, 2, 3, 4, 5, 6, 7, 8, 9]);
        told.Reads.ShouldBe([(0, told.File.Length)]);
    }

    /// <summary>A block larger than a read is asked for in full once its size is known.</summary>
    [Fact]
    public void Read_LargeBlocks_AreAskedForInFull()
    {
        byte[] large = EventBlock(1, 2 * ReadBytes);
        byte[] next = EventBlock(2, 2 * ReadBytes);
        Told told = new(CaptureFileOf("null", large, next));
        int second = s_headerLength + large.Length;

        (List<long> numbers, Exception? error) = Read(told);

        error.ShouldBeNull();
        numbers.ShouldBe([1, 2]);
        told.Reads.ShouldBe([
            (0, ReadBytes),
            (ReadBytes, second - ReadBytes),
            (second, ReadBytes),
            (second + ReadBytes, told.File.Length - second - ReadBytes),
        ]);
    }

    /// <summary>CAP-35: what is read ahead is never more than the limit for one stored block.</summary>
    [Fact]
    public void Read_ASmallLimitForABlock_ReadsNoFurtherAhead()
    {
        const int Limit = 200;
        Told told = new(CaptureFileOf("null", SmallEvents(9)));

        (List<long> numbers, Exception? error) = Read(told, CaptureLimits.Default with { MaxBlockBytes = Limit });

        error.ShouldBeNull();
        numbers.Count.ShouldBe(9);
        // The first look at a file is for the four bytes that it starts with.
        told.Reads[0].ShouldBe((0, Magic.Length + Limit));
        // Each one after it asks for the rest of a block at most, and for as much ahead.
        told.Reads.Count.ShouldBeGreaterThan(5);
        told.Reads.ShouldAllBe(read => read.Asked <= s_headerLength + Limit);
        told.Reads.Where(read => read.Place > s_headerLength)
            .ShouldAllBe(read => read.Asked <= EventBlock(1).Length + Limit);
    }

    /// <summary>The same for every read, held against what the decoder needs at that moment.</summary>
    [Fact]
    public void NeedsBlock_ASmallLimitForABlock_PlansNoFurtherAhead()
    {
        const int Limit = 200;
        const int Count = 40;
        byte[] file = CaptureFileOf("null", SmallEvents(Count));
        CaptureLimits limits = CaptureLimits.Default with { MaxBlockBytes = Limit };
        FileWindow window = new(file.Length, limits);
        while (window.NeedsHeader())
        {
            Feed(window, file);
        }
        CaptureBlocks blocks = new(CaptureHeader.Read(window.Bytes, limits), limits, new CaptureInflater());
        int found = 0;
        int atTheBound = 0;
        do
        {
            atTheBound += FeedUpTo(
                Limit,
                window,
                file,
                () => window.NeedsBlock(blocks),
                () => blocks.Needs(window.Bytes)
            );
            if (!blocks.TryRead(window.Bytes, out CaptureBlock block))
            {
                break;
            }
            blocks.Pass(block.After);
            found++;
        } while (true);

        found.ShouldBe(Count);
        atTheBound.ShouldBeGreaterThan(5);
    }

    /// <summary>The same for the header, whose entries are longer than what may be read ahead.</summary>
    [Fact]
    public void NeedsHeader_ASmallLimitForABlock_PlansNoFurtherAhead()
    {
        const int Limit = 200;
        const int Others = 20;
        byte[] value = new byte[3 * Limit];
        CaptureLimits limits = CaptureLimits.Default with { MaxBlockBytes = Limit };
        byte[] file = [.. LongHeader(Others, value), .. new byte[10 * Limit]];
        FileWindow window = new(file.Length, limits);
        // The decoder's own answer, from a second one that is asked beside the window's.
        CaptureHeaderNeeds header = new(limits);

        int atTheBound = FeedUpTo(Limit, window, file, window.NeedsHeader, () => header.Next(window.Bytes));

        atTheBound.ShouldBeGreaterThan(Others);
    }

    /// <summary>
    /// Makes one read after another, up to the first no. Each one has to end <paramref name="limit"/> bytes behind what the decoder
    /// needs at that moment, or at the end of the file.
    /// </summary>
    /// <returns>How many ended before the end of the file.</returns>
    private static int FeedUpTo(
        int limit,
        FileWindow window,
        byte[] file,
        Func<bool> needsRead,
        Func<long?> decoderNeeds
    )
    {
        int atTheBound = 0;
        // Each read brings all that it asks for. So the decoder's own answer is the one that the plan is made for.
        long needed = decoderNeeds() ?? 0;
        while (needsRead())
        {
            long end = window.Place + window.Room.Length;
            end.ShouldBe(Math.Min(needed + limit, file.Length));
            atTheBound += end < file.Length ? 1 : 0;
            Feed(window, file);
            needed = decoderNeeds() ?? 0;
        }
        return atTheBound;
    }

    /// <summary>A header with this many entries besides the two that Spruit reads.</summary>
    private static byte[] LongHeader(int others, byte[] value) =>
        Header([
            Entry(SchemaKey, s_schema),
            Entry(CodecKey, "null"),
            .. Enumerable.Range(0, others).Select(number => Entry($"{number}", value)),
        ]);

    /// <summary>One read, which brings all that it asks for or <paramref name="atMost"/> bytes. The window has to go on by as many.</summary>
    private static void Feed(FileWindow window, byte[] file, int atMost = int.MaxValue)
    {
        long before = window.Place;
        int count = Math.Min(window.Room.Length, atMost);
        file.AsSpan((int)before, count).CopyTo(window.Room.Span);
        window.Add(count);
        window.Place.ShouldBe(before + count);
        count.ShouldBePositive();
    }

    /// <summary>If a read brings less than is needed, the next one asks for the rest of the same bytes, and for none farther on.</summary>
    [Fact]
    public void NeedsHeaderAndNeedsBlock_AfterAShortRead_AskForTheRestOfTheSame()
    {
        byte[] file = CaptureFileOf("null", EventBlock(1), EventBlock(2, 2 * ReadBytes));
        FileWindow window = new(file.Length, CaptureLimits.Default);

        window.NeedsHeader().ShouldBeTrue();
        window.Room.Length.ShouldBe(ReadBytes);
        Feed(window, file, atMost: 1);
        window.NeedsHeader().ShouldBeTrue();
        (window.Place, window.Room.Length).ShouldBe((1, ReadBytes - 1));

        while (window.NeedsHeader())
        {
            Feed(window, file, atMost: s_headerLength - (int)window.Place);
        }
        CaptureBlocks blocks = new(
            CaptureHeader.Read(window.Bytes, CaptureLimits.Default),
            CaptureLimits.Default,
            new CaptureInflater()
        );
        // Byte by byte, until more than one is needed at once: the block's count and its size have come.
        while (window.NeedsBlock(blocks) && blocks.Needs(window.Bytes) == window.Place + 1)
        {
            Feed(window, file, atMost: 1);
        }
        long end = window.Place + window.Room.Length;
        end.ShouldBe(window.Place + ReadBytes);
        Feed(window, file, atMost: 1);
        window.NeedsBlock(blocks).ShouldBeTrue();
        (window.Place + window.Room.Length).ShouldBe(end);
    }

    /// <summary>
    /// A header can have 64 entries of 64 KiB for each of its texts, and they arrive one after another. If the buffer grew by one of
    /// them at a time, all of it would be copied each time.
    /// </summary>
    [Fact]
    public void BringHeader_ManyLongEntries_AreNotCopiedForEachOfThem()
    {
        const int Others = 62;
        byte[] file = LongHeader(Others, new byte[CaptureLimits.Default.MaxMetadataEntryBytes]);
        using DiskSource<ToldDisk> source = new(new ToldDisk(new Told(file)), CaptureLimits.Default);

        long before = GC.GetAllocatedBytesForCurrentThread();
        CaptureWindow header = source.BringHeader();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        header.Bytes.Span.SequenceEqual(file).ShouldBeTrue();
        allocated.ShouldBeLessThan(3L * file.Length);
        MemoryMarshal.TryGetArray(header.Bytes, out ArraySegment<byte> held).ShouldBeTrue();
        held.Array.ShouldNotBeNull().Length.ShouldBe(file.Length);
    }

    /// <summary>The buffer for a header grows with the header, and not to the length of the file.</summary>
    [Fact]
    public void BringHeader_ALongFileBehindIt_GetsNoRoomForTheFile()
    {
        byte[] header = LongHeader(others: 10, new byte[CaptureLimits.Default.MaxMetadataEntryBytes]);
        byte[] file = [.. header, .. new byte[20 * header.Length]];
        using DiskSource<ToldDisk> source = new(new ToldDisk(new Told(file)), CaptureLimits.Default);

        CaptureWindow brought = source.BringHeader();

        MemoryMarshal.TryGetArray(brought.Bytes, out ArraySegment<byte> held).ShouldBeTrue();
        held.Array.ShouldNotBeNull().Length.ShouldBeInRange(header.Length, 3 * header.Length);
    }

    /// <summary>Its bytes come behind those that are kept from the read before, in a buffer that has to grow for them.</summary>
    [Fact]
    public void Read_ABlockLargerThanAllBeforeIt_KeepsItsBytes()
    {
        byte[] file = CaptureFileOf(
            "null",
            [.. SmallEvents(5), EventBlock(6, 3 * ReadBytes), EventBlock(7, 5 * ReadBytes), EventBlock(8)]
        );

        // Written only when the loop has ended: an event keeps its values while the buffer is used again.
        (List<EventHubsEvent> given, Exception? error) = Loop.Run(
            CaptureFile.ReadEventsFromFile(new ToldDisk(new Told(file)), Name, CaptureLimits.Default),
            found => found
        );

        error.ShouldBeNull();
        given.Count.ShouldBe(8);
        given
            .Select(Loop.AllOf)
            .SequenceEqual(CaptureFile.ReadEvents(file).Select(Loop.AllOf), StringComparer.Ordinal)
            .ShouldBeTrue();
    }

    /// <summary>CAP-37: the length is the one that the file had when it was opened, for the first read and for a later one.</summary>
    [Theory]
    [InlineData(5)]
    [InlineData(2 * ReadBytes)]
    public void Read_AFileThatHasGrown_AsksForNothingBeyondItsLength(int body)
    {
        byte[] file = CaptureFileOf("null", [.. Enumerable.Range(1, 3).Select(n => EventBlock(n, body))]);
        Told told = new([.. file, .. new byte[99]]) { Length = file.Length };

        (List<long> numbers, Exception? error) = Read(told);

        error.ShouldBeNull();
        numbers.ShouldBe([1, 2, 3]);
        told.Reads.Max(read => read.Place + read.Asked).ShouldBe(file.Length);
    }

    [Fact]
    public void Read_ADiskThatBringsFewerBytes_GoesOn()
    {
        Told told = new(CaptureFileOf("null", SmallEvents(3))) { AtMost = 7 };

        (List<long> numbers, Exception? error) = Read(told);

        error.ShouldBeNull();
        numbers.ShouldBe([1, 2, 3]);
    }

    /// <summary>The file has lost its last two bytes since it was opened.</summary>
    [Fact]
    public void Read_NoBytesBeforeTheFilesLength_IsAChange()
    {
        Told told = new(CaptureFileOf("null", SmallEvents(3)));
        told.File = told.File[..^2];

        (List<long> numbers, Exception? error) = Read(told);

        numbers.ShouldBe([1, 2]);
        error.ShouldBeOfType<IOException>().Message.ShouldBe(Changed);
    }

    /// <summary>The first read asks for more than the four bytes that are needed. That it brings none is no failure ahead.</summary>
    [Fact]
    public void Read_NoBytesFromAReadThatAlsoAsksAhead_IsAChange()
    {
        byte[] file = CaptureFileOf("null", SmallEvents(3));
        Told told = new([]) { Length = file.Length };

        Read(told).Error.ShouldBeOfType<IOException>().Message.ShouldBe(Changed);

        told.Reads.ShouldBe([(0, file.Length)]);
    }

    /// <summary>The blocks before the failure are read without the bytes behind it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Read_AFailureAhead_WaitsUntilItsBytesAreNeeded(bool isForWantOfARight)
    {
        byte[][] blocks = SmallEvents(3);
        byte[] file = CaptureFileOf("null", blocks);
        int third = file.Length - blocks[2].Length;
        Exception failure = isForWantOfARight ? new UnauthorizedAccessException() : new IOException(Told.Fails);
        Told told = new(file) { FailsFrom = third, Failure = failure };

        (List<long> numbers, Exception? error) = Read(told);

        numbers.ShouldBe([1, 2]);
        error.ShouldBeSameAs(failure);
        // The third block's bytes have not been asked for alone, so its first one is, and once.
        told.Reads.Where(read => read.Place == third).ShouldBe([(third, 1)]);
    }

    /// <summary>The first two bytes have arrived when a read fails. So the next one asks for the other two that are needed, at their place.</summary>
    [Fact]
    public void Read_AFailureAheadAfterAShortRead_AsksForTheRestAlone()
    {
        const int Few = 2;
        byte[] file = CaptureFileOf("null", SmallEvents(2));
        Told told = new(file) { AtMost = Few, FailsAt = 2 };

        (List<long> numbers, Exception? error) = Read(told);

        error.ShouldBeNull();
        numbers.ShouldBe([1, 2]);
        told.Reads[..3].ShouldBe([(0, file.Length), (Few, file.Length - Few), (Few, Magic.Length - Few)]);
    }

    /// <summary>
    /// CAP-36: a failed read is not tried again. Each one can take a disk seconds, and there can be many small blocks before the
    /// bad place. So after the first failure the loop asks for what it needs and for nothing ahead.
    /// </summary>
    [Fact]
    public void Read_AFailureAhead_IsNotMetAgainByTheBlocksBeforeIt()
    {
        byte[][] blocks = SmallEvents(6);
        byte[] file = CaptureFileOf("null", blocks);
        int bad = file.Length - blocks[5].Length;
        Told told = new(file) { FailsFrom = bad };

        (List<long> numbers, Exception? error) = Read(told);

        numbers.ShouldBe([1, 2, 3, 4, 5]);
        error.ShouldBeOfType<IOException>();
        // The first call fails, and so does the last one, for a byte that is needed. All between them bring what is needed.
        told.Reads[0].ShouldBe((0, file.Length));
        told.Reads[1].ShouldBe((0, Magic.Length));
        told.Reads[^1].ShouldBe((bad, 1));
        long place = 0;
        foreach ((long start, int asked) in told.Reads[1..^1])
        {
            start.ShouldBe(place);
            place += asked;
        }
        place.ShouldBe(bad);
    }

    /// <summary>CAP-36: "From then on, that loop reads nothing ahead", also if the disk works again.</summary>
    [Fact]
    public void Read_ADiskThatRecovers_IsNotAskedForAnythingAhead()
    {
        byte[][] blocks = SmallEvents(4);
        byte[] file = CaptureFileOf("null", blocks);
        Told told = new(file) { FailsFrom = file.Length - 1, Recovers = true };

        (List<long> numbers, Exception? error) = Read(told);

        error.ShouldBeNull();
        numbers.ShouldBe([1, 2, 3, 4]);
        told.Failures.ShouldBe(1);
        // A block's count, and its size in two bytes, each asked for alone. Then the rest of the block.
        List<(long Place, int Asked)> expected = [];
        long place = s_headerLength;
        foreach (byte[] block in blocks)
        {
            expected.AddRange([(place, 1), (place + 1, 1), (place + 2, 1), (place + 3, block.Length - 3)]);
            place += block.Length;
        }
        told.Reads.Where(read => read.Place >= s_headerLength).ShouldBe(expected);
    }

    /// <summary>A damaged block that is there in full counts, and not the failure behind it.</summary>
    [Fact]
    public void Read_AFaultBeforeTheFailure_IsTheError()
    {
        byte[][] blocks = SmallEvents(3);
        blocks[1][^1] ^= 1;
        byte[] file = CaptureFileOf("null", blocks);
        Told told = new(file) { FailsFrom = file.Length - blocks[2].Length };

        (List<long> numbers, Exception? error) = Read(told);

        numbers.ShouldBe([1]);
        error.ShouldBeOfType<CaptureFormatException>().Error.ShouldBe(CaptureError.BadSyncMarker);
    }

    /// <summary>CAP-35: a block whose count is wrong is never asked for, so a disk that fails there does not matter.</summary>
    [Fact]
    public void Read_ANegativeCountBeforeTheFailure_IsTheError()
    {
        const int CountAndSize = 3;
        byte[] bad = Block(-1, EventRecord(2, 5));
        byte[] file = CaptureFileOf("null", EventBlock(1), bad);
        Told told = new(file) { FailsFrom = file.Length - bad.Length + CountAndSize };

        (List<long> numbers, Exception? error) = Read(told);

        numbers.ShouldBe([1]);
        error.ShouldBeOfType<CaptureFormatException>().Error.ShouldBe(CaptureError.NegativeBlockCount);
    }

    /// <summary>The block ends with the file, so nothing is ahead of it.</summary>
    [Fact]
    public void Read_AFailureOfWhatIsNeeded_IsNotTriedAgain()
    {
        byte[] file = CaptureFileOf("null", EventBlock(1, 2 * ReadBytes));
        Told told = new(file) { FailsFrom = file.Length - 1 };

        (List<long> numbers, Exception? error) = Read(told);

        numbers.ShouldBeEmpty();
        error.ShouldBeOfType<IOException>().Message.ShouldBe(Told.Fails);
        told.Reads.ShouldBe([(0, ReadBytes), (ReadBytes, file.Length - ReadBytes)]);
        // It is no error about the file, so the length is not asked for again.
        told.Lengths.ShouldBe(1);
    }

    /// <summary>Any other exception is a mistake, and not a failure of the disk.</summary>
    [Fact]
    public void Read_AnExceptionThatIsNotTheDisks_ComesOutAtOnce()
    {
        InvalidOperationException mistake = new();
        Told told = new(CaptureFileOf("null", SmallEvents(1))) { FailsFrom = s_headerLength, Failure = mistake };

        Read(told).Error.ShouldBeSameAs(mistake);

        told.Reads.Count.ShouldBe(1);
    }

    private static byte[] DamagedInTheSecondBlock()
    {
        byte[][] blocks = SmallEvents(2);
        blocks[1][^1] ^= 1;
        return CaptureFileOf("null", blocks);
    }

    [Fact]
    public void Read_AFaultInAFileOfTheSameLength_IsReportedWithItsName()
    {
        Told told = new(DamagedInTheSecondBlock());

        (List<long> numbers, Exception? error) = Read(told);

        numbers.ShouldBe([1]);
        CaptureFormatException fault = error.ShouldBeOfType<CaptureFormatException>();
        fault.FileName.ShouldBe(Name);
        fault.LastSequenceNumber.ShouldBe(1);
        // Once as it was opened, and once for the fault.
        told.Lengths.ShouldBe(2);
    }

    /// <summary>The length is another one, or cannot be had, when the fault is found.</summary>
    [Theory]
    [InlineData(1, Changed)]
    [InlineData(-1, Changed)]
    [InlineData(null, Told.LengthFails)]
    public void Read_AFaultInAFileOfAnotherLength_IsAnIOError(int? more, string message)
    {
        Told told = new(DamagedInTheSecondBlock());
        using IEnumerator<EventHubsEvent> events = CaptureFile
            .ReadEventsFromFile(new ToldDisk(told), Name, CaptureLimits.Default)
            .GetEnumerator();
        events.MoveNext().ShouldBeTrue();
        told.Length += more;

        Should.Throw<IOException>(() => events.MoveNext()).Message.ShouldBe(message);

        events.MoveNext().ShouldBeFalse();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(-1)]
    public void Read_ADamagedHeader_IsAnIOErrorOnlyIfTheLengthHasChanged(int growth)
    {
        Told told = new("no header"u8.ToArray()) { Growth = growth };

        Exception? error = Read(told).Error;

        if (growth == 0)
        {
            error.ShouldBeOfType<CaptureFormatException>().FileName.ShouldBe(Name);
        }
        else
        {
            error.ShouldBeOfType<IOException>().Message.ShouldBe(Changed);
        }
    }

    [Fact]
    public void Read_NoFault_AsksForTheLengthOnce()
    {
        Told told = new(CaptureFileOf("null", SmallEvents(3)));

        Read(told).Error.ShouldBeNull();

        told.Lengths.ShouldBe(1);
    }

    /// <summary>CAP-35: the memory does not grow with the file.</summary>
    [Fact]
    public void BringBlock_ManyBlocks_LetsGoOfThoseThatHaveBeenPassed()
    {
        const int Body = 1000;
        const int Count = 4 * ReadBytes / Body;
        Told told = new(CaptureFileOf("null", [.. Enumerable.Range(1, Count).Select(n => EventBlock(n, Body))]));
        using DiskSource<ToldDisk> source = new(new ToldDisk(told), CaptureLimits.Default);
        CaptureHeader header = CaptureHeader.Read(source.BringHeader(), CaptureLimits.Default);
        CaptureBlocks blocks = new(header, CaptureLimits.Default, new CaptureInflater());
        int largest = 0;
        for (int number = 0; number < Count; number++)
        {
            CaptureWindow window = source.BringBlock(blocks);
            // The array counts, and not only what is in use of it.
            MemoryMarshal.TryGetArray(window.Bytes, out ArraySegment<byte> held).ShouldBeTrue();
            largest = Math.Max(largest, held.Array.ShouldNotBeNull().Length);
            blocks.TryRead(window, out CaptureBlock block).ShouldBeTrue();
            block.Data.SequenceEqual(EventRecord(number + 1, Body)).ShouldBeTrue($"{number}");
            blocks.Pass(block.After);
        }

        blocks.TryRead(source.BringBlock(blocks), out _).ShouldBeFalse();
        largest.ShouldBeLessThan(2 * ReadBytes);
    }

    /// <summary>Bringing the next block can take a while, so the memory of the last one's events is free before that.</summary>
    [Fact]
    public void ReadBlock_AsItReadsTheNextOne_HasLetGoOfTheLastEvents()
    {
        Told told = new(CaptureFileOf("null", EventBlock(1, 2 * ReadBytes), EventBlock(2, 2 * ReadBytes)));
        using LocalFileReader<ToldDisk> reader = new(new ToldDisk(told), Name, CaptureLimits.Default);
        reader.ReadBlock().ShouldBeTrue();
        WeakReference body = FirstBody(reader);
        List<bool> isThere = [];
        told.BeforeRead = () =>
        {
            GC.Collect();
            isThere.Add(body.IsAlive);
        };

        reader.ReadBlock().ShouldBeTrue();

        reader.Events.ShouldHaveSingleItem().SequenceNumber.ShouldBe(2);
        isThere.ShouldNotBeEmpty();
        isThere.ShouldAllBe(isAlive => !isAlive);
    }

    /// <summary>In a method of its own, so that nothing on the stack holds the event.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference FirstBody(LocalFileReader<ToldDisk> reader)
    {
        MemoryMarshal.TryGetArray(reader.Events[0].Body, out ArraySegment<byte> body).ShouldBeTrue();
        return new WeakReference(body.Array);
    }

    /// <summary>Whether the loop ends, throws or is left.</summary>
    [Theory]
    [InlineData(false, int.MaxValue)]
    [InlineData(true, int.MaxValue)]
    [InlineData(false, 1)]
    public void Read_HoweverTheLoopEnds_ClosesTheFile(bool isDamaged, int events)
    {
        Told told = new(isDamaged ? DamagedInTheSecondBlock() : CaptureFileOf("null", SmallEvents(2)));

        (List<long> numbers, Exception? error) = Read(
            CaptureFile.ReadEventsFromFile(new ToldDisk(told), Name, CaptureLimits.Default).Take(events)
        );

        numbers.ShouldBe(isDamaged || events == 1 ? [1] : [1, 2]);
        (error?.GetType()).ShouldBe(isDamaged ? typeof(CaptureFormatException) : null);
        (error is null).ShouldBe(!isDamaged);
        told.Opened.ShouldHaveSingleItem().IsClosed.ShouldBeTrue();
    }

    /// <summary>Not every caller disposes of the enumerator, so the last step closes the file by itself.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MoveNext_AtTheEndOrAnError_ClosesTheFile(bool isDamaged)
    {
        Told told = new(isDamaged ? DamagedInTheSecondBlock() : CaptureFileOf("null", SmallEvents(1)));
        using IEnumerator<EventHubsEvent> events = CaptureFile
            .ReadEventsFromFile(new ToldDisk(told), Name, CaptureLimits.Default)
            .GetEnumerator();
        events.MoveNext().ShouldBeTrue();
        told.Opened.ShouldHaveSingleItem().IsClosed.ShouldBeFalse();

        bool isThereMore = false;
        Exception? error = Record.Exception(() => isThereMore = events.MoveNext());

        isThereMore.ShouldBeFalse();
        (error?.GetType()).ShouldBe(isDamaged ? typeof(CaptureFormatException) : null);
        (error is null).ShouldBe(!isDamaged);
        told.Opened[0].IsClosed.ShouldBeTrue();
    }

    [Fact]
    public void Dispose_BeforeTheFirstStep_HasOpenedNothing()
    {
        Told told = new(CaptureFileOf("null", SmallEvents(1)));

        CaptureFile.ReadEventsFromFile(new ToldDisk(told), Name, CaptureLimits.Default).GetEnumerator().Dispose();

        told.Opened.ShouldBeEmpty();
    }

    /// <summary>The folder counts that is the current one at the time of the call. No other test runs beside this one.</summary>
    [Fact]
    public void ReadEventsFromFile_ARelativePath_IsMadeAbsoluteByTheCall()
    {
        string before = Environment.CurrentDirectory;
        DirectoryInfo folder = Directory.CreateTempSubdirectory("spruit-");
        try
        {
            File.WriteAllBytes(Path.Combine(folder.FullName, "events.avro"), CaptureFileOf("null", SmallEvents(3)));
            Environment.CurrentDirectory = folder.FullName;
            IEnumerable<EventHubsEvent> events = CaptureFile.ReadEventsFromFile("events.avro");
            Environment.CurrentDirectory = before;

            events.Count().ShouldBe(3);
        }
        finally
        {
            Environment.CurrentDirectory = before;
            folder.Delete(recursive: true);
        }
    }

    /// <summary>The path that the program gave is harmless, and the folder that is put before it is not.</summary>
    [Fact]
    public void ReadEventsFromFile_ARelativePathInAFolderWithASecret_HoldsNoSecret()
    {
        const string Secret = "5d0e7c41";
        string before = Environment.CurrentDirectory;
        DirectoryInfo folder = Directory.CreateTempSubdirectory("spruit-");
        try
        {
            string inside = folder.CreateSubdirectory($"files#sig={Secret}").FullName;
            Environment.CurrentDirectory = inside;
            IEnumerable<EventHubsEvent> events = CaptureFile.ReadEventsFromFile("events.avro");
            Environment.CurrentDirectory = before;

            Exception missing = Read(events).Error.ShouldBeOfType<FileNotFoundException>();
            File.WriteAllBytes(Path.Combine(inside, "events.avro"), []);
            Exception empty = Read(events).Error.ShouldBeOfType<CaptureFormatException>();

            missing.ToString().ShouldNotContain(Secret);
            empty.ToString().ShouldNotContain(Secret);
        }
        finally
        {
            Environment.CurrentDirectory = before;
            folder.Delete(recursive: true);
        }
    }

    /// <summary>The first step fails after the file has been opened, and there is nothing yet that the loop could close.</summary>
    [Fact]
    public void Read_AFailureInTheFirstStep_ClosesTheFile()
    {
        Told noHeader = new("no header"u8.ToArray());
        Told noLength = new([]) { Length = null };
        Told noBytes = new(CaptureFileOf("null", SmallEvents(1))) { FailsFrom = 0 };

        Read(noHeader).Error.ShouldBeOfType<CaptureFormatException>();
        Read(noLength).Error.ShouldBeOfType<IOException>();
        Read(noBytes).Error.ShouldBeOfType<IOException>();

        noHeader.Opened.ShouldHaveSingleItem().IsClosed.ShouldBeTrue();
        noLength.Opened.ShouldHaveSingleItem().IsClosed.ShouldBeTrue();
        noBytes.Opened.ShouldHaveSingleItem().IsClosed.ShouldBeTrue();
    }

    /// <summary>Once the buffer has grown, bringing a block allocates nothing.</summary>
    [Fact]
    public void BringBlock_OnceWarm_AllocatesNothing()
    {
        const int Rounds = 100;
        const int Body = 3000;
        byte[] block = EventBlock(1, Body);
        Told told = new(CaptureFileOf("null", [.. Enumerable.Repeat(block, Allocations.Groups * Rounds)]));
        using DiskSource<ToldDisk> source = new(new ToldDisk(told), CaptureLimits.Default);
        CaptureHeader header = CaptureHeader.Read(source.BringHeader(), CaptureLimits.Default);
        CaptureBlocks blocks = new(header, CaptureLimits.Default, new CaptureInflater());
        bool read = true;

        long allocated = Allocations.InRounds(Rounds, () =>
        {
            read &= blocks.TryRead(source.BringBlock(blocks), out CaptureBlock found);
            blocks.Pass(found.After);
        });

        read.ShouldBeTrue();
        told.Reads.Count.ShouldBeGreaterThan(Allocations.Groups);
        allocated.ShouldBe(0);
    }

    /// <summary>
    /// How the disk brings a file changes nothing, and a failure ends the read where its bytes are needed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>What this checks:</b> the events and the error are those of the same bytes in memory. If the disk fails from a place
    /// on, all events come out whose blocks end before that place, and the end is the disk's error if the decoder needs more.
    /// </para>
    /// <para>
    /// <b>Why random inputs matter:</b> the bytes that are kept are moved, added to and passed over at places that depend on the
    /// sizes of the blocks, of the reads and of what each read brings. A wrong byte shows only in some of them.
    /// </para>
    /// <para>
    /// <b>Parameters:</b> the codec; the size of the two bodies in each block; up to 2 bytes that are set to another value; the
    /// limit for one stored block, which is how far it reads ahead and is lower than some blocks are long; how much a read
    /// brings; and where the disk begins to fail, which it does in half of the cases.
    /// </para>
    /// </remarks>
    [Fact]
    public void Read_AnyFileAndDisk_GivesWhatMemoryGives()
    {
        Gen.Select(
                Gen.Bool,
                Gen.Int[0, 400].Array[0, 6],
                Gen.Select(Gen.Double[0, 1], Gen.Byte).Array[0, 2],
                Gen.Int[300, 1200],
                Gen.Select(Gen.Bool, Gen.Int[1, 600]),
                Gen.Select(Gen.Bool, Gen.Double[0, 1])
            )
            .Sample(
                (packed, bodies, changes, ahead, few, fails) =>
                {
                    byte[] input = CaptureFileOf(
                        packed ? "deflate" : "null",
                        [.. bodies.Select((body, index) => TwoEvents(packed, index, body))]
                    );
                    foreach ((double place, byte changed) in changes)
                    {
                        input[Math.Min((int)(place * input.Length), input.Length - 1)] = changed;
                    }
                    CaptureLimits limits = CaptureLimits.Default with { MaxBlockBytes = ahead };
                    long failsFrom = fails.Item1 ? (int)(fails.Item2 * input.Length) : long.MaxValue;
                    Told told = new(input) { AtMost = few.Item1 ? few.Item2 : int.MaxValue, FailsFrom = failsFrom };

                    (List<string> given, Exception? end) = Loop.Run(
                        CaptureFile.ReadEventsFromFile(new ToldDisk(told), Name, limits),
                        Loop.AllOf
                    );

                    (List<string> expected, bool itFails) = Due(input, limits, failsFrom);
                    given.ShouldBe(expected);
                    (end is IOException { Message: Told.Fails }).ShouldBe(itFails, $"{end}");
                    if (!itFails)
                    {
                        (List<string> events, Exception? error) = Loop.Run(
                            CaptureFile.ReadEvents(input, limits),
                            Loop.AllOf
                        );
                        given.ShouldBe(events);
                        Written(end).ShouldBe(Written(error));
                    }
                },
                iter: 5000
            );
    }

    /// <summary>
    /// What has to come from a disk that fails from a place on: the events, and whether the failure ends the read. The source
    /// has no part in it. The decoder is asked, with the whole file at hand, how far it would have to see.
    /// </summary>
    private static (List<string> Events, bool ItFails) Due(byte[] input, CaptureLimits limits, long failsFrom)
    {
        List<string> found = [];
        CaptureWindow whole = CaptureWindow.Whole(input);
        long end = 0;
        CaptureWindow There() => new(input.AsMemory(0, (int)end), 0, input.Length);
        CaptureHeaderNeeds needs = new(limits);
        while (needs.Next(There()) is long next)
        {
            if (next > failsFrom)
            {
                return (found, true);
            }
            end = next;
        }
        try
        {
            CaptureFileReader reader = new(input, limits, new ReadState());
            CaptureBlocks blocks = new(CaptureHeader.Read(whole, limits), limits, new CaptureInflater());
            while (true)
            {
                while (blocks.Needs(There()) is long next)
                {
                    if (next > failsFrom)
                    {
                        return (found, true);
                    }
                    end = next;
                }
                if (!blocks.TryRead(whole, out CaptureBlock block))
                {
                    return (found, false);
                }
                blocks.Pass(block.After);
                reader.ReadBlock().ShouldBeTrue();
                found.AddRange(reader.Events.Select(Loop.AllOf));
                reader.ThrowIfAtFault();
            }
        }
        catch (CaptureFormatException)
        {
            return (found, false);
        }
    }

    private static byte[] TwoEvents(bool packed, int index, int body)
    {
        byte[] records = [.. EventRecord((2 * index) + 1, body), .. EventRecord((2 * index) + 2, body)];
        return Block(2, packed ? Deflate(records) : records);
    }

    /// <summary>All that an error says but the file's name, which the bytes in memory do not have.</summary>
    private static string Written(Exception? error) =>
        error is null
            ? "no error"
            : Pieces
                .Written(error.ShouldBeOfType<CaptureFormatException>())
                .Replace($"{Name}: ", "", StringComparison.Ordinal);
}
