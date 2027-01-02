using Shouldly;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Storage;
using Spruit.EventHubs.Tests.Live;
using Spruit.EventHubs.Tests.Storage;
using Xunit;
using static Spruit.EventHubs.Tests.Reading.JoinedStartTests;
using static Spruit.EventHubs.Tests.Reading.PartitionReaderTests;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// A read of files and hub starts at the number 5, and a request for a file fails for good. The reader asks for that file once more before it asks the hub (decision 0201). The shared cases
/// (<see cref="SwitchCaseTests"/>) show the plain ones. In a sketch here, <c>x:</c> stands in front of a file whose requests fail each time, and <c>once:</c> in front of one whose first request fails.
/// </summary>
public sealed class NumberAfterAFailedRequestTests
{
    private const string EachTime = "x:";
    private const string Once = "once:";
    private static readonly Start s_start = new Start.AtNumber(5);

    /// <summary>A read, and how often it has asked for each file.</summary>
    private sealed class Stage(string[] files, HubStandIn hub, IHubQuestion? question = null)
    {
        private readonly int[] _asked = new int[files.Length];
        private readonly StoredEntry[] _entries = EntriesOf([
            .. files.Select(static file => file[(file.IndexOf(':', StringComparison.Ordinal) + 1)..]),
        ]);

        public HubStandIn Hub => hub;

        public IRetryStrategy Strategy { get; init; } = new CountedTries();

        /// <summary>For each request about a file.</summary>
        public TimeSpan? Limit { get; init; }

        public SetClock Clock { get; } = new();

        /// <summary>Gets the place of the file that a request is for, and how often that has been asked for by now.</summary>
        public Action<int, int>? Asks { get; init; }

        /// <summary>The server refuses this request too.</summary>
        public Func<int, int, bool>? Refuses { get; init; }

        /// <summary>The answer for the first file breaks off behind all its blocks. The listing says that more bytes follow.</summary>
        public bool BreaksOff { get; init; }

        public int AskedFor(int file) => Volatile.Read(ref _asked[file]);

        public Task PlayAsync(Func<PartitionReader, Task> read) =>
            StoredPartition.JoinAsync(
                BreaksOff
                    ?
                    [
                        _entries[0] with
                        {
                            Bytes = StrategyInTheFilesTests.WithMore(_entries[0].Bytes),
                        },
                        .. _entries[1..],
                    ]
                    : _entries,
                new PartitionRead
                {
                    Start = s_start,
                    HubQuestion = question ?? hub,
                    Strategy = Strategy,
                    Limit = Limit,
                    Clock = Clock,
                    Answer = (name, request) => request.Query("comp") is "list" ? null : AnswerTo(name, request),
                },
                hub,
                most: 100,
                Clock,
                (reader, _) => read(reader.ShouldNotBeNull())
            );

        private ServerAnswer? AnswerTo(string name, ServerRequest request)
        {
            int file = Enumerable
                .Range(0, files.Length)
                .Single(at => string.Equals(StoredPartition.NameAt(at), name, StringComparison.Ordinal));
            int asked = Interlocked.Increment(ref _asked[file]);
            Asks?.Invoke(file, asked);
            bool fails =
                files[file].StartsWith(EachTime, StringComparison.Ordinal)
                || (asked == 1 && files[file].StartsWith(Once, StringComparison.Ordinal))
                || Refuses?.Invoke(file, asked) is true;
            return fails ? StoredPartition.Refusal(503, "ServerBusy")
                : BreaksOff && file == 0
                    ? StrategyInTheFilesTests.BreakOff(StrategyInTheFilesTests.WithMore(_entries[0].Bytes), request)
                : null;
        }

        public void ShouldNotHaveAskedTheHub() => (hub.Questions, hub.Openings.Count).ShouldBe((0, 0));
    }

    /// <summary>A hub that could give the event, and all around it.</summary>
    private static HubStandIn WholeHub => HubWith([.. Enumerable.Range(3, 7).Select(static number => Held(number))]);

    /// <summary>No gap item comes before it. How many events come with it says nothing here.</summary>
    private static async Task ShouldBeginWithFiveAsync(PartitionReader reader, ReadOrigin origin)
    {
        (await reader.ReadAsync()).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
        (reader.Origin, reader.Events[0].SequenceNumber).ShouldBe((origin, 5));
    }

    /// <summary>A file can hold the number, and has failed twice. Nobody asks the hub, although that could give the event.</summary>
    /// <param name="first">The place of the first such file. Its error comes out.</param>
    /// <param name="files">The files.</param>
    [Theory]
    [InlineData(1, "7", "x:5")]
    [InlineData(1, "3", "x:5", "7")]
    [InlineData(1, "3", "x:5")]
    // The files hold events on both sides of the number.
    [InlineData(1, "3 7", "x:5")]
    [InlineData(1, "3 | 7", "x:5")]
    [InlineData(2, "3", "7", "x:5")]
    [InlineData(1, "3 7", "x:5", "x:6")]
    [InlineData(2, "3 7", "once:8", "x:5")]
    // What is wrong with a file behind the event found says nothing yet.
    [InlineData(2, "3 7", "!Damaged", "x:5")]
    [InlineData(2, "3 7", "once:!Damaged", "x:5")]
    [InlineData(1, "3 7", "x:5", "!Damaged")]
    public async Task ReadAsync_AFileThatCanHoldTheNumberFailsTwice_EndsWithItsError(int first, params string[] files)
    {
        Stage stage = new(files, WholeHub);

        await stage.PlayAsync(async reader =>
        {
            PartitionFailure failure = await ShouldFailAsync(reader);

            StorageFilesFailure its = failure.Files.ShouldNotBeNull();
            (its.Kind, its.FileName).ShouldBe((FileFailureKind.RequestFailed, StoredPartition.NameAt(first)));
            failure.LastSequenceNumber.ShouldBeNull();
        });

        stage.ShouldNotHaveAskedTheHub();
        foreach (int file in Enumerable.Range(0, files.Length))
        {
            if (files[file].StartsWith(EachTime, StringComparison.Ordinal))
            {
                stage.AskedFor(file).ShouldBe(2, $"{file}");
            }
        }
    }

    /// <summary>The file holds the number, and answers the second time.</summary>
    [Theory]
    [InlineData("3 7", "once:5 6")]
    [InlineData("7", "once:5 6")]
    [InlineData("3 7", "once:4 5 6")]
    [InlineData("3 7", "x:8", "once:5 6")]
    // The event found before can't be used, and a later file rules it out.
    [InlineData("7-t", "once:5 6")]
    [InlineData("3 7-t", "once:5 6")]
    [InlineData("7-o", "x:8", "once:5 6")]
    public async Task ReadAsync_TheFileAnswersTheSecondTime_BeginsThere(params string[] files)
    {
        Stage stage = new(files, WholeHub);

        await stage.PlayAsync(static reader => ShouldBeginWithFiveAsync(reader, ReadOrigin.Files));

        stage.ShouldNotHaveAskedTheHub();
        stage.AskedFor(files.Length - 1).ShouldBe(2);
    }

    /// <summary>The files hold the number. What comes behind it is asked for when the read gets there.</summary>
    [Fact]
    public async Task ReadAsync_TheFilesHaveTheNumberInFrontOfThatFile_BeginsWithoutAskingAgain()
    {
        Stage stage = new(["3 5", "x:6"], WholeHub);

        await stage.PlayAsync(async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 5);
            stage.AskedFor(1).ShouldBe(1);

            (await ShouldFailAsync(reader)).Files.ShouldNotBeNull().FileName.ShouldBe(StoredPartition.NameAt(1));
            stage.AskedFor(1).ShouldBe(2);
        });

        stage.ShouldNotHaveAskedTheHub();
    }

    /// <summary>No file that counts has failed twice, and none has the number. So the hub is asked, as if no request had failed, and it has the event.</summary>
    [Theory]
    [InlineData("3 7", "once:8")]
    [InlineData("7", "once:8")]
    [InlineData("3 7", "once:")]
    [InlineData("x:3", "4 7")]
    [InlineData("3 7", "!Damaged")]
    [InlineData("3 7", "once:!Damaged")]
    [InlineData("7", "once:!Damaged")]
    public async Task ReadAsync_NoFileThatCountsHasFailedTwice_TheHubBegins(params string[] files)
    {
        Stage stage = new(files, WholeHub);

        await stage.PlayAsync(static reader => ShouldBeginWithFiveAsync(reader, ReadOrigin.Live));

        stage.Hub.Openings.ShouldNotBeEmpty();
        foreach (int file in Enumerable.Range(0, files.Length))
        {
            if (files[file].StartsWith(Once, StringComparison.Ordinal))
            {
                stage.AskedFor(file).ShouldBe(2, $"{file}");
            }
            else if (files[file].StartsWith(EachTime, StringComparison.Ordinal))
            {
                // A later file has ruled it out before the search came to it.
                stage.AskedFor(file).ShouldBe(0, $"{file}");
            }
        }
    }

    /// <summary>The hub holds nothing in front of the files' event, and has never named anything there. Only the files can say then whether something can be missing. With events on both sides of the number, nothing is.</summary>
    [Theory]
    [InlineData(false, "3 7", "once:8")]
    [InlineData(false, "3 7", "8")]
    [InlineData(true, "7", "once:8")]
    [InlineData(true, "7", "8")]
    public async Task ReadAsync_TheHubHasNothingInFront_TheFilesSayWhetherSomethingIsMissing(
        bool isMissing,
        params string[] files
    )
    {
        Stage stage = new(files, HubWith(Held(7), Held(8), Held(9)), Answers((7, 9), (7, 9), (7, 9)));

        await stage.PlayAsync(async reader =>
        {
            if (isMissing)
            {
                await ShouldGiveGapAsync(reader, Missing(next: 7));
            }
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7);
        });
    }

    /// <summary>The first fault in the order of the files ends the read, also if a later file has failed twice by then. Nobody asks the hub.</summary>
    /// <param name="error">The error.</param>
    /// <param name="first">The place of the file that has it.</param>
    /// <param name="files">The files.</param>
    [Theory]
    [InlineData(nameof(CaptureError.EnqueuedTimeUnusable), 0, "7-t", "x:5")]
    [InlineData(nameof(CaptureError.OffsetUnusable), 0, "7-o", "x:5")]
    [InlineData(nameof(CaptureError.EnqueuedTimeUnusable), 0, "3 7-t", "x:5")]
    [InlineData(nameof(CaptureError.EnqueuedTimeUnusable), 0, "7-t", "once:8")]
    [InlineData(nameof(CaptureError.EnqueuedTimeUnusable), 0, "7-t", "8")]
    [InlineData(null, 0, "!Damaged", "7")]
    [InlineData(null, 1, "3", "!Damaged")]
    [InlineData(null, 0, "!Damaged", "7", "x:5")]
    [InlineData(null, 1, "3", "!Damaged", "x:5")]
    public async Task ReadAsync_AFaultComesFirst_EndsWithThatAndNoGapItem(
        string? error,
        int first,
        params string[] files
    )
    {
        Stage stage = new(files, WholeHub);

        await stage.PlayAsync(async reader =>
        {
            CaptureFormatException fault = await ShouldThrowAsync<CaptureFormatException>(reader);

            fault.FileName.ShouldBe(StoredPartition.NameAt(first));
            if (error is not null)
            {
                ($"{fault.Error}", fault.SequenceNumber).ShouldBe((error, 7));
            }
        });

        stage.ShouldNotHaveAskedTheHub();
        if (files[^1].StartsWith(EachTime, StringComparison.Ordinal))
        {
            // Twice for the search. The reader also asks the file right behind the fault where a new read can start.
            stage.AskedFor(files.Length - 1).ShouldBe(first + 1 == files.Length - 1 ? 3 : 2);
        }
    }

    /// <summary>
    /// The request that brings the event without a time breaks off behind it, and the strategy throws as it hears of that. The reader still has that in hand when the other file has failed again, and so it goes before the event's error
    /// (decision 0200, point 1). It doesn't ask for the first file again.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheStrategyHasThrownBehindTheFault_EndsWithThat()
    {
        InvalidOperationException mistake = new("the program's mistake");
        Stage stage = new(["7-t", "x:5"], WholeHub)
        {
            BreaksOff = true,
            // The first request is the one for the last file.
            Strategy = new CountedTries
            {
                InEnded = ended =>
                {
                    if (ended == 2)
                    {
                        throw mistake;
                    }
                },
            },
        };

        await stage.PlayAsync(async reader =>
            (await ShouldThrowAsync<InvalidOperationException>(reader)).ShouldBeSameAs(mistake)
        );

        stage.ShouldNotHaveAskedTheHub();
        stage.AskedFor(0).ShouldBe(1);
        stage.AskedFor(1).ShouldBe(2);
    }

    /// <summary>The requests of the search share one limit, which begins with the first failure. If it is over before the search is, the error of that request ends the read (decision 0130, point 10).</summary>
    [Fact]
    public async Task ReadAsync_TheSharedLimitIsOverInTheSearch_EndsWithTheFirstFailure()
    {
        TimeSpan limit = TimeSpan.FromSeconds(60);
        SetClock? clock = null;
        Stage stage = new(["7-t", "once:5"], WholeHub)
        {
            Limit = limit,
            Asks = (file, _) =>
            {
                if (file == 0)
                {
                    clock.ShouldNotBeNull().Advance(limit);
                }
            },
        };
        clock = stage.Clock;

        await stage.PlayAsync(static async reader =>
            (await ShouldFailAsync(reader)).Files.ShouldNotBeNull().FileName.ShouldBe(StoredPartition.NameAt(1))
        );

        stage.ShouldNotHaveAskedTheHub();
        stage.AskedFor(1).ShouldBe(1);
    }

    /// <summary>The later file has answered by now, so the search is over. The file with the event is opened anew, and that request has a limit of its own again.</summary>
    [Fact]
    public async Task ReadAsync_TheSearchIsOver_TheNextRequestHasItsOwnLimit()
    {
        TimeSpan limit = TimeSpan.FromSeconds(60);
        StorageSearchTests.Asked strategy = new();
        SetClock? clock = null;
        Stage stage = new(["3 7", "once:8"], WholeHub)
        {
            Limit = limit,
            Strategy = strategy,
            Asks = (file, asked) =>
            {
                if (file == 0 && asked == 1)
                {
                    clock.ShouldNotBeNull().Advance(limit / 3);
                }
            },
            Refuses = static (file, asked) => file == 0 && asked == 2,
        };
        clock = stage.Clock;

        await stage.PlayAsync(static async reader =>
            (await ShouldFailAsync(reader)).Files.ShouldNotBeNull().FileName.ShouldBe(StoredPartition.NameAt(0))
        );

        strategy.Left.ShouldBe([limit, limit]);
    }
}
