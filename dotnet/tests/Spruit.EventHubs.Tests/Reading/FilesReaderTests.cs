using System.Runtime.CompilerServices;
using Shouldly;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Events;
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
        while (reader.Read() is not PartitionItem.End) { }
    }

    private static CaptureFormatException ErrorOf(CaptureLimits limits, params ReadOnlyMemory<byte>[] files) =>
        Should.Throw<CaptureFormatException>(() =>
            ReadAll(new FilesReader(Listed(files), new Start.Earliest(), limits))
        );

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
        FilesReader reader = new(Listed(s_goodThenBad, s_nine), new Start.Earliest(), CaptureLimits.Default);

        reader.Read().ShouldBe(PartitionItem.Events);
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
            new Start.Earliest(),
            CaptureLimits.Default
        );

        reader.Read().ShouldBe(PartitionItem.Events);
        reader.Events.ShouldHaveSingleItem().SequenceNumber.ShouldBe(1);
        reader.Read().ShouldBe(PartitionItem.Gap);
        reader.Gap.LastKnown.ShouldNotBeNull().SequenceNumber.ShouldBe(1);
        reader.Gap.NextFound.ShouldNotBeNull().SequenceNumber.ShouldBe(5);
        reader.Read().ShouldBe(PartitionItem.Events);
        reader.Events.ShouldHaveSingleItem().SequenceNumber.ShouldBe(5);
        CaptureFormatException error = Should.Throw<CaptureFormatException>(() => reader.Read());

        error.Error.ShouldBe(CaptureError.OffsetUnusable);
        error.FileName.ShouldBe("namespace/hub/0/01.avro");
        (error.SequenceNumber, error.Record).ShouldBe((6, 1));
        (error.LastSequenceNumber, error.NewStart).ShouldBe((5, 9));
        reader.Read().ShouldBe(PartitionItem.End);
    }

    /// <summary>No number comes after the greatest, so there is no gap before the error.</summary>
    [Fact]
    public void Read_AnyNumberAfterTheGreatest_IsAnErrorAlone()
    {
        byte[] greatest = FileOfCase("greatest-number-then-least", "1.avro");
        FilesReader reader = new(Listed(greatest, s_one), new Start.Earliest(), CaptureLimits.Default);
        reader.Read().ShouldBe(PartitionItem.Events);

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
            .First(limits =>
                Record.Exception(() => ReadAll(new FilesReader(Listed(deflated), new Start.Earliest(), limits))) is null
            );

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
        FilesReader reader = new(files, new Start.Earliest(), CaptureLimits.Default);
        reader.Read().ShouldBe(PartitionItem.Events);
        reader.Read().ShouldBe(PartitionItem.End);

        files.Add(new ListedFile("namespace/hub/0/01.avro", s_nine));

        reader.Read().ShouldBe(PartitionItem.End);
    }

    /// <summary>No array can be that long, so the runtime itself throws the exception, at once.</summary>
    private static void RunOutOfMemory() => GC.KeepAlive(new byte[int.MaxValue]);

    [Fact]
    public void Read_ALackOfMemory_EndsTheRead()
    {
        using CaptureFileTests.WatchedMemory<byte> lack = new(s_nine, RunOutOfMemory);
        FilesReader reader = new(Listed(s_one, lack.Memory, s_nine), new Start.Earliest(), CaptureLimits.Default);
        reader.Read().ShouldBe(PartitionItem.Events);

        Should.Throw<OutOfMemoryException>(() => reader.Read());

        reader.Read().ShouldBe(PartitionItem.End);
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
        reader = new FilesReader(Listed(s_one, s_noFile, behind.Memory), new Start.Earliest(), CaptureLimits.Default);
        reader.Read().ShouldBe(PartitionItem.Events);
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
        FilesReader reader = new(Listed(s_goodThenBad, behind.Memory), new Start.Earliest(), CaptureLimits.Default);

        reader.Read().ShouldBe(PartitionItem.Events);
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
        FilesReader many = new(Listed(files), new Start.Earliest(), CaptureLimits.Default);
        byte[] blocks = CaptureFileTests.FileOfBlocks([.. Enumerable.Repeat(events, Allocations.Groups)]);
        FilesReader one = new(Listed(blocks), new Start.Earliest(), CaptureLimits.Default);
        bool more = true;

        long inFiles = Allocations.InRounds(1, () => more &= many.Read() is PartitionItem.Events);
        long inOneFile = Allocations.InRounds(1, () => more &= one.Read() is PartitionItem.Events);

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
        FilesReader reader = new(Listed(file), new Start.Earliest(), CaptureLimits.Default);
        bool more = true;

        long byBlock = Allocations.InRounds(Rounds, () => more &= blocks.ReadBlock());
        long allocated = Allocations.InRounds(Rounds, () => more &= reader.Read() is PartitionItem.Events);

        more.ShouldBeTrue();
        allocated.ShouldBe(byBlock);
    }

    /// <summary>Not inlined, so that nothing here is still on the caller's stack when it collects.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference FirstEvent(FilesReader reader)
    {
        reader.Read().ShouldBe(PartitionItem.Events);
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
        FilesReader reader = new(Listed(files), new Start.Earliest(), CaptureLimits.Default);
        WeakReference first = FirstEvent(reader);

        Exception? error = Record.Exception(() => reader.Read().ShouldBe(PartitionItem.End));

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

    /// <summary>What a read gave: the numbers of its events, the gaps, and what ended it.</summary>
    private sealed record Seen(
        List<long> Numbers,
        List<Gap> Gaps,
        CaptureFormatException? Error,
        FilesFailure? Failure
    );

    private static Seen ReadFrom(Start start, CaptureLimits limits, params ListedFile[] files)
    {
        (List<long> numbers, List<Gap> gaps) = ([], []);
        FilesReader reader = new(files, start, limits);
        try
        {
            PartitionItem item;
            while ((item = reader.Read()) is PartitionItem.Events or PartitionItem.Gap)
            {
                if (item is PartitionItem.Gap)
                {
                    gaps.Add(reader.Gap);
                }
                else
                {
                    numbers.AddRange(reader.Events.Select(found => found.SequenceNumber));
                }
            }
            item.ShouldBe(reader.Failure is null ? PartitionItem.End : PartitionItem.Failed);
        }
        catch (CaptureFormatException error)
        {
            return new Seen(numbers, gaps, error, null);
        }
        return new Seen(numbers, gaps, null, reader.Failure);
    }

    private static readonly string s_thirdName = "namespace/hub/0/02.avro";

    /// <summary>
    /// A sound file over a limit is never passed over at the newest event: another limit would show what it holds. It decides
    /// before a file that can be passed over, though that one is behind it.
    /// </summary>
    [Fact]
    public void Read_AFileOverALimitAtTheNewestEvent_EndsTheRead()
    {
        ListedFile[] files = [.. Listed(s_one, s_two), new ListedFile(s_thirdName, Unavailable.InArchiveTier)];

        CaptureFormatException error = ReadFrom(new Start.Newest(), s_oneRecord, files).Error.ShouldNotBeNull();
        error.Limit.ShouldBe(CaptureLimitName.BlockRecords);
        error.FileName.ShouldBe("namespace/hub/0/01.avro");

        // With the usual limits, the archived file alone counts, and it can be passed over.
        Seen passed = ReadFrom(new Start.Newest(), CaptureLimits.Default, files);
        (passed.Error, passed.Failure).ShouldBe((null, null));
        passed.Gaps.ShouldHaveSingleItem().Reason.ShouldBe(GapReason.FileUnreadable);
    }

    [Fact]
    public void Read_AGoneFileBehindOneOverALimitAtTheNewestEvent_Decides()
    {
        ListedFile[] files = [.. Listed(s_one, s_two), new ListedFile(s_thirdName, Unavailable.Gone)];

        FilesFailure failure = ReadFrom(new Start.Newest(), s_oneRecord, files).Failure.ShouldNotBeNull();

        failure.Why.ShouldBe(Unavailable.Gone);
        failure.FileName.ShouldBe(s_thirdName);
    }

    /// <summary>The files of a group are taken in the order of the list, though the search goes backwards.</summary>
    [Fact]
    public void Read_TwoFilesOverALimitAtTheNewestEvent_GivesTheErrorOfTheFirst()
    {
        CaptureFormatException? error = ReadFrom(new Start.Newest(), s_oneRecord, Listed(s_two, s_two)).Error;

        error.ShouldNotBeNull().FileName.ShouldBe("namespace/hub/0/00.avro");
    }

    /// <summary>Such a file can be sound, and hold events that this reader cannot see.</summary>
    [Fact]
    public void Read_AnotherSchemaOrCodecAtTheNewestEvent_EndsTheRead()
    {
        byte[] schema = File.ReadAllBytes(
            Path.Combine(AppContext.BaseDirectory, "testdata/capture/departures/schema-field-renamed.avro")
        );
        byte[] codec = FileOfCase("resume-not-past-a-file-with-another-codec", "1.avro");

        CaptureError? ErrorBehindOne(byte[] file) =>
            ReadFrom(new Start.Newest(), CaptureLimits.Default, Listed(s_one, file)).Error?.Error;

        ErrorBehindOne(schema).ShouldBe(CaptureError.UnexpectedSchema);
        ErrorBehindOne(codec).ShouldBe(CaptureError.UnsupportedCodec);
    }

    /// <summary>The search for a number meets the limit only in a file that can hold it.</summary>
    [Fact]
    public void Read_AFileOverALimitAtANumber_EndsTheReadUnlessItIsRuledOut()
    {
        ListedFile[] files = Listed(s_one, s_two, s_nine);

        ReadFrom(new Start.AtNumber(2), s_oneRecord, files).Error.ShouldNotBeNull().Limit.ShouldNotBeNull();

        Seen seen = ReadFrom(new Start.AtNumber(9), s_oneRecord, files);
        seen.Error.ShouldBeNull();
        seen.Numbers.ShouldBe([9]);
    }

    /// <summary>
    /// The event with the offset has not been given, so it says nothing of where a new read can start, and the error does not
    /// name it.
    /// </summary>
    [Fact]
    public void Read_ABadFileBehindTheEventOfAnOffset_DoesNotCountThatEventAsGiven()
    {
        FilesReader reader = new(Listed(s_one), new Start.Earliest(), CaptureLimits.Default);
        reader.Read().ShouldBe(PartitionItem.Events);
        string offset = reader.Events.ShouldHaveSingleItem().Offset;

        Seen seen = ReadFrom(new Start.AfterOffset(offset), CaptureLimits.Default, Listed(s_one, s_noFile, s_one));

        seen.Numbers.ShouldBeEmpty();
        CaptureFormatException error = seen.Error.ShouldNotBeNull();
        error.LastSequenceNumber.ShouldBeNull();
        error.NewStart.ShouldBe(1);
    }

    /// <summary>The numbers 1 and 2 in a block, and 2 and 3 in the next. Each event has a hundred times its number as offset.</summary>
    private static readonly byte[] s_twice = File.ReadAllBytes(
        Path.Combine(AppContext.BaseDirectory, "testdata/stream/sequence-number-twice/blobs/events.avro")
    );

    [Fact]
    public void Read_TheSameNumberAgainBeforeTheStart_EndsTheRead()
    {
        Seen seen = ReadFrom(new Start.AtNumber(3), CaptureLimits.Default, Listed(s_twice));

        seen.Numbers.ShouldBeEmpty();
        CaptureFormatException error = seen.Error.ShouldNotBeNull();
        error.Error.ShouldBe(CaptureError.SequenceNumberNotRising);
        (error.SequenceNumber, error.Record).ShouldBe((2, 0));
    }

    /// <summary>The first 2 was not given, and yet the second one has to be greater.</summary>
    [Fact]
    public void Read_TheEventBehindAnOffset_IsComparedWithTheOneThatHasIt()
    {
        Seen seen = ReadFrom(new Start.AfterOffset("200"), CaptureLimits.Default, Listed(s_twice));

        seen.Numbers.ShouldBeEmpty();
        CaptureFormatException error = seen.Error.ShouldNotBeNull();
        error.Error.ShouldBe(CaptureError.SequenceNumberNotRising);
        (error.SequenceNumber, error.LastSequenceNumber).ShouldBe((2, null));
    }

    [Fact]
    public void Read_AnOffsetThatAnotherOneBeginsWith_IsNotFound()
    {
        ListedFile[] files = Listed(FileOfCase("holes-inside-the-files", "1.avro"));

        ReadFrom(new Start.AtOffset("300"), CaptureLimits.Default, files).Numbers.ShouldBe([3]);
        FilesFailure failure = ReadFrom(new Start.AtOffset("30"), CaptureLimits.Default, files)
            .Failure.ShouldNotBeNull();
        failure.Why.ShouldBeNull();
        failure.UnreadFiles.ShouldBeEmpty();
    }

    /// <summary>The file has the number 4 in a block and 6 in the next.</summary>
    [Fact]
    public void Read_AHoleBehindTheStartInTheSameFile_IsNoGap()
    {
        ListedFile[] files = Listed(FileOfCase("holes-inside-the-files", "2.avro"));

        Seen seen = ReadFrom(new Start.AtNumber(4), CaptureLimits.Default, files);

        seen.Numbers.ShouldBe([4, 6]);
        seen.Gaps.ShouldBeEmpty();
    }

    [Fact]
    public void Read_AnEmptyList_HasNoOffsetAndEndsAtOnceForEveryOtherStart()
    {
        Start[] starts =
        [
            new Start.Earliest(),
            new Start.Newest(),
            new Start.AtNumber(1),
            new Start.AtTime(DateTimeOffset.UnixEpoch),
        ];
        foreach (Start start in starts)
        {
            new FilesReader([], start, CaptureLimits.Default).Read().ShouldBe(PartitionItem.End);
        }

        new FilesReader([], new Start.AtOffset("1"), CaptureLimits.Default).Read().ShouldBe(PartitionItem.Failed);
    }

    [Fact]
    public void Read_ANameThatCanHoldASecret_IsInNoFailure()
    {
        ListedFile gone = new("https://example.com:secret/00.avro?sig=secret", Unavailable.Gone);
        foreach (Start start in new Start[] { new Start.Earliest(), new Start.AtOffset("1") })
        {
            FilesFailure failure = ReadFrom(start, CaptureLimits.Default, gone).Failure.ShouldNotBeNull();

            string text = $"{failure.FileName} {failure.ShownName} {string.Join(' ', failure.UnreadFiles)}";
            text.ShouldNotContain("secret");
        }
    }

    /// <summary>The file that could not be read for lack of memory could be the one that rules out the others.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Read_ALackOfMemoryInASearch_EndsTheRead(int kind)
    {
        using CaptureFileTests.WatchedMemory<byte> lack = new(s_nine, RunOutOfMemory);
        Start start = kind switch
        {
            0 => new Start.AtNumber(1),
            1 => new Start.Newest(),
            _ => new Start.AtOffset("none"),
        };
        FilesReader reader = new(Listed(s_one, lack.Memory), start, CaptureLimits.Default);

        Should.Throw<OutOfMemoryException>(() => reader.Read());

        reader.Read().ShouldBe(PartitionItem.End);
    }

    /// <summary>What a search looks at is let go of, and so is the file.</summary>
    [Fact]
    public void Read_FromTheNewestEvent_HoldsNoEventAtTheEnd()
    {
        FilesReader reader = new(Listed(s_two), new Start.Newest(), CaptureLimits.Default);

        reader.Read().ShouldBe(PartitionItem.End);

        reader.Events.ShouldBeEmpty();
    }

    /// <summary>
    /// The number 2 has no offset, which does not count before the start. So the read ends at the damaged block behind it.
    /// </summary>
    [Fact]
    public void Read_ABadEventBeforeTheStart_DoesNotHideTheDamageBehindIt()
    {
        CaptureFormatException? error = ReadFrom(
            new Start.AtNumber(3),
            CaptureLimits.Default,
            Listed(s_goodThenBad)
        ).Error;

        error.ShouldNotBeNull().Error.ShouldBe(CaptureError.BadSyncMarker);
    }

    /// <summary>The file has an empty block first, and then one with the number 3. It rules out the bad one before it.</summary>
    [Fact]
    public void Read_AnEmptyFirstBlock_DoesNotHideTheNumberThatAFileBeginsWith()
    {
        ListedFile[] files = Listed(s_noFile, FileOfCase("empty-blocks-at-the-step", "2.avro"));

        Seen seen = ReadFrom(new Start.AtNumber(3), CaptureLimits.Default, files);

        seen.Error.ShouldBeNull();
        seen.Numbers[0].ShouldBe(3);
    }

    /// <summary>A checkpoint after the event with this number, as <see cref="CaptureFileTests.FileOfNumbers"/> writes it.</summary>
    private static Start.Resume After(long number, bool pastUnreadable = false)
    {
        FilesReader reader = new(
            Listed(CaptureFileTests.FileOfNumbers([number])),
            new Start.Earliest(),
            CaptureLimits.Default
        );
        reader.Read().ShouldBe(PartitionItem.Events);
        EventHubsEvent found = reader.Events.ShouldHaveSingleItem();
        Reference reference = new(new EventPosition(found.SequenceNumber, found.EnqueuedTime), found.Offset);
        return new Start.Resume(reference, IsDue: false, MergeTime: null, pastUnreadable);
    }

    /// <summary>
    /// The number at which a read ends that goes on after event 5, in the first file. It is the same if the program goes past
    /// files that cannot be read.
    /// </summary>
    private static long? FallOf(params ReadOnlyMemory<byte>[] files)
    {
        CaptureFormatException ErrorOf(bool pastUnreadable)
        {
            Seen seen = ReadFrom(After(5, pastUnreadable), CaptureLimits.Default, Listed(files));
            seen.Numbers.ShouldBeEmpty();
            seen.Gaps.ShouldBeEmpty();
            CaptureFormatException error = seen.Error.ShouldNotBeNull();
            error.Error.ShouldBe(CaptureError.SequenceNumberNotRising);
            error.FileName.ShouldBe("namespace/hub/0/00.avro");
            error.LastSequenceNumber.ShouldBeNull();
            error.NewStart.ShouldBe(files.Length > 1 ? 6 : null);
            return error;
        }

        long? number = ErrorOf(pastUnreadable: true).SequenceNumber;
        ErrorOf(pastUnreadable: false).SequenceNumber.ShouldBe(number);
        return number;
    }

    private static readonly byte[] s_six = CaptureFileTests.FileOfNumbers([6]);

    [Fact]
    public void Read_ANumberThatDoesNotRiseBeforeTheCheckpointsEvent_EndsAResume()
    {
        FallOf(CaptureFileTests.FileOfNumbers([4, 3, 5]), s_six).ShouldBe(3);
        FallOf(CaptureFileTests.FileOfNumbers([3, 3, 5]), s_six).ShouldBe(3, "the same");
        FallOf(CaptureFileTests.FileOfNumbers([4], [3, 5]), s_six).ShouldBe(3, "between blocks");
        FallOf(CaptureFileTests.FileOfNumbers([4, 3, 2, 5]), s_six).ShouldBe(3, "the first of two");
    }

    /// <summary>Where the event is, nobody can say then.</summary>
    [Fact]
    public void Read_ANumberThatDoesNotRiseAndNoEventOfTheCheckpoint_EndsAResume()
    {
        FallOf(CaptureFileTests.FileOfNumbers([4, 3]), s_six).ShouldBe(3);
        FallOf(CaptureFileTests.FileOfNumbers([4, 3, 6])).ShouldBe(3, "in the same file");
        FallOf(CaptureFileTests.FileOfNumbers([4, 3])).ShouldBe(3, "at the end");
    }

    /// <summary>The program goes past the damage, and not past the fall before it.</summary>
    [Fact]
    public void Read_DamageBehindANumberThatDoesNotRise_DoesNotHideIt()
    {
        byte[] damaged = CaptureFileTests.FileOfNumbers([4, 3], [5]);
        damaged[^1] ^= 1;

        FallOf(damaged, s_six).ShouldBe(3);
    }

    /// <summary>The checkpoint with another time than its event has in the files. The offset alone would not make it another one.</summary>
    private static Start.Resume Disagreeing()
    {
        Start.Resume resume = After(5);
        EventPosition own = resume.Event.Position;
        EventPosition later = own with { EnqueuedTime = own.EnqueuedTime.AddMilliseconds(1) };
        return resume with { Event = resume.Event with { Position = later } };
    }

    /// <summary>
    /// The mismatch is found before the fall, or in a later file, which rules out the one with the fall.
    /// </summary>
    [Fact]
    public void Read_AMismatchBeforeANumberThatDoesNotRise_IsReported()
    {
        foreach (
            byte[][] files in (byte[][][])
                [
                    [CaptureFileTests.FileOfNumbers([4, 5, 3])],
                    [CaptureFileTests.FileOfNumbers([4, 3]), CaptureFileTests.FileOfNumbers([5])],
                ]
        )
        {
            ListedFile[] listed = Listed([.. files.Select(file => new ReadOnlyMemory<byte>(file))]);

            Seen seen = ReadFrom(Disagreeing(), CaptureLimits.Default, listed);

            seen.Failure.ShouldNotBeNull().Mismatch.ShouldNotBeNull();
            seen.Gaps.ShouldHaveSingleItem().Reason.ShouldBe(GapReason.PositionMismatch);
        }
    }

    /// <summary>It can be sound, and hold the checkpoint's event.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Read_AFileOverALimitAtAResume_EndsTheReadWhateverTheProgramHasChosen(bool pastUnreadable)
    {
        ListedFile[] files = Listed(CaptureFileTests.FileOfNumbers([4], [5, 6]), CaptureFileTests.FileOfNumbers([7]));

        Seen seen = ReadFrom(After(5, pastUnreadable), s_oneRecord, files);

        seen.Numbers.ShouldBeEmpty();
        seen.Error.ShouldNotBeNull().Limit.ShouldBe(CaptureLimitName.BlockRecords);
        ReadFrom(After(5, pastUnreadable), CaptureLimits.Default, files).Numbers.ShouldBe([6, 7]);
    }

    /// <summary>
    /// A file that has gone, one that is over a limit and one that is archived: the first of the three groups that has a file
    /// decides, and only an archived file can be passed over.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Read_SeveralFaultsAtAResume_TheKindDecidesBeforeTheOrderOfTheFiles(bool pastUnreadable)
    {
        byte[] over = CaptureFileTests.FileOfNumbers([4, 5]);
        ListedFile archived = new("namespace/hub/0/00.avro", Unavailable.InArchiveTier);
        ListedFile gone = new("namespace/hub/0/01.avro", Unavailable.Gone);
        ListedFile next = new(s_thirdName, s_six);

        Seen limited = ReadFrom(
            After(5, pastUnreadable),
            s_oneRecord,
            archived,
            new ListedFile("namespace/hub/0/01.avro", over),
            next
        );
        (limited.Numbers.Count, limited.Gaps.Count).ShouldBe((0, 0));
        CaptureFormatException error = limited.Error.ShouldNotBeNull();
        error.Limit.ShouldBe(CaptureLimitName.BlockRecords);
        error.FileName.ShouldBe("namespace/hub/0/01.avro");
        error.NewStart.ShouldBeNull();

        Seen without = ReadFrom(
            After(5, pastUnreadable),
            s_oneRecord,
            new ListedFile("namespace/hub/0/00.avro", over),
            gone,
            next
        );
        (without.Numbers.Count, without.Gaps.Count).ShouldBe((0, 0));
        FilesFailure failure = without.Failure.ShouldNotBeNull();
        failure.Why.ShouldBe(Unavailable.Gone);
        failure.NewStart.ShouldBe(6);
    }

    /// <summary>A number that does not rise and a limit are in one group, and there the first file of the list decides.</summary>
    [Fact]
    public void Read_TwoFaultsOfOneGroupAtAResume_GivesTheErrorOfTheFirstFile()
    {
        ListedFile[] files = Listed(
            CaptureFileTests.FileOfNumbers([4], [3]),
            CaptureFileTests.FileOfNumbers([5, 6]),
            CaptureFileTests.FileOfNumbers([7])
        );

        Seen seen = ReadFrom(After(5), s_oneRecord, files);

        (seen.Numbers.Count, seen.Gaps.Count).ShouldBe((0, 0));
        CaptureFormatException error = seen.Error.ShouldNotBeNull();
        (error.Error, error.SequenceNumber).ShouldBe((CaptureError.SequenceNumberNotRising, 3));
        error.FileName.ShouldBe("namespace/hub/0/00.avro");
        error.NewStart.ShouldBeNull();
    }

    /// <summary>It is no probable match, so no item comes before its error.</summary>
    [Fact]
    public void Read_AResumeAtAnEventWithoutAnOffset_GivesTheErrorAlone()
    {
        EventPosition position = new(2, DateTimeOffset.FromUnixTimeMilliseconds(1797546074123));
        Start.Resume start = new(new Reference(position, "200"), IsDue: true, MergeTime: null, PastUnreadable: false);

        Seen seen = ReadFrom(
            start,
            CaptureLimits.Default,
            Listed(FileOfCase("resume-after-an-event-with-an-empty-offset", "1.avro"))
        );

        (seen.Numbers.Count, seen.Gaps.Count).ShouldBe((0, 0));
        CaptureFormatException error = seen.Error.ShouldNotBeNull();
        (error.Error, error.SequenceNumber).ShouldBe((CaptureError.OffsetUnusable, 2));
    }

    /// <summary>The offset of the event in the files can be any text, and so can that of a checkpoint.</summary>
    [Fact]
    public void ToString_OfAMismatch_ShowsNoOffset()
    {
        Reference reference = After(5).Event;
        FilesFailure failure = FilesFailure.Of(
            new Mismatch(
                reference with
                {
                    Offset = "https://example.com/?sig=first",
                },
                reference with
                {
                    Offset = "https://example.com/?sig=second",
                }
            )
        );

        string text = $"{failure}";

        text.ShouldContain("SequenceNumber = 5");
        text.ShouldNotContain("sig=");
    }

    /// <summary>The event can be in a later file. If it is in none, the error names the file that was not read to its end.</summary>
    [Fact]
    public void Read_AFileOverALimitAtAnOffset_DoesNotEndTheSearch()
    {
        ListedFile[] files = Listed(s_two, s_nine);

        Seen found = ReadFrom(new Start.AtOffset("900"), s_oneRecord, files);
        Seen missing = ReadFrom(new Start.AtOffset("none"), s_oneRecord, files);

        found.Numbers.ShouldBe([9]);
        found.Gaps.ShouldBeEmpty();
        missing.Failure.ShouldNotBeNull().UnreadFiles.ShouldBe(["namespace/hub/0/00.avro"]);
    }

    private static FilesFailure OffsetNotFoundIn(params IEnumerable<string> names) =>
        ReadFrom(
            new Start.AtOffset("none"),
            CaptureLimits.Default,
            [.. names.Select(name => new ListedFile(name, Unavailable.InArchiveTier))]
        )
            .Failure.ShouldNotBeNull();

    /// <summary>A partition can have thousands of files that cannot be read. The error names the first 100, and counts all.</summary>
    [Theory]
    [InlineData(100)]
    [InlineData(101)]
    [InlineData(250)]
    public void Read_ManyFilesThatCannotBeReadAtAnOffset_NamesTheFirstHundred(int count)
    {
        string[] names = [.. Enumerable.Range(0, count).Select(number => $"namespace/hub/0/{number:000}.avro")];

        FilesFailure failure = OffsetNotFoundIn(names);

        failure.UnreadFiles.ShouldBe(names.Take(100));
        (failure.UnreadCount, failure.ShownName).ShouldBe((count, names[0]));
    }

    /// <summary>A name that is left out leaves its place, so that the others stay where they are.</summary>
    [Fact]
    public void Read_NamesThatNoErrorMayShowAtAnOffset_LeaveTheirPlacesEmpty()
    {
        string tooLong = new('a', 100_001);

        FilesFailure second = OffsetNotFoundIn("0.avro", "me:secret/1.avro", "2.avro");
        FilesFailure first = OffsetNotFoundIn("me:secret/0.avro", "1.avro");
        FilesFailure longOne = OffsetNotFoundIn(tooLong, "1.avro");

        second.UnreadFiles.ShouldBe(["0.avro", null, "2.avro"]);
        (second.UnreadCount, second.ShownName).ShouldBe((3, "0.avro"));
        first.UnreadFiles.ShouldBe([null, "1.avro"]);
        (first.UnreadCount, first.ShownName).ShouldBe((2, null));
        longOne.UnreadFiles.ShouldBe([null, "1.avro"]);
        (longOne.UnreadCount, longOne.ShownName).ShouldBe((2, tooLong[..1024] + "..."));
    }

    /// <summary>No number comes after the greatest.</summary>
    [Fact]
    public void Read_AResumeAfterTheGreatestNumber_GivesNothing()
    {
        ListedFile[] files = Listed(CaptureFileTests.FileOfNumbers([long.MaxValue]));

        Seen seen = ReadFrom(After(long.MaxValue), CaptureLimits.Default, files);

        (seen.Error, seen.Failure).ShouldBe((null, null));
        seen.Numbers.ShouldBeEmpty();
        seen.Gaps.ShouldBeEmpty();
    }

    /// <summary>The block that can be read rules the gone file out, though the damage behind it is met first.</summary>
    [Fact]
    public void Read_AGoneFileBeforeTheLastEventAtTheNewestEvent_DoesNotCount()
    {
        byte[] damaged = CaptureFileTests.FileOfNumbers([4], [5]);
        damaged[^1] ^= 1;
        ListedFile[] files =
        [
            new("namespace/hub/0/00.avro", Unavailable.Gone),
            new("namespace/hub/0/01.avro", damaged),
        ];

        Seen seen = ReadFrom(new Start.Newest(), CaptureLimits.Default, files);

        (seen.Error, seen.Failure).ShouldBe((null, null));
        seen.Gaps.ShouldHaveSingleItem().Reason.ShouldBe(GapReason.FileUnreadable);
    }
}
