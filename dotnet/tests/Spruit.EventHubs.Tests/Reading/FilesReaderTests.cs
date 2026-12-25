using System.Runtime.CompilerServices;
using Shouldly;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Reading;
using Xunit;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>What the partition cases cannot show: other limits, a lack of memory, and what a read allocates.</summary>
[Collection(MeasuringTests.Name)]
public sealed class FilesReaderTests
{
    private const string SearchCase = "no-new-start-at-a-damaged-file";

    private static readonly byte[] s_noFile = "no Capture file"u8.ToArray();

    /// <summary>Files with one event in a block can be read, and those with two cannot.</summary>
    private static readonly CaptureLimits s_oneRecord = CaptureLimits.Default with { MaxBlockRecords = 1 };

    /// <summary>The number 1 alone.</summary>
    private static readonly byte[] s_one = FileOfCase(SearchCase, "1.avro");

    /// <summary>The numbers 4 and 5 in one block.</summary>
    private static readonly byte[] s_two = FileOfCase("larger-step", "2.avro");

    /// <summary>The number 9 alone.</summary>
    private static readonly byte[] s_nine = FileOfCase(SearchCase, "4.avro");

    private static byte[] FileOfCase(string name, string file) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "testdata", "partition", name, "blobs", file));

    /// <summary>The number 1, and in the same block the number 2, whose event cannot be used.</summary>
    private static readonly byte[] s_goodThenBad = File.ReadAllBytes(
        Path.Combine(AppContext.BaseDirectory, "testdata/stream/bad-event-before-a-damaged-block/blobs/events.avro")
    );

    private static ListedFile[] Listed(params ReadOnlyMemory<byte>[] files) =>
        [.. files.Select((bytes, index) => new ListedFile($"namespace/hub/0/{index:D2}.avro", bytes))];

    /// <summary>Reads to the end of the list.</summary>
    private static void ReadAll(FilesReader reader)
    {
        while (reader.Read() is not FilesItem.End) { }
    }

    private static CaptureFormatException ErrorOf(CaptureLimits limits, params ReadOnlyMemory<byte>[] files) =>
        Should.Throw<CaptureFormatException>(() => ReadAll(new FilesReader(Listed(files), limits)));

    /// <summary>Somebody has to act, and the program is not told how to leave the file out (ITEM-22).</summary>
    [Fact]
    public void Read_AFileOverALimit_NamesNoStartBehindIt()
    {
        CaptureFormatException error = ErrorOf(s_oneRecord, s_one, s_two, s_nine);

        error.Limit.ShouldBe(CaptureLimitName.BlockRecords);
        error.NewStart.ShouldBeNull();
        error.FileName.ShouldBe("namespace/hub/0/01.avro");
        error.LastSequenceNumber.ShouldBe(1);
        // The same list has one if the file between cannot be used.
        ErrorOf(s_oneRecord, s_one, s_noFile, s_nine).NewStart.ShouldBe(9);
    }

    [Fact]
    public void Read_AFileOverALimitBehindABadOne_EndsTheSearch()
    {
        ErrorOf(s_oneRecord, s_one, s_noFile, s_two, s_nine).NewStart.ShouldBeNull();
        ErrorOf(CaptureLimits.Default, s_one, s_noFile, s_two, s_nine).NewStart.ShouldBe(4);
    }

    /// <summary>A new read there would give the event again that the program has had.</summary>
    [Fact]
    public void Read_TheNumberOfTheLastEventBehindABadFile_IsNoNewStart()
    {
        CaptureFormatException error = ErrorOf(CaptureLimits.Default, s_one, s_noFile, s_one);

        error.LastSequenceNumber.ShouldBe(1);
        error.NewStart.ShouldBeNull();
    }

    [Fact]
    public void Read_AGoodEventBeforeABadOneInABlock_ComesBeforeTheError()
    {
        FilesReader reader = new(Listed(s_goodThenBad, s_nine), CaptureLimits.Default);

        reader.Read().ShouldBe(FilesItem.Events);
        reader.Events.ShouldHaveSingleItem().SequenceNumber.ShouldBe(1);
        CaptureFormatException error = Should.Throw<CaptureFormatException>(() => reader.Read());

        error.Error.ShouldBe(CaptureError.OffsetUnusable);
        error.SequenceNumber.ShouldBe(2);
        error.LastSequenceNumber.ShouldBe(1);
        error.NewStart.ShouldBe(9);
    }

    /// <summary>A new read that starts there gives that event, and only then ends with an error of its own.</summary>
    [Fact]
    public void Read_ABadEventBehindTheFirstOfTheNextFile_LeavesTheNewStart() =>
        ErrorOf(CaptureLimits.Default, s_noFile, s_goodThenBad).NewStart.ShouldBe(1);

    [Fact]
    public void Read_AGapAndGoodEventsBeforeAFault_ComeOneByOne()
    {
        FilesReader reader = new(
            Listed(s_one, FileOfCase("new-start-before-a-later-bad-event", "3.avro"), s_nine),
            CaptureLimits.Default
        );

        reader.Read().ShouldBe(FilesItem.Events);
        reader.Events.ShouldHaveSingleItem().SequenceNumber.ShouldBe(1);
        reader.Read().ShouldBe(FilesItem.Gap);
        reader.Gap.LastKnown.SequenceNumber.ShouldBe(1);
        reader.Gap.NextFound.ShouldNotBeNull().SequenceNumber.ShouldBe(5);
        reader.Read().ShouldBe(FilesItem.Events);
        reader.Events.ShouldHaveSingleItem().SequenceNumber.ShouldBe(5);
        CaptureFormatException error = Should.Throw<CaptureFormatException>(() => reader.Read());

        error.Error.ShouldBe(CaptureError.OffsetUnusable);
        error.FileName.ShouldBe("namespace/hub/0/01.avro");
        (error.SequenceNumber, error.Record).ShouldBe((6, 1));
        (error.LastSequenceNumber, error.NewStart).ShouldBe((5, 9));
        reader.Read().ShouldBe(FilesItem.End);
    }

    /// <summary>No number comes after the greatest, so there is no gap before the error.</summary>
    [Fact]
    public void Read_AnyNumberAfterTheGreatest_IsAnErrorAlone()
    {
        byte[] greatest = FileOfCase("greatest-number-then-least", "1.avro");
        FilesReader reader = new(Listed(greatest, s_one), CaptureLimits.Default);
        reader.Read().ShouldBe(FilesItem.Events);

        CaptureFormatException error = Should.Throw<CaptureFormatException>(() => reader.Read());

        error.Error.ShouldBe(CaptureError.SequenceNumberNotRising);
        error.LastSequenceNumber.ShouldBe(long.MaxValue);
    }

    /// <summary>The second file is decoded in full, so its fault is the number and not the limit.</summary>
    [Fact]
    public void Read_ALimitOnAFile_StartsAnewWithTheNextOne()
    {
        byte[] deflated = FileOfCase("file-with-another-header", "2.avro");
        CaptureLimits justEnough = Enumerable
            .Range(1, 10_000)
            .Select(bytes => CaptureLimits.Default with { MaxDecompressedFileBytes = bytes })
            .First(limits => Record.Exception(() => ReadAll(new FilesReader(Listed(deflated), limits))) is null);

        CaptureLimits oneLess = justEnough with { MaxDecompressedFileBytes = justEnough.MaxDecompressedFileBytes - 1 };
        ErrorOf(oneLess, deflated).Limit.ShouldBe(CaptureLimitName.DecompressedFileBytes);

        CaptureFormatException error = ErrorOf(justEnough, deflated, deflated);

        error.Error.ShouldBe(CaptureError.SequenceNumberNotRising);
    }

    /// <summary>The file behind the bad one has an empty block first, and then one with the number 3.</summary>
    [Fact]
    public void Read_AnEmptyBlockFirstBehindABadFile_IsPassedOverInTheSearch()
    {
        byte[] emptyBlockFirst = FileOfCase("empty-blocks-at-the-step", "2.avro");

        ErrorOf(CaptureLimits.Default, s_one, s_noFile, emptyBlockFirst, s_nine).NewStart.ShouldBe(3);
    }

    [Fact]
    public void Read_ADamagedBlockBehindABadFile_EndsTheSearch()
    {
        byte[] damaged = FileOfCase("damage-right-after-the-step", "2.avro");

        ErrorOf(CaptureLimits.Default, s_one, s_noFile, damaged, s_nine).NewStart.ShouldBeNull();
    }

    [Fact]
    public void Read_AFileAddedAfterTheEnd_IsNotRead()
    {
        List<ListedFile> files = [.. Listed(s_one)];
        FilesReader reader = new(files, CaptureLimits.Default);
        reader.Read().ShouldBe(FilesItem.Events);
        reader.Read().ShouldBe(FilesItem.End);

        files.Add(new ListedFile("namespace/hub/0/01.avro", s_nine));

        reader.Read().ShouldBe(FilesItem.End);
    }

    /// <summary>No array can be that long, so the runtime itself throws the exception, at once.</summary>
    private static void RunOutOfMemory() => GC.KeepAlive(new byte[int.MaxValue]);

    [Fact]
    public void Read_ALackOfMemory_EndsTheRead()
    {
        using CaptureFileTests.WatchedMemory<byte> lack = new(s_nine, RunOutOfMemory);
        FilesReader reader = new(Listed(s_one, lack.Memory, s_nine), CaptureLimits.Default);
        reader.Read().ShouldBe(FilesItem.Events);

        Should.Throw<OutOfMemoryException>(() => reader.Read());

        reader.Read().ShouldBe(FilesItem.End);
    }

    /// <summary>The error is still that of the file that the read needed.</summary>
    [Fact]
    public void Read_ALackOfMemoryBehindABadFile_EndsTheSearchAlone()
    {
        using CaptureFileTests.WatchedMemory<byte> lack = new(s_nine, RunOutOfMemory);

        CaptureFormatException error = ErrorOf(CaptureLimits.Default, s_one, s_noFile, lack.Memory, s_nine);

        error.Error.ShouldBe(CaptureError.BadMagic);
        error.NewStart.ShouldBeNull();
    }

    /// <summary>A block that failed can have taken much memory, and the search can go through many files.</summary>
    [Fact]
    public void Read_TheSearchBehindABadFile_StartsWithoutTheMemoryOfTheRead()
    {
        FilesReader? reader = null;
        int? room = null;
        using CaptureFileTests.WatchedMemory<byte> behind = new(s_nine, () =>
            room ??= reader.ShouldNotBeNull().Events.EnsureCapacity(0)
        );
        reader = new FilesReader(Listed(s_one, s_noFile, behind.Memory), CaptureLimits.Default);
        reader.Read().ShouldBe(FilesItem.Events);
        reader.Events.EnsureCapacity(0).ShouldBeGreaterThan(0);

        Should.Throw<CaptureFormatException>(() => reader.Read()).NewStart.ShouldBe(9);

        room.ShouldBe(0);
    }

    /// <summary>The good events before a fault do not wait for the search behind the file.</summary>
    [Fact]
    public void Read_EventsBeforeAFault_ComeBeforeAnyFileBehindIsLookedAt()
    {
        int asked = 0;
        using CaptureFileTests.WatchedMemory<byte> behind = new(s_nine, () => asked++);
        FilesReader reader = new(Listed(s_goodThenBad, behind.Memory), CaptureLimits.Default);

        reader.Read().ShouldBe(FilesItem.Events);
        asked.ShouldBe(0);

        Should.Throw<CaptureFormatException>(() => reader.Read()).NewStart.ShouldBe(9);
        asked.ShouldBeGreaterThan(0);
    }

    /// <summary>
    /// What a new file adds to the cost of its events is the same for a small and for a large block: the memory for a block's
    /// events goes on from file to file.
    /// With new memory for each file, the large arrays would make the runtime collect all generations again and again.
    /// </summary>
    [Fact]
    public void Read_ANewFileOnceWarm_AddsTheSameForABlockOf1AndOf500()
    {
        CostOfANewFile(events: 500).ShouldBe(CostOfANewFile(events: 1));
    }

    /// <summary>What one block in each file allocates, less what the same blocks in one file do.</summary>
    private static long CostOfANewFile(int events)
    {
        ReadOnlyMemory<byte>[] files =
        [
            .. Enumerable
                .Range(0, Allocations.Groups)
                .Select(index => new ReadOnlyMemory<byte>(CaptureFileTests.FileFrom(1 + (index * events), events))),
        ];
        FilesReader many = new(Listed(files), CaptureLimits.Default);
        byte[] blocks = CaptureFileTests.FileOfBlocks([.. Enumerable.Repeat(events, Allocations.Groups)]);
        FilesReader one = new(Listed(blocks), CaptureLimits.Default);
        bool more = true;

        long inFiles = Allocations.InRounds(1, () => more &= many.Read() is FilesItem.Events);
        long inOneFile = Allocations.InRounds(1, () => more &= one.Read() is FilesItem.Events);

        more.ShouldBeTrue();
        return inFiles - inOneFile;
    }

    /// <summary>Once it is warm, going from block to block costs what decoding the blocks costs, and nothing else.</summary>
    [Fact]
    public void Read_OnceWarm_AllocatesNoMoreThanTheBlocks()
    {
        const int Rounds = 10;
        byte[] file = CaptureFileTests.FileOfBlocks([.. Enumerable.Repeat(1, Rounds * Allocations.Groups)]);
        CaptureFileReader blocks = new(file, CaptureLimits.Default, new ReadState());
        FilesReader reader = new(Listed(file), CaptureLimits.Default);
        bool more = true;

        long byBlock = Allocations.InRounds(Rounds, () => more &= blocks.ReadBlock());
        long allocated = Allocations.InRounds(Rounds, () => more &= reader.Read() is FilesItem.Events);

        more.ShouldBeTrue();
        allocated.ShouldBe(byBlock);
    }

    /// <summary>Not inlined, so that nothing here is still on the caller's stack when it collects.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference FirstEvent(FilesReader reader)
    {
        reader.Read().ShouldBe(FilesItem.Events);
        return new WeakReference(reader.Events[0]);
    }

    /// <summary>
    /// A program can keep the reader after the read has ended. In the second case, the search behind the bad file has decoded an
    /// event that the program never gets; in the last one, memory runs out.
    /// </summary>
    [Theory]
    [InlineData("end")]
    [InlineData("search")]
    [InlineData("memory")]
    public void Read_AfterTheReadHasEnded_HoldsNoEvents(string how)
    {
        using CaptureFileTests.WatchedMemory<byte> lack = new(s_nine, RunOutOfMemory);
        ReadOnlyMemory<byte>[] files = how switch
        {
            "end" => [s_one],
            "search" => [s_one, s_noFile, s_nine],
            _ => [s_one, lack.Memory],
        };
        FilesReader reader = new(Listed(files), CaptureLimits.Default);
        WeakReference first = FirstEvent(reader);

        Exception? error = Record.Exception(() => reader.Read().ShouldBe(FilesItem.End));

        (error?.GetType()).ShouldBe(
            how switch
            {
                "end" => null,
                "search" => typeof(CaptureFormatException),
                _ => typeof(OutOfMemoryException),
            }
        );
        GC.Collect();
        first.IsAlive.ShouldBeFalse();
        reader.Events.ShouldBeEmpty();
        reader.Events.EnsureCapacity(0).ShouldBe(0);
    }
}
