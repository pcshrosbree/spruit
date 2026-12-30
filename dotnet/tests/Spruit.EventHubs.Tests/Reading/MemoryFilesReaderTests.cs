using System.Runtime.CompilerServices;
using System.Text.Json;
using CsCheck;
using Shouldly;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Tests.Events;
using Xunit;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// The reader that does what <see cref="FilesSteps{TError}"/> says, with files in memory. It has to give what <see cref="FilesReader"/> gives,
/// and to hold no more.
/// </summary>
[Collection(MeasuringTests.Name)]
public sealed class MemoryFilesReaderTests
{
    private static readonly string s_partitions = Path.Combine(AppContext.BaseDirectory, "testdata", "partition");

    private static ListedFile[] FilesOf(params string[] sketches) =>
        [.. sketches.Select((sketch, index) => FileSketch.Of(sketch).InAList(index))];

    private static MemoryFilesReader ReaderOf(params string[] sketches) =>
        new(FilesOf(sketches), new Start.Earliest(), SmallFile.Limits);

    /// <summary>All that a read gives, as lines, with every word of its error.</summary>
    private static List<string> Play(
        Func<PartitionItem> read,
        Func<Gap> gap,
        Func<FilesFailure?> failure,
        List<EventHubsEvent> events
    )
    {
        List<string> lines = [];
        try
        {
            PartitionItem item;
            while ((item = read()) is PartitionItem.Events or PartitionItem.Gap)
            {
                lines.Add(
                    item is PartitionItem.Gap
                        ? $"{gap()}"
                        : string.Join(
                            " ",
                            events.Select(one =>
                                $"{one.SequenceNumber}/{one.MergeTime:O}/{CanonicalForm.Written(one, includeOffset: true)}"
                            )
                        )
                );
            }
            lines.Add(item is PartitionItem.Failed ? $"failed: {failure()}" : "end");
        }
        catch (CaptureFormatException error)
        {
            lines.Add(
                $"{error.Message} | {error.Error} {error.FileName} {error.Offset} {error.Record} {error.SequenceNumber} "
                    + $"last {error.LastSequenceNumber} new {error.NewStart}"
            );
        }
        lines.Add($"then {read()}");
        return lines;
    }

    private static List<string> Play(ListedFile[] files, Start start, CaptureLimits limits)
    {
        MemoryFilesReader reader = new(files, start, limits);
        return Play(reader.Read, () => reader.Gap, () => reader.Failure, reader.Events);
    }

    private static List<string> PlayAsBefore(ListedFile[] files, Start start, CaptureLimits limits)
    {
        FilesReader reader = new(files, start, limits);
        return Play(reader.Read, () => reader.Gap, () => reader.Failure, reader.Events);
    }

    /// <summary>
    /// The earliest and the newest event, each number, time and offset that the first blocks of the files have, and checkpoints at and after those events.
    /// </summary>
    private static List<Start> StartsIn(ListedFile[] files)
    {
        List<Start> starts =
        [
            new Start.Earliest(),
            new Start.Newest(),
            new Start.AtNumber(long.MinValue),
            new Start.AtOffset("no event has this one"),
        ];
        foreach (ListedFile file in files)
        {
            List<EventHubsEvent> events = [];
            try
            {
                FilesReader one = new([file], new Start.Earliest(), CaptureLimits.Default);
                events = one.Read() is PartitionItem.Events ? one.Events : [];
            }
            catch (CaptureFormatException)
            {
                // It has no event to start at. The other files have.
            }
            foreach (EventHubsEvent found in events)
            {
                string offset = found.Offset.ShouldNotBeNull();
                starts.Add(new Start.AtNumber(found.SequenceNumber));
                starts.Add(new Start.AtNumber(Math.Min(found.SequenceNumber, long.MaxValue - 1) + 1));
                starts.Add(new Start.AtTime(found.EnqueuedTime));
                starts.Add(new Start.AtOffset(offset));
                starts.Add(new Start.AfterOffset(offset, found.SequenceNumber));
                starts.AddRange(CheckpointsNear(new EventPosition(found.SequenceNumber, found.EnqueuedTime), offset));
            }
        }
        return starts;
    }

    /// <summary>At and after this event, one with another offset, one that is a little later, and the number before it.</summary>
    private static IEnumerable<Start.Resume> CheckpointsNear(EventPosition at, string offset)
    {
        DateTimeOffset merged = at.EnqueuedTime.AddSeconds(-1);
        yield return new Start.Resume(new Reference(at, offset), IsDue: true, MergeTime: null, PastUnreadable: false);
        yield return new Start.Resume(new Reference(at, offset), IsDue: false, merged, PastUnreadable: false);
        yield return new Start.Resume(new Reference(at, "another"), IsDue: false, merged, PastUnreadable: true);
        EventPosition later = at with { EnqueuedTime = at.EnqueuedTime.AddMilliseconds(1) };
        yield return new Start.Resume(new Reference(later, offset), IsDue: false, merged, PastUnreadable: true);
        EventPosition before = at with { SequenceNumber = Math.Max(at.SequenceNumber, long.MinValue + 1) - 1 };
        yield return new Start.Resume(new Reference(before, offset), IsDue: false, merged, PastUnreadable: false);
    }

    /// <summary>The files of every shared case, whatever start the case has for them.</summary>
    [Fact]
    public void Read_FilesOfTheSharedCases_GivesWhatTheOtherReaderGives()
    {
        int read = 0;
        foreach (string folder in Directory.EnumerateDirectories(s_partitions))
        {
            using JsonDocument question = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, "case.json")));
            ListedFile[] files =
            [
                .. question
                    .RootElement.GetProperty("files")
                    .Deserialize<List<string>>()
                    .ShouldNotBeNull()
                    .Select(
                        (path, index) =>
                            new ListedFile(
                                $"namespace/hub/0/{index:D3}.avro",
                                File.ReadAllBytes(Path.Combine(folder, path))
                            )
                    ),
            ];

            foreach (Start start in StartsIn(files))
            {
                Play(files, start, CaptureLimits.Default)
                    .ShouldBe(PlayAsBefore(files, start, CaptureLimits.Default), $"{start} in {folder}");
            }
            read++;
        }
        read.ShouldBeGreaterThan(200);
    }

    /// <summary>Few numbers, so that they are often equal, one apart or lower. A time can go back, and each value can be missing.</summary>
    private static readonly Gen<string> s_event = Gen.Select(
        Gen.Int[1, 9],
        Gen.Int[0, 3],
        Gen.Frequency(
            (8, Gen.Const("")),
            (1, Gen.Const("-t")),
            (1, Gen.Const("-o")),
            (3, Gen.Int[1, 9].Select(of => $"#{of}"))
        ),
        (number, time, lacks) => $"{number}{(time == 0 ? "" : $"@{time * 4000}")}{lacks}"
    );

    private static readonly Gen<string> s_file = Gen.Select(
        s_event.Array[0, 3].Select(block => string.Join(' ', block)).Array[0, 3],
        Gen.Frequency(
            (6, Gen.Const("")),
            (1, Gen.Const("!Damaged")),
            (1, Gen.Const("!SomebodyHasToAct")),
            (1, Gen.Const("!CannotBeUsed")),
            (1, Gen.Const("!ChangedOrGone")),
            (1, Gen.Const("!InArchiveTier"))
        ),
        // No file has a block before one of these three.
        (blocks, failure) =>
            (failure is "!CannotBeUsed" or "!ChangedOrGone" or "!InArchiveTier" ? "" : string.Join('|', blocks))
            + failure
    );

    /// <summary>Mostly, its event has the time and the offset of its number, as most events in the files have.</summary>
    private static readonly Gen<Start> s_checkpoint = Gen.Select(
        Gen.Int[0, 10],
        Gen.Frequency((3, Gen.Const(0)), (1, Gen.Int[1, 3])),
        Gen.Frequency((4, Gen.Const(0)), (1, Gen.Int[1, 9])),
        Gen.Int[0, 14],
        Gen.Bool,
        Gen.Bool,
        (number, time, offset, merged, isDue, pastUnreadable) =>
            (Start)
                new Start.Resume(
                    new Reference(
                        new EventPosition(number, FileSketch.Moment.AddSeconds(time == 0 ? number : time * 4)),
                        FileSketch.OffsetOf($"{(offset == 0 ? number : offset)}")
                    ),
                    isDue,
                    // A program that has not had the event can have none.
                    isDue || merged == 0
                        ? null
                        : FileSketch.Moment.AddSeconds(merged),
                    pastUnreadable
                )
    );

    /// <summary>Two events in three have the offset of their number, so an offset is often there, comes again or has another number.</summary>
    private static readonly Gen<Start> s_start = Gen.OneOf(
        // As often as three of the others: it has the most rules.
        s_checkpoint,
        s_checkpoint,
        s_checkpoint,
        Gen.Const<Start>(new Start.Earliest()),
        Gen.Const<Start>(new Start.Newest()),
        Gen.Int[0, 10].Select(number => (Start)new Start.AtNumber(number)),
        Gen.Int[0, 14].Select(seconds => (Start)new Start.AtTime(FileSketch.Moment.AddSeconds(seconds))),
        Gen.Select(Gen.Int[1, 9], Gen.Int[1, 9], Gen.Bool, Gen.Bool, (offset, number, hasNumber, isAfter) =>
            StartAt(FileSketch.OffsetOf($"{offset}"), hasNumber ? number : null, isAfter)
        )
    );

    private static Start StartAt(string offset, long? number, bool isAfter) =>
        isAfter ? new Start.AfterOffset(offset, number) : new Start.AtOffset(offset, number);

    [Fact]
    public void Read_AnyFiles_GivesWhatTheOtherReaderGives() =>
        Gen.Select(s_file.Array[0, 5], s_start)
            .Sample(
                (sketches, start) =>
                {
                    ListedFile[] files = FilesOf(sketches);
                    Play(files, start, SmallFile.Limits).ShouldBe(PlayAsBefore(files, start, SmallFile.Limits));
                }
            );

    /// <summary>
    /// The error names the last event that the program has been given. A number that is not behind that one is no place to start again. Before any
    /// event was given, each number is.
    /// </summary>
    [Theory]
    [InlineData(5L, null, "5!Damaged", "3")]
    [InlineData(5L, null, "5!Damaged", "5")]
    [InlineData(5L, 6L, "5!Damaged", "6")]
    [InlineData(null, 3L, "!Damaged", "3")]
    [InlineData(5L, 4L, "5", "4@6000")]
    [InlineData(1L, 9L, "1 2-t", "9")]
    public void Read_AFileThatCannotBeUsed_NamesTheLastEventAndANumberBehindIt(
        long? last,
        long? newStart,
        params string[] sketches
    )
    {
        MemoryFilesReader reader = ReaderOf(sketches);

        CaptureFormatException error = Should.Throw<CaptureFormatException>(() =>
        {
            while (reader.Read() is not PartitionItem.End) { }
        });

        (error.LastSequenceNumber, error.NewStart).ShouldBe((last, newStart));
    }

    /// <summary>Such a file can be sound. Somebody has to act, and the program is not told how to leave it out (ITEM-22).</summary>
    [Fact]
    public void Read_AFileThatCanBeSound_NamesNoNewStart()
    {
        MemoryFilesReader limited = ReaderOf("1!SomebodyHasToAct", "9");
        limited.Read().ShouldBe(PartitionItem.Events);
        CaptureFormatException error = Should.Throw<CaptureFormatException>(() => limited.Read());
        (error.Error, error.NewStart).ShouldBe((CaptureError.LimitExceeded, null));

        MemoryFilesReader archived = ReaderOf("!InArchiveTier", "9");
        archived.Read().ShouldBe(PartitionItem.Failed);
        FilesFailure failure = archived.Failure.ShouldNotBeNull();
        (failure.Why, failure.NewStart).ShouldBe((Unavailable.InArchiveTier, null));

        // The same list has one if the file has gone.
        MemoryFilesReader gone = ReaderOf("!ChangedOrGone", "9");
        gone.Read().ShouldBe(PartitionItem.Failed);
        gone.Failure.ShouldNotBeNull().NewStart.ShouldBe(9);
    }

    /// <summary>The error has the names of the first hundred, in their order, and counts all (decision 0112).</summary>
    [Fact]
    public void Read_AnOffsetIsNowhereAndManyFilesAreUnread_NamesTheFirstAndCountsAll()
    {
        ListedFile[] files = FilesOf(["4", .. Enumerable.Repeat("!Damaged", 101)]);
        MemoryFilesReader reader = new(files, new Start.AtOffset(FileSketch.OffsetOf("5")), SmallFile.Limits);

        reader.Read().ShouldBe(PartitionItem.Failed);

        FilesFailure failure = reader.Failure.ShouldNotBeNull();
        failure.UnreadCount.ShouldBe(101);
        failure.UnreadFiles.ShouldBe(files.Skip(1).Take(100).Select(file => file.Name));
    }

    private static ReadOnlyMemory<byte> BytesOf(string sketch) => FileSketch.Of(sketch).InAList(0).Bytes;

    private static ListedFile[] Listed(params ReadOnlyMemory<byte>[] files) =>
        [.. files.Select((bytes, index) => new ListedFile($"namespace/hub/0/{index:D3}.avro", bytes))];

    /// <summary>No array can be that long, so the runtime itself throws the exception, at once.</summary>
    private static void RunOutOfMemory() => GC.KeepAlive(new byte[int.MaxValue]);

    /// <summary>At each place where the reader asks for bytes of the file: at its header, and at both of its blocks.</summary>
    [Fact]
    public void Read_ALackOfMemory_EndsTheReadWithIt()
    {
        HashSet<string> given = new(StringComparer.Ordinal);
        int when = 1;
        while (EndsWithoutMemory(when, given))
        {
            when++;
        }
        // Before the first event of the file, and between its two. At its end, the reader asks for no bytes.
        given.ShouldBe(["1", "1 2"], ignoreOrder: true);
    }

    /// <summary>Lets the memory run out when the bytes are asked for the <paramref name="when"/>th time. False if that is never.</summary>
    private static bool EndsWithoutMemory(int when, HashSet<string> given)
    {
        int asked = 0;
        List<long> numbers = [];
        using CaptureFileTests.WatchedMemory<byte> lack = new(BytesOf("2 | 3").ToArray(), () =>
        {
            if (++asked == when)
            {
                RunOutOfMemory();
            }
        });
        MemoryFilesReader reader = new(
            Listed(BytesOf("1"), lack.Memory, BytesOf("9")),
            new Start.Earliest(),
            CaptureLimits.Default
        );
        Exception? thrown = Record.Exception(() =>
        {
            PartitionItem item;
            while ((item = reader.Read()) is not PartitionItem.End)
            {
                numbers.AddRange(item is PartitionItem.Events ? reader.Events.Select(one => one.SequenceNumber) : []);
            }
        });
        reader.Read().ShouldBe(PartitionItem.End);
        reader.Failure.ShouldBeNull();
        if (thrown is null)
        {
            numbers.ShouldBe([1, 2, 3, 9]);
            return false;
        }
        thrown.ShouldBeOfType<OutOfMemoryException>();
        given.Add(string.Join(' ', numbers));
        return true;
    }

    /// <summary>The error is still that of the file that the read needed.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(int.MaxValue)]
    public void Read_ALackOfMemoryBehindABadFile_EndsTheSearchAlone(int when)
    {
        int asked = 0;
        int atHeader = AsksForAHeader();
        using CaptureFileTests.WatchedMemory<byte> lack = new(BytesOf("8").ToArray(), () =>
        {
            // Either at the header, or behind it, at the block.
            if (++asked == Math.Min(when, atHeader + 1))
            {
                RunOutOfMemory();
            }
        });
        MemoryFilesReader reader = new(
            Listed(BytesOf("1!Damaged"), lack.Memory, BytesOf("9")),
            new Start.Earliest(),
            CaptureLimits.Default
        );
        reader.Read().ShouldBe(PartitionItem.Events);

        CaptureFormatException error = Should.Throw<CaptureFormatException>(() => reader.Read());

        (error.Error, error.NewStart).ShouldBe((CaptureError.BadSyncMarker, null));
    }

    /// <summary>Only what is wrong with a file or with memory ends the search in silence. A mistake in the code comes out.</summary>
    [Fact]
    public void Read_AnotherExceptionBehindABadFile_ComesOutAndEndsTheRead()
    {
        InvalidOperationException mistake = new("made up");
        using CaptureFileTests.WatchedMemory<byte> behind = new(BytesOf("8").ToArray(), () => throw mistake);
        MemoryFilesReader reader = new(
            Listed(BytesOf("1!Damaged"), behind.Memory),
            new Start.Earliest(),
            CaptureLimits.Default
        );
        reader.Read().ShouldBe(PartitionItem.Events);

        Should.Throw<InvalidOperationException>(() => reader.Read()).ShouldBeSameAs(mistake);

        reader.Read().ShouldBe(PartitionItem.End);
    }

    /// <summary>How often the reader asks for bytes of a file to read its header.</summary>
    private static int AsksForAHeader()
    {
        int asked = 0;
        using CaptureFileTests.WatchedMemory<byte> file = new(BytesOf("8").ToArray(), () => asked++);
        _ = new CaptureFileReader(file.Memory, CaptureLimits.Default, new ReadState());
        return asked;
    }

    /// <summary>A block that failed can have taken much memory, and the search can go through many files.</summary>
    [Fact]
    public void Read_TheSearchBehindABadFile_StartsWithoutTheMemoryOfTheRead()
    {
        MemoryFilesReader? reader = null;
        int? room = null;
        using CaptureFileTests.WatchedMemory<byte> behind = new(BytesOf("9").ToArray(), () =>
            room ??= reader.ShouldNotBeNull().Events.EnsureCapacity(0)
        );
        reader = new MemoryFilesReader(
            Listed(BytesOf("1!Damaged"), behind.Memory),
            new Start.Earliest(),
            CaptureLimits.Default
        );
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
        using CaptureFileTests.WatchedMemory<byte> behind = new(BytesOf("9").ToArray(), () => asked++);
        MemoryFilesReader reader = new(
            Listed(BytesOf("1 2-o"), behind.Memory),
            new Start.Earliest(),
            CaptureLimits.Default
        );

        reader.Read().ShouldBe(PartitionItem.Events);
        asked.ShouldBe(0);

        Should.Throw<CaptureFormatException>(() => reader.Read()).NewStart.ShouldBe(9);
        asked.ShouldBeGreaterThan(0);
    }

    /// <summary>Not inlined, so that nothing here is still on the caller's stack when it collects.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference FirstEvent(MemoryFilesReader reader)
    {
        reader.Read().ShouldBe(PartitionItem.Events);
        return new WeakReference(reader.Events[0]);
    }

    /// <summary>A program can keep the reader after the read has ended, in whichever way.</summary>
    [Theory]
    [InlineData("1")]
    [InlineData("1", "!ChangedOrGone")]
    [InlineData("1", "!Damaged", "9")]
    public void Read_AfterTheReadHasEnded_HoldsNoEvents(params string[] sketches)
    {
        MemoryFilesReader reader = ReaderOf(sketches);
        WeakReference first = FirstEvent(reader);

        _ = Record.Exception(() => reader.Read().ShouldNotBe(PartitionItem.Events));

        GC.Collect();
        first.IsAlive.ShouldBeFalse();
        reader.Events.ShouldBeEmpty();
        reader.Events.EnsureCapacity(0).ShouldBe(0);
    }

    /// <summary>Not inlined, so that nothing here is still on the caller's stack when it collects.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (MemoryFilesReader Reader, WeakReference Bytes) ReadToTheEnd(string sketch, bool isDamaged)
    {
        byte[] bytes = BytesOf(sketch).ToArray();
        MemoryFilesReader reader = new(Listed(bytes), new Start.Earliest(), CaptureLimits.Default);
        reader.Read().ShouldBe(PartitionItem.Events);
        if (isDamaged)
        {
            Should.Throw<CaptureFormatException>(() => reader.Read());
        }
        else
        {
            reader.Read().ShouldBe(PartitionItem.End);
        }
        return (reader, new WeakReference(bytes));
    }

    [Theory]
    [InlineData("1", false)]
    [InlineData("1!Damaged", true)]
    public void Read_AfterTheReadHasEnded_HoldsNoFile(string sketch, bool isDamaged)
    {
        (MemoryFilesReader reader, WeakReference bytes) = ReadToTheEnd(sketch, isDamaged);

        GC.Collect();

        bytes.IsAlive.ShouldBeFalse();
        GC.KeepAlive(reader);
    }

    /// <summary>Once it is warm, going from block to block costs what decoding the blocks costs, and nothing else.</summary>
    [Fact]
    public void Read_OnceWarm_AllocatesNoMoreThanTheBlocks()
    {
        const int Rounds = 10;
        byte[] file = CaptureFileTests.FileOfBlocks([.. Enumerable.Repeat(1, Rounds * Allocations.Groups)]);
        CaptureFileReader blocks = new(file, CaptureLimits.Default, new ReadState());
        MemoryFilesReader reader = new(Listed(file), new Start.Earliest(), CaptureLimits.Default);
        bool more = true;

        long byBlock = Allocations.InRounds(Rounds, () => more &= blocks.ReadBlock());
        long allocated = Allocations.InRounds(Rounds, () => more &= reader.Read() is PartitionItem.Events);

        more.ShouldBeTrue();
        allocated.ShouldBe(byBlock);
    }
}
