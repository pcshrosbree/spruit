using System.Globalization;
using Shouldly;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Storage;
using Spruit.EventHubs.Tests.Live;
using Spruit.EventHubs.Tests.Storage;
using Xunit;
using static Spruit.EventHubs.Tests.Reading.JoinedCheckpointTests;
using static Spruit.EventHubs.Tests.Reading.JoinedStartTests;
using static Spruit.EventHubs.Tests.Reading.PartitionReaderTests;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// The answer with a file breaks off behind its last block, and the program's strategy for storage throws as it hears of that. So the reader knows of the failure together with the bytes that have come, before it
/// has looked at them (decision 0200, point 3).
/// </summary>
public sealed class StrategyInTheFilesTests
{
    /// <summary>So many bytes the listing gives the file behind its last block. They never come.</summary>
    private const int Missing = 20;

    /// <summary>The bytes of a file as storage has them, for <see cref="BreakOff"/>.</summary>
    internal static byte[] WithMore(byte[] sound) => [.. sound, .. new byte[Missing]];

    /// <summary>An answer that ends in front of the bytes that <see cref="WithMore"/> has added.</summary>
    internal static ServerAnswer BreakOff(byte[] file, ServerRequest request)
    {
        ServerAnswer whole = StoredPartition.PartOf(file, request);
        return whole with
        {
            Body = [file[..^Missing]],
            Headers = whole.Headers + string.Create(CultureInfo.InvariantCulture, $"Content-Length: {file.Length}\r\n"),
            GivesLength = false,
            KeepsOpen = false,
        };
    }

    /// <summary>The files, and how they are read.</summary>
    /// <param name="files">Their sketches.</param>
    /// <param name="broken">The place of the file whose answer breaks off. Null for none.</param>
    /// <param name="start">Where the read starts.</param>
    /// <param name="mistake">What the strategy throws.</param>
    /// <param name="isJunk">That file has no byte as it should be.</param>
    /// <param name="lackingAt">The same happens to this file, and memory runs out in place of the mistake.</param>
    /// <param name="refusedAt">Storage is busy at the first request for this file.</param>
    private static (StoredEntry[] Entries, PartitionRead How) Breaking(
        string[] files,
        int? broken,
        Start start,
        Exception mistake,
        bool isJunk = false,
        int? lackingAt = null,
        int? refusedAt = null
    )
    {
        StoredEntry[] entries = EntriesOf(files);
        if (broken is not { } at)
        {
            return (entries, new PartitionRead { Start = start });
        }
        HashSet<int> breaking = [];
        foreach (int place in new[] { at, lackingAt ?? at }.Distinct())
        {
            breaking.Add(place);
            entries[place] = entries[place] with { Bytes = WithMore(isJunk ? new byte[100] : entries[place].Bytes) };
        }
        int? hasBroken = null;
        int refusals = 0;
        PartitionRead how = new()
        {
            Start = start,
            Answer = (name, request) =>
            {
                int place = Array.FindIndex(entries, entry => entry.IsNamed(name));
                if (place == refusedAt && refusals++ == 0)
                {
                    return StoredPartition.Refusal(503, "ServerBusy");
                }
                if (!breaking.Contains(place))
                {
                    return null;
                }
                hasBroken = place;
                return BreakOff(entries[place].Bytes, request);
            },
            Strategy = new CountedTries
            {
                InEnded = _ =>
                {
                    if (hasBroken is { } place)
                    {
                        hasBroken = null;
                        throw place == lackingAt ? NoMemory() : mistake;
                    }
                },
            },
        };
        return (entries, how);
    }

    /// <summary>All that a read of the files gives: the numbers, the reason of each gap item, and the end.</summary>
    private static async Task<string> StreamOfAsync(
        string[] files,
        int? broken,
        Start start,
        bool hasNoMemory,
        int? refusedAt = null
    )
    {
#pragma warning disable CA2201, MA0012 // It stands for the runtime's own one.
        Exception mistake = hasNoMemory
            ? new OutOfMemoryException()
            : new InvalidOperationException("the program's mistake");
#pragma warning restore CA2201, MA0012
        List<string> came = [];
        (StoredEntry[] entries, PartitionRead how) = Breaking(files, broken, start, mistake, refusedAt: refusedAt);
        await StoredPartition.ReadAsync(entries, how, async reader =>
        {
            PartitionItem item = PartitionItem.Gap;
            Exception? error = await Record.ExceptionAsync(async () =>
            {
                while ((item = await reader.ReadAsync()) is PartitionItem.Events or PartitionItem.Gap)
                {
                    came.Count.ShouldBeLessThan(20, "the read doesn't end");
                    came.AddRange(
                        item is PartitionItem.Gap
                            ? [$"{reader.Gap.Reason}"]
                            : reader.Events.Select(one => $"{one.SequenceNumber}")
                    );
                }
            });
            came.Add(
                error switch
                {
                    null => reader.Failure is null ? $"{item}" : "a failure",
                    OutOfMemoryException when hasNoMemory => "no memory",
                    CaptureFormatException bad => $"{bad.Error}",
                    // Another exception of the same type isn't the program's.
                    _ => ReferenceEquals(error, mistake) ? "the strategy" : error.GetType().Name,
                }
            );
        });
        return string.Join(", ", came);
    }

    /// <summary>What is wrong with the bytes at hand ends the read anyway. The strategy's failure goes before that, and a number that doesn't rise goes before the strategy's failure. What is good or due comes first.</summary>
    [Theory]
    // Damage behind a good block.
    [InlineData("1", "2!Damaged", "1, 2, the strategy")]
    // An event that can't be used.
    [InlineData("1", "2 3-o", "1, 2, the strategy")]
    // A number that doesn't rise.
    [InlineData("1 2", "2@9000", "1, 2, SequenceNumberNotRising")]
    // The file begins behind a hole, and is good.
    [InlineData("1", "5", "1, FilesContinuityUnproven, 5, the strategy")]
    public async Task ReadAsync_TheStrategyThrowsBehindWhatHasCome_OnlyASignGoesFirst(
        string first,
        string second,
        string stream
    )
    {
        (await StreamOfAsync([first, second, "9"], broken: 1, new Start.Earliest(), hasNoMemory: false)).ShouldBe(
            stream
        );
        (await StreamOfAsync([first, second, "9"], broken: 1, new Start.Earliest(), hasNoMemory: true)).ShouldBe(
            stream.Replace("the strategy", "no memory", StringComparison.Ordinal)
        );
    }

    /// <summary>A search for event 5 has gone past the damaged file, and the read then ends with an error. The strategy's failure comes in its place.</summary>
    [Theory]
    [InlineData("3", "4!Damaged", "8", 1, "the strategy")]
    [InlineData("3", "4!Damaged", "5@9000", 1, "PositionMismatch, the strategy")]
    public async Task ReadAsync_ASearchHasLeftTheDamagedFile_TheStrategysFailureComesIfTheReadEnds(
        string first,
        string second,
        string third,
        int broken,
        string stream
    )
    {
        (await StreamOfAsync([first, second, third], broken, Resume(5), hasNoMemory: false)).ShouldBe(stream);
        (await StreamOfAsync([first, second, third], broken, Resume(5), hasNoMemory: true)).ShouldBe(
            stream.Replace("the strategy", "no memory", StringComparison.Ordinal)
        );
    }

    /// <summary>
    /// The second file has another event under the checkpoint's number. The item says so, and if that file is still open, the strategy's failure comes in place of the error for that. That is so if its first request has failed, so that it
    /// is the last one that the search asks for. Otherwise the search has gone back to the first file since. Then nobody needed more of the second one, and the error stands.
    /// </summary>
    [Theory]
    [InlineData(false, true, "the strategy")]
    [InlineData(true, true, "no memory")]
    [InlineData(false, false, "a failure")]
    [InlineData(true, false, "a failure")]
    public async Task ReadAsync_AFileHasAnotherEvent_SaysSoFirst(bool hasNoMemory, bool isOpen, string end) =>
        (
            await StreamOfAsync(["3", "5@9000"], broken: 1, Resume(5), hasNoMemory, refusedAt: isOpen ? 1 : null)
        ).ShouldBe($"PositionMismatch, {end}");

    /// <summary>A search for the offset of event 6 has gone past the damaged file. If a later file has the event, the read goes on, and nobody needed the missing bytes (decision 0104). Nor does the failure come back for another error later.</summary>
    [Theory]
    [InlineData("6 7", "6, 7, End")]
    [InlineData("6 7!Damaged", "6, 7, BadSyncMarker")]
    // The start is found in the same block in which the read then ends.
    [InlineData("6 7-o", "6, OffsetUnusable")]
    [InlineData("8", "the strategy")]
    public async Task ReadAsync_ASearchForAnOffsetHasLeftTheDamagedFile_TheFailureIsForgottenIfTheReadGoesOn(
        string last,
        string stream
    )
    {
        Start start = new Start.AtOffset(FileSketch.OffsetOf("6"), Number: null);

        (await StreamOfAsync(["3", "4!Damaged", last], broken: 1, start, hasNoMemory: false)).ShouldBe(stream);
        (await StreamOfAsync(["3", "4!Damaged", last], broken: 1, start, hasNoMemory: true)).ShouldBe(
            stream.Replace("the strategy", "no memory", StringComparison.Ordinal)
        );
    }

    /// <summary>The same for a checkpoint. The file with its event comes only at the second request, so the search has gone back to the damaged one. The event behind the checkpoint's can't be used. This is the error that comes, and not what the strategy has thrown over the file that the search has left.</summary>
    [Theory]
    [InlineData("5 6-o", "OffsetUnusable")]
    [InlineData("5 6 7-o", "6, OffsetUnusable")]
    public async Task ReadAsync_ACheckpointIsFoundBehindTheDamagedFile_TheFailureIsForgotten(string last, string stream)
    {
        (
            await StreamOfAsync(["3", "4!Damaged", last], broken: 1, Resume(5), hasNoMemory: false, refusedAt: 2)
        ).ShouldBe(stream);
        (await StreamOfAsync(["3", "4!Damaged", last], broken: 1, Resume(5), hasNoMemory: true, refusedAt: 2)).ShouldBe(
            stream
        );
    }

    /// <summary>
    /// The first file has another event under the checkpoint's number. The request for the second one has failed once, so that file is asked for again, and gives all that the search needs of it. So what its request ended with changes
    /// nothing, although it is the one that is open.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_AnotherFileIsOpenAtAMismatch_ItsFailureChangesNothing(bool? hasNoMemory) =>
        (
            await StreamOfAsync(
                ["5@9000", "8"],
                broken: hasNoMemory is null ? null : 1,
                Resume(5),
                hasNoMemory ?? false,
                refusedAt: 1
            )
        ).ShouldBe("PositionMismatch, a failure");

#pragma warning disable CA2201, MA0012 // It stands for the runtime's own one.
    private static OutOfMemoryException NoMemory() => new();
#pragma warning restore CA2201, MA0012

    /// <summary>How a read of the files ends, and which of them it has asked for.</summary>
    private static async Task<(Exception? Error, string Asked)> EndOfAsync(StoredEntry[] entries, PartitionRead how)
    {
        Exception? error = null;
        IReadOnlyList<ServerRequest> asked = await StoredPartition.ReadAsync(entries, how, async reader =>
            error = await Record.ExceptionAsync(async () =>
            {
                while (await reader.ReadAsync() is PartitionItem.Events or PartitionItem.Gap) { }
            })
        );
        return (
            error,
            string.Join(
                ' ',
                asked.Select(one => Array.FindIndex(entries, entry => entry.IsNamed(StoredPartition.NameIn(one))))
            )
        );
    }

    /// <summary>The program hears of its strategy, and not of the damaged file. So no new start is looked for behind that file, and storage is asked nothing more.</summary>
    [Fact]
    public async Task ReadAsync_TheStrategysFailureEndsTheRead_AsksForNoOtherFile()
    {
        InvalidOperationException mistake = new("the program's mistake");
        (StoredEntry[] entries, PartitionRead how) = Breaking(
            ["1", "2!Damaged", "9"],
            broken: 1,
            new Start.Earliest(),
            mistake
        );

        (await EndOfAsync(entries, how)).ShouldBe((mistake, "0 1"));
    }

    /// <summary>The header itself is damaged, so the file was never open.</summary>
    [Fact]
    public async Task ReadAsync_TheHeaderIsDamaged_EndsWithTheStrategysFailure()
    {
        InvalidOperationException mistake = new("the program's mistake");
        (StoredEntry[] entries, PartitionRead how) = Breaking(
            ["1", "2", "9"],
            broken: 1,
            new Start.Earliest(),
            mistake,
            isJunk: true
        );

        (await EndOfAsync(entries, how)).ShouldBe((mistake, "0 1"));
    }

    /// <summary>Memory has run out over one damaged file, and the strategy has thrown over the other. The strategy's failure goes first, whichever came first.</summary>
    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    public async Task ReadAsync_MemoryHasRunOutOverAnotherFile_EndsWithTheStrategysFailure(int thrown, int lacking)
    {
        InvalidOperationException mistake = new("the program's mistake");
        (StoredEntry[] entries, PartitionRead how) = Breaking(
            ["3", "!Damaged", "!Damaged"],
            thrown,
            Resume(5),
            mistake,
            lackingAt: lacking
        );

        (await EndOfAsync(entries, how)).Error.ShouldBeSameAs(mistake);
    }

    /// <summary>
    /// The start is an event that can't be used. The request for a later file has failed once, so that file is asked for again, and it rules nothing out. The read ends with the event, so what the strategy has thrown behind it goes first,
    /// although another file is open by then.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadAsync_ALaterFileIsAskedForAgain_TheStrategysFailureIsStillKnown(bool isAtACheckpoint)
    {
        InvalidOperationException mistake = new("the program's mistake");
        (StoredEntry[] entries, PartitionRead how) = Breaking(
            ["3 5-o", "8"],
            broken: 0,
            isAtACheckpoint ? Resume(5) : new Start.AtNumber(5),
            mistake,
            refusedAt: 1
        );

        (await EndOfAsync(entries, how)).ShouldBe((mistake, "1 0 1"));
    }

    /// <summary>The second file is sound, and has given all that the search needed of it. The first one is damaged and ends the read, so its error comes (decision 0104).</summary>
    [Fact]
    public async Task ReadAsync_ASearchHasLeftASoundFile_TheStrategysFailureChangesNothing()
    {
        string without = await StreamOfAsync(["!Damaged", "7 8"], broken: null, new Start.AtNumber(5), false);

        without.ShouldBe(nameof(CaptureError.BadSyncMarker));
        (await StreamOfAsync(["!Damaged", "7 8"], broken: 1, new Start.AtNumber(5), hasNoMemory: false)).ShouldBe(
            without
        );
        (await StreamOfAsync(["!Damaged", "7 8"], broken: 1, new Start.AtNumber(5), hasNoMemory: true)).ShouldBe(
            without
        );
    }

    /// <summary>A damaged file can hold the checkpoint's event, so the hub is asked. If it has the event, the read goes on there. If it says nothing that helps, the strategy's failure comes in place of the damage.</summary>
    [Theory]
    [InlineData(5, true)]
    [InlineData(9, false)]
    public async Task ReadAsync_TheDamagedFileCanHoldTheEvent_AsksTheHubFirst(long inHub, bool goesOn)
    {
        InvalidOperationException mistake = new("the program's mistake");
        (StoredEntry[] entries, PartitionRead how) = Breaking(["3", "4!Damaged"], broken: 1, Resume(5), mistake);

        await StoredPartition.JoinAsync(
            entries,
            how,
            HubWith(Held(inHub), Held(inHub + 1)),
            most: 100,
            new SetClock(),
            async (found, _) =>
            {
                PartitionReader reader = found.ShouldNotBeNull();
                if (goesOn)
                {
                    await ShouldGiveAsync(reader, ReadOrigin.Live, 6);
                    return;
                }
                (await ShouldThrowAsync<InvalidOperationException>(reader)).ShouldBeSameAs(mistake);
            }
        );
    }

    /// <summary>The files' first block waits while the hub is looked at, and the hub has another event under that number. Nobody needs the missing bytes by then, so the read ends as it would without the failure.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_TheHubsSideEndsTheStart_TheStrategysFailureChangesNothing(bool isAtACheckpoint)
    {
        (StoredEntry[] entries, PartitionRead how) = Breaking(
            ["7"],
            broken: 0,
            isAtACheckpoint ? Resume(5) : new Start.Earliest(),
            new InvalidOperationException("the program's mistake")
        );
        HubStandIn hub = HubWith(Held(7, later: 500));

        await StoredPartition.JoinAsync(entries, how, hub, most: 100, new SetClock(), async (found, _) =>
        {
            PartitionReader reader = found.ShouldNotBeNull();
            await ShouldGiveGapAsync(
                reader,
                new Gap(GapReason.PositionMismatch, isAtACheckpoint ? Position(5) : null, NextFound: null)
            );
            PartitionFailure failure = await ShouldFailAsync(reader);
            (failure.Beginnings is not null, failure.Histories is not null).ShouldBe(
                (!isAtACheckpoint, isAtACheckpoint)
            );
        });
    }
}
