using Shouldly;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Storage;
using Spruit.EventHubs.Tests.Reading;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>
/// The time that a search for a start shares, once a request has failed (decision 0130, points 8 to 10). In all of these, the read is to begin with event 1. It looks at three
/// files from the last one back. In most, the request for the last one fails.
/// </summary>
public sealed class StorageSearchTests
{
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan s_part = TimeSpan.FromSeconds(20);

    /// <summary>What the test does with the request of this number, from one on.</summary>
    private delegate ServerAnswer? Does(int number, SetClock clock);

    /// <summary>One try for each request, or a wait that the test names. It writes down how long the request had left after a failure.</summary>
    internal sealed class Asked(Func<int, TimeSpan?>? wait = null) : IRetryStrategy
    {
        private int _ended;

        public List<TimeSpan?> Left { get; } = [];

        /// <summary>Runs when a request has ended, with its number.</summary>
        public Action<int>? InEnded { get; init; }

        public TimeSpan? WaitBefore(RetryContext next)
        {
            if (next.FailedTries == 0)
            {
                return TimeSpan.Zero;
            }
            Left.Add(next.TimeLeft);
            return wait?.Invoke(Left.Count);
        }

        public void Ended(RetryContext what, TryResult result) => InEnded?.Invoke(++_ended);
    }

    /// <summary>What came of a read.</summary>
    private sealed record Came(List<long> Numbers, StorageFilesFailure? Failure, int Requests);

    private static ServerAnswer Fails => StoredPartition.Refusal(503, "ServerBusy");

    private static async Task<Came> ReadAsync(
        StoredEntry[] entries,
        SetClock clock,
        IRetryStrategy strategy,
        Does does,
        TimeSpan? limit,
        int part = StorageFileReader.PartBytes
    )
    {
        int asked = 0;
        List<long> numbers = [];
        StorageFilesFailure? failure = null;
        IReadOnlyList<ServerRequest> requests = await StoredPartition.ReadAsync(
            entries,
            new PartitionRead
            {
                Start = new Start.AtNumber(1),
                Limit = limit,
                Clock = clock,
                Strategy = strategy,
                Part = part,
                Answer = (_, _) => does(++asked, clock),
            },
            async reader =>
            {
                PartitionItem item;
                while ((item = await reader.ReadAsync()) is PartitionItem.Events or PartitionItem.Gap)
                {
                    item.ShouldBe(PartitionItem.Events);
                    numbers.AddRange(reader.Events.Select(one => one.SequenceNumber));
                }
                failure = reader.Failure;
            }
        );
        return new Came(numbers, failure, requests.Count);
    }

    /// <summary>
    /// The second request fails after 20 seconds. The third one, for the first file, has the 40 that are left: that failure has not started the time anew. The first file then
    /// answers, and the search is over. So the request for the second file has 60 seconds of its own again. The third request can also be the question what an entry is.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_RequestsFailInTheSearch_TheyShareOneLimitUntilItIsOver(bool isTheQuestion)
    {
        Asked strategy = new();
        StoredEntry[] entries = StorageFilesReaderTests.EntriesOf("1 2", "3 4", "5 6");
        entries[0] = isTheQuestion ? entries[0] with { State = EntryState.NoLength } : entries[0];
        // The question and the part, or the part alone.
        int good = isTheQuestion ? 5 : 4;

        Came came = await ReadAsync(
            entries,
            new SetClock(),
            strategy,
            (number, clock) =>
            {
                if (number == 2)
                {
                    clock.Advance(s_part);
                }
                return number >= 4 && number <= good ? null : Fails;
            },
            s_limit
        );

        strategy.Left.ShouldBe([s_limit, s_limit - s_part, s_limit - s_part, s_limit]);
        came.Numbers.ShouldBe([1, 2]);
        came.Failure.ShouldNotBeNull().FileName.ShouldBe(StoredPartition.NameAt(1));
    }

    /// <summary>A file that is gone is no failed request, so it starts no time. The first request that fails does, and it comes 20 seconds later.</summary>
    [Fact]
    public async Task ReadAsync_AFileIsGoneBeforeARequestFails_TheTimeBeginsWithTheRequest()
    {
        Asked strategy = new();
        StoredEntry[] entries = StorageFilesReaderTests.EntriesOf("1 2", "3 4", "5 6");
        entries[2] = entries[2] with { State = EntryState.Gone };

        await ReadAsync(
            entries,
            new SetClock(),
            strategy,
            (number, clock) =>
            {
                if (number == 2)
                {
                    clock.Advance(s_part);
                }
                return number is 2 or 3 ? Fails : null;
            },
            s_limit
        );

        strategy.Left.ShouldBe([s_limit - s_part, s_limit]);
    }

    /// <summary>The strategy grants a wait that fits into a limit of its own, but not into what is left. That request ends, and the search goes on in the time that is left.</summary>
    [Fact]
    public async Task ReadAsync_AWaitDoesNotFitIntoWhatIsLeft_TheSearchGoesOn()
    {
        Asked strategy = new(number => number == 3 ? s_limit - TimeSpan.FromSeconds(10) : null);

        Came came = await ReadAsync(
            StorageFilesReaderTests.EntriesOf("1 2", "3 4", "5 6"),
            new SetClock(),
            strategy,
            (number, clock) =>
            {
                if (number == 2)
                {
                    clock.Advance(s_part);
                }
                return number > 3 ? null : Fails;
            },
            s_limit
        );

        came.Failure.ShouldBeNull();
        came.Numbers.ShouldBe([1, 2, 3, 4, 5, 6]);
        came.Requests.ShouldBe(6);
    }

    /// <summary>Nor does such a request start the time anew: the next one has the same 40 seconds.</summary>
    [Fact]
    public async Task ReadAsync_AWaitDoesNotFitIntoWhatIsLeft_StartsNoNewTime()
    {
        Asked strategy = new(number => number == 3 ? s_limit - TimeSpan.FromSeconds(10) : null);

        await ReadAsync(
            StorageFilesReaderTests.EntriesOf("1 2", "3 4", "5 6"),
            new SetClock(),
            strategy,
            (number, clock) =>
            {
                if (number == 2)
                {
                    clock.Advance(s_part);
                }
                return Fails;
            },
            s_limit
        );

        TimeSpan left = s_limit - s_part;
        strategy.Left.Take(4).ShouldBe([s_limit, left, left, left]);
    }

    /// <summary>What would come next when the time is over.</summary>
    public enum NextRequest
    {
        /// <summary>The first part of the next file.</summary>
        File,

        /// <summary>The question whether an entry is a folder.</summary>
        Question,

        /// <summary>Another part of the same file.</summary>
        Part,
    }

    /// <summary>
    /// The time is over just when the second request has ended. That one has worked, and the search still needs an earlier file. No third one goes out, whatever it would be for,
    /// and the error is that of the first one.
    /// </summary>
    [Theory]
    [InlineData(NextRequest.File)]
    [InlineData(NextRequest.Question)]
    [InlineData(NextRequest.Part)]
    public async Task ReadAsync_TheTimeIsOverBetweenTwoRequests_NoFurtherOneGoesOut(NextRequest next)
    {
        SetClock clock = new();
        StoredEntry[] entries = StorageFilesReaderTests.EntriesOf("1 2", "3 4", "5 6");
        if (next is NextRequest.Question)
        {
            entries[0] = entries[0] with { State = EntryState.NoLength };
        }

        Came came = await ReadAsync(
            entries,
            clock,
            new Asked
            {
                InEnded = number =>
                {
                    if (number == 2)
                    {
                        clock.Advance(s_limit);
                    }
                },
            },
            (number, _) => number == 1 ? Fails : null,
            s_limit,
            next is NextRequest.Part ? 300 : StorageFileReader.PartBytes
        );

        came.Requests.ShouldBe(2);
        came.Numbers.ShouldBeEmpty();
        StorageFilesFailure failure = came.Failure.ShouldNotBeNull();
        (failure.Kind, failure.FileName).ShouldBe((FileFailureKind.RequestFailed, entries[2].Name));
        failure.Request.ShouldNotBeNull().End.Reason.ShouldNotBe(RequestEndReason.TimeIsUp);
    }

    /// <summary>The second request is cut short by the time that is over. The error is still that of the first one.</summary>
    [Fact]
    public async Task ReadAsync_TheTimeEndsARequest_TheFirstErrorComesOut()
    {
        StoredEntry[] entries = StorageFilesReaderTests.EntriesOf("1 2", "3 4", "5 6");

        Came came = await ReadAsync(
            entries,
            new SetClock(),
            new Asked(),
            (number, clock) =>
            {
                if (number == 1)
                {
                    return Fails;
                }
                clock.Advance(s_limit);
                return ServerAnswer.Of(503) with
                {
                    Before = () =>
                        Task.Delay(
                            Timeout.InfiniteTimeSpan,
                            TimeProvider.System,
                            TestContext.Current.CancellationToken
                        ),
                };
            },
            s_limit
        );

        came.Requests.ShouldBe(2);
        StorageFilesFailure failure = came.Failure.ShouldNotBeNull();
        failure.FileName.ShouldBe(entries[2].Name);
        failure.Request.ShouldNotBeNull().End.Reason.ShouldNotBe(RequestEndReason.TimeIsUp);
    }

    /// <summary>Without a limit for a request, the search has none either.</summary>
    [Fact]
    public async Task ReadAsync_TheProgramHasSetNoLimit_TheSearchHasNone()
    {
        SetClock clock = new();

        Came came = await ReadAsync(
            StorageFilesReaderTests.EntriesOf("1 2", "3 4", "5 6"),
            clock,
            new Asked { InEnded = _ => clock.Advance(TimeSpan.FromDays(300)) },
            (number, _) => number == 1 ? Fails : null,
            limit: null
        );

        came.Failure.ShouldBeNull();
        came.Numbers.ShouldBe([1, 2, 3, 4, 5, 6]);
    }
}
