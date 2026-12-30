using System.Text.Json.Nodes;
using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Storage;
using Spruit.EventHubs.Tests.Reading;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>
/// The lists in <c>testdata/partition-lists/</c>, read from our own server in place of storage. In some of them, requests fail.
/// </summary>
public sealed class StorageListTests
{
    /// <summary>So many lists that differ are shown.</summary>
    private const int Shown = 5;

    /// <summary>A row stays below so many connections. It has thousands of lists, and one for each request can use up the ports that Windows has for this.</summary>
    private const int MostConnections = 1_000;

    /// <summary>The limit of one request, and so the time that a search shares after a failure. The clock stands still, but for where a list says that the time is over.</summary>
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(60);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("lists.jsonl", 6_865)]
    [InlineData("failed-requests.jsonl", 4_942)]
    public async Task ReadAsync_EachSmallList_GivesItsWholeStream(string file, int atLeast)
    {
        int read = 0;
        List<string> differ = [];
        await using PartitionServer server = new();
        string path = Path.Combine(AppContext.BaseDirectory, "testdata", "partition-lists", file);
        await foreach (string line in File.ReadLinesAsync(path, Cancel))
        {
            JsonObject list = JsonNode.Parse(line).ShouldNotBeNull().AsObject();
            read++;
            JsonObject given = await PlayAsync(server, list);
            if (
                !JsonNode.DeepEquals(given["items"], SmallListTests.Of(list, "items"))
                || !JsonNode.DeepEquals(given["end"], SmallListTests.Of(list, "end"))
            )
            {
                differ.Add($"{line}\n  gives {given.ToJsonString()}");
            }
        }
        differ.Count.ShouldBe(0, string.Join('\n', differ.Take(Shown)));
        read.ShouldBeGreaterThanOrEqualTo(atLeast);
        server.Connections.ShouldBeLessThan(MostConnections);
    }

    /// <summary>What storage does with each request for one file. Null for a file that answers at once.</summary>
    private sealed class Row(JsonArray? answers)
    {
        private int _asked;

        /// <summary>Whether the next request fails. Once one has worked, all do.</summary>
        public bool Fails()
        {
            if (answers is null || answers[_asked] is null)
            {
                return false;
            }
            // The last one counts for all that follow.
            _asked = Math.Min(_asked + 1, answers.Count - 1);
            return true;
        }
    }

    private static async Task<JsonObject> PlayAsync(PartitionServer server, JsonObject list)
    {
        JsonNode[] files = [.. SmallListTests.Of(list, "files").AsArray().Select(one => one.ShouldNotBeNull())];
        StoredEntry[] entries = [.. files.Select((one, index) => EntryOf(SmallListTests.FileOf(one), index))];
        Row[] rows = [.. files.Select(one => new Row(one["fails"]?.AsArray()))];
        // If the listing said so, no request would go out, and none could fail.
        StoredEntry[] listed =
        [
            .. entries.Select(
                (one, index) => files[index]["fails"] is null ? one : one with { State = WithoutArchive(one.State) }
            ),
        ];
        Start start = SmallListTests.StartOf(SmallListTests.Of(list, "start").AsObject());
        int? timeOver = TimeOverIn(list);
        SetClock clock = new();
        bool hasFailed = false;
        JsonArray items = [];
        JsonObject end = [];

        ServerAnswer? Answer(string name, ServerRequest request)
        {
            int place = PlaceOf(name, entries);
            if (hasFailed && place == timeOver)
            {
                // The time is over before this request has an answer.
                clock.Advance(s_limit);
                return ServerAnswer.Of(503) with
                {
                    Before = () => Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, Cancel),
                };
            }
            if (rows[place].Fails())
            {
                hasFailed = true;
                return StoredPartition.Refusal(503, "ServerBusy");
            }
            return entries[place].State is EntryState.Archived ? StoredPartition.Refusal(409, "BlobArchived") : null;
        }

        await StoredPartition.ReadAsync(
            server,
            listed,
            new PartitionRead
            {
                Start = start,
                Limits = SmallFile.Limits,
                Limit = s_limit,
                Clock = clock,
                Answer = Answer,
            },
            async reader =>
            {
                try
                {
                    PartitionItem item;
                    while ((item = await reader.ReadAsync()) is PartitionItem.Events or PartitionItem.Gap)
                    {
                        JsonNode[] more =
                            item is PartitionItem.Gap
                                ? [SmallListTests.Written(reader.Gap)]
                                : [.. reader.Events.Select(SmallListTests.Written)];
                        more.ShouldNotBeEmpty();
                        foreach (JsonNode one in more)
                        {
                            items.Add(one);
                        }
                    }
                    end = reader.Failure is { } failure
                        ? Written(failure, entries, start)
                        : new JsonObject { ["error"] = null };
                }
                catch (CaptureFormatException error)
                {
                    end = SmallListTests.Written(error, PlaceOf(error.FileName, entries));
                }
            }
        );
        return new JsonObject { ["items"] = items, ["end"] = end };
    }

    private static EntryState WithoutArchive(EntryState state) =>
        state is EntryState.Archived ? EntryState.Sound : state;

    /// <summary>
    /// The file at which the time of the search is over. A list can also name one that the read comes to only behind the search, and there the time does nothing. From outside,
    /// nobody sees whether the search is over. But if the time ends it, the read has no item and the error of a request, so any other list is played without. That each request
    /// behind the search has a limit of its own again is for <see cref="StorageSearchTests"/>.
    /// </summary>
    private static int? TimeOverIn(JsonObject list) =>
        SmallListTests.Of(list, "items").AsArray().Count == 0
        && string.Equals((string?)SmallListTests.Of(list, "end")["error"], "request-failed", StringComparison.Ordinal)
            ? (int?)list["time_over"]
            : null;

    private static StoredEntry EntryOf(SmallFile file, int index)
    {
        EntryState state = file.Fault switch
        {
            SmallFault.FileGone => EntryState.Gone,
            SmallFault.FileChanged => EntryState.Changed,
            SmallFault.FileInArchiveTier => EntryState.Archived,
            _ => EntryState.Sound,
        };
        // Of a file that can't be had, the listing still says that it has bytes.
        return new StoredEntry(StoredPartition.NameAt(index), state is EntryState.Sound ? file.Bytes() : [0], state);
    }

    private static int PlaceOf(string? name, StoredEntry[] entries) =>
        entries.Index().Single(one => one.Item.IsNamed(name.ShouldNotBeNull())).Index;

    private static JsonObject Written(StorageFilesFailure failure, StoredEntry[] entries, Start start)
    {
        if (failure.Files?.Mismatch is { } mismatch)
        {
            mismatch.Expected.ShouldBe(start.ShouldBeOfType<Start.Resume>().Event);
            (EventPosition position, string offset) = (mismatch.Found.Position, mismatch.Found.Offset);
            return new JsonObject
            {
                ["last_given"] = failure.LastSequenceNumber,
                ["error"] = "position-mismatch",
                ["other_event"] = new JsonArray(
                    position.SequenceNumber,
                    position.EnqueuedTime.ToUnixTimeMilliseconds(),
                    offset
                ),
            };
        }
        if (failure.Files is { } search)
        {
            search.UnreadCount.ShouldBe(search.UnreadFiles.Count);
            return new JsonObject
            {
                ["last_given"] = failure.LastSequenceNumber,
                ["error"] = "offset-not-found",
                ["unread"] = new JsonArray([.. search.UnreadFiles.Select(name => (JsonNode)PlaceOf(name, entries))]),
                ["other_number"] = search.OtherNumber,
            };
        }
        return new JsonObject
        {
            ["last_given"] = failure.LastSequenceNumber,
            ["error"] =
                failure.Obstacle is FileObstacle.InArchiveTier || failure.Request?.Fault is AnswerFault.InArchiveTier
                    ? "file-in-archive-tier"
                : failure.Kind is FileFailureKind.Changed or FileFailureKind.Gone
                    ? $"file-{SmallListTests.NameOf(failure.Kind.Value)}"
                : failure.Kind is FileFailureKind.RequestFailed ? "request-failed"
                : $"{failure.Kind}",
            ["file"] = PlaceOf(failure.FileName, entries),
            ["event"] = null,
            ["new_start"] = failure.NewStart,
        };
    }
}
