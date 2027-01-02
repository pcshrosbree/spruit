using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tests.Events;
using Spruit.EventHubs.Tests.Reading;
using Spruit.EventHubs.Tests.Storage;
using Xunit;

#pragma warning disable VSTHRD003 // The tests start the read, do something else meanwhile, and wait for it only then.

namespace Spruit.EventHubs.Tests.Live;

/// <summary>
/// The shared live cases (<c>testdata/live</c>) that need the hub alone, as whole streams: from the stand-in, and once more over AMQP through the real
/// receiver. The stand-in also answers how far the partition goes.
/// </summary>
public sealed class LiveCaseTests
{
    /// <summary>So that cases cannot get lost. There can be more, and each is read.</summary>
    private const int AtLeast = 96;

    internal const int MostEntries = 16_384;

    /// <summary>The step in which the open receiver ends, and events come while none is open.</summary>
    internal const string Breaks = "link_breaks";

    /// <summary>Beside events that come, or a break: the hub has removed its oldest ones up to this number before the open receiver, or the next one, gives anything.</summary>
    internal const string AgesOut = "ages_out";

    /// <summary>The step in which nothing happens until one of the reader's set times is over.</summary>
    private const string TimeRunsOut = "time_runs_out";

    private static readonly TimeSpan s_answerTime = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan s_silence = TimeSpan.FromMinutes(1);

    internal static readonly string s_root = Path.Combine(AppContext.BaseDirectory, "testdata", "live");

    public static TheoryData<string> Cases() =>
        [
            .. Directory
                .EnumerateDirectories(s_root)
                .Where(static folder => IsForTheHubAlone(JsonOf(folder, "case.json")))
                .Select(static folder => Path.GetFileName(folder))
                .Order(StringComparer.Ordinal),
        ];

    private static bool IsForTheHubAlone(JsonElement question) => !question.TryGetProperty("files", out _);

    internal static string NameOfStart(JsonElement question)
    {
        JsonElement start = question.GetProperty("start");
        return start.ValueKind is JsonValueKind.String ? $"{start}" : OnlyOneOf(start).Name;
    }

    private static JsonProperty OnlyOneOf(JsonElement start)
    {
        using JsonElement.ObjectEnumerator properties = start.EnumerateObject();
        return properties.Single();
    }

    internal static IEnumerable<JsonElement> ItemsOf(JsonElement list) =>
        Enumerable.Range(0, list.GetArrayLength()).Select(index => list[index]);

    internal static JsonElement JsonOf(string folder, string file)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, file)));
        return document.RootElement.Clone();
    }

    internal static Start StartOf(JsonElement question)
    {
        JsonElement start = question.GetProperty("start");
        JsonElement value = start.ValueKind is JsonValueKind.String ? default : OnlyOneOf(start).Value;
        return NameOfStart(question) switch
        {
            "earliest" => new Start.Earliest(),
            "newest" => new Start.Newest(),
            "at_sequence_number" => new Start.AtNumber(value.GetInt64()),
            "after_sequence_number" => new Start.AtNumber(value.GetInt64() + 1),
            "at_time" => new Start.AtTime(TimeOf($"{value}")),
            "at_offset" => AtOffsetOf(value),
            "after_offset" when AtOffsetOf(value) is var (offset, number) => new Start.AfterOffset(offset, number),
            // Only an event that the program has had gives a merge time.
            "after_event" => new Start.Resume(
                ReferenceOf(value),
                false,
                TimeOf($"{value.GetProperty("merge_time")}"),
                false
            ),
            "after_undelivered_event" => new Start.Resume(ReferenceOf(value), false, null, false),
            "at_event" => new Start.Resume(ReferenceOf(value), true, null, false),
            string other => throw new InvalidDataException(other),
        };
    }

    private static Start.AtOffset AtOffsetOf(JsonElement value) =>
        value.ValueKind is JsonValueKind.Object
            ? new($"{value.GetProperty("offset")}", value.GetProperty("seq").GetInt64())
            : new($"{value}");

    internal static Reference ReferenceOf(JsonElement found) =>
        new(
            new EventPosition(found.GetProperty("seq").GetInt64(), TimeOf($"{found.GetProperty("enqueued")}")),
            $"{found.GetProperty("offset")}"
        );

    private static DateTimeOffset TimeOf(string text) =>
        DateTimeOffset.ParseExact(
            text,
            "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal
        );

    /// <summary>The events of the case as the hub has them, in order.</summary>
    internal static HeldEvent[] EventsOf(string folder)
    {
        JsonElement written = JsonOf(folder, "events.json");
        Dictionary<long, (string Offset, DateTimeOffset Time)> known = [];
        foreach (string list in new[] { "events", "other_events" })
        {
            if (written.TryGetProperty(list, out JsonElement events))
            {
                foreach (JsonElement one in ItemsOf(events))
                {
                    known[one.GetProperty("seq").GetInt64()] = (
                        $"{one.GetProperty("offset")}",
                        TimeOf($"{one.GetProperty("enqueued")}")
                    );
                }
            }
        }
        return
        [
            .. File.ReadLines(Path.Combine(folder, "messages.jsonl"))
                .Select(static line => JsonNode.Parse(line).ShouldNotBeNull())
                .Select(line => ((long)line["seq"]!, (string)line["hex"]!)) // Each line has both.
                .OrderBy(static one => one.Item1)
                .Select(one => new HeldEvent(
                    one.Item1,
                    known[one.Item1].Offset,
                    Convert.FromHexString(one.Item2),
                    known[one.Item1].Time
                )),
        ];
    }

    [Fact]
    public void Cases_Shared_AreNotFewerThanExpected() => Cases().Count.ShouldBeGreaterThanOrEqualTo(AtLeast);

    /// <summary>Once with a hub that gives one event at a time, and once with one that gives all it has.</summary>
    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Read_LiveCase_GivesItsExpectedStream(string name)
    {
        foreach (int most in new[] { 1, 100 })
        {
            HubStandIn hub = new();
            // The reader waits, and nothing is there for it.
            await RunAsync(
                name,
                hub,
                hub,
                static () => Task.CompletedTask,
                arrive =>
                {
                    hub.BreakAnd(arrive);
                    return Task.CompletedTask;
                },
                () => hub.OpenCalls == 1,
                most
            );
            hub.OpenReceivers.ShouldBe(0);
        }
    }

    /// <summary>
    /// The same from the frames on. How the events are divided, the connection decides.
    /// </summary>
    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Read_LiveCaseOverAmqp_GivesItsExpectedStream(string name)
    {
        HubStandIn hub = new();
        await using AmqpLine line = new(hub);
        await RunAsync(
            name,
            hub,
            line,
            () => line.Last.SendAsync(),
            async arrive =>
            {
                // Something has come on the receiver, so the reader has it open.
                await SignInStage.UntilAsync(() => line.Openings == 1 && line.Last.Sent > 0);
                await SignInStage.SoonAsync(line.Last.HasArrivedAsync());
                // The hub has them now, and the old connection doesn't get them any more.
                arrive();
                await SignInStage.SoonAsync(line.Last.BreakAsync());
            },
            // By then the reader has asked how far the partition goes, if its start needs that. Else the next step could change the answer.
            () => line.IsAtRest,
            most: 100
        );
    }

    private static async Task RunAsync(
        string name,
        HubStandIn hub,
        IHubConnector connector,
        Func<Task> hasArrived,
        Func<Action, Task> breakAnd,
        Func<bool> isAtRest,
        int most
    )
    {
        string folder = Path.Combine(s_root, name);
        JsonElement question = JsonOf(folder, "case.json");
        HeldEvent[] events = EventsOf(folder);
        JsonElement holds = question.GetProperty("hub").GetProperty("holds");
        long newest = question.GetProperty("hub").GetProperty("last_given").GetInt64();
        hub.Partition().Arrive([.. events.Where(one => one.Number <= newest)]);
        hub.Partition().AgeOut(holds.ValueKind is JsonValueKind.Null ? newest : holds[0].GetInt64() - 1);
        hub.Partition().Brings = NumberIn(question.GetProperty("hub"), "brings");
        ReceiverRequest request = new(
            "example.servicebus.windows.net",
            "hub",
            "$Default",
            "0",
            HubPlace.Beginning,
            new WaitingLimits(most, long.MaxValue)
        );
        SetClock clock = new();
        HubReader reader = new(
            new HubAccess(connector, OneMoreTry(), Limit: null, new StorageMemory(), clock, hub)
            {
                Silence = new SilenceTime(s_silence, static () => 0),
            },
            request,
            StartOf(question),
            MostEntries,
            s_answerTime
        );
        List<JsonNode> lines = [];
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        // With one message at a time, the step goes in front. With more, nobody asks for it.
        Task reading = ReadAllAsync(reader, lines, question, most == 1 ? hub : null, stop.Token);

        Queue<JsonElement> steps = new(ItemsOf(question.GetProperty("steps")));
        foreach (JsonElement atRest in ItemsOf(question.GetProperty("lines_at_rest")))
        {
            int wanted = atRest.GetInt32();
            await SignInStage.UntilAsync(() => (CountOf(lines) >= wanted && isAtRest()) || reading.IsCompleted);
            CountOf(lines).ShouldBe(wanted, $"{reader.Failure}");
            if (!steps.TryDequeue(out JsonElement step))
            {
                break;
            }
            if (step.TryGetProperty(TimeRunsOut, out JsonElement time))
            {
                await RunOutAsync(clock, hub, reader, $"{time}", reading);
            }
            else if (IsAgeing(step, out long aged))
            {
                hub.Partition().AgeOut(aged);
            }
            else
            {
                bool isBreak = step.TryGetProperty(Breaks, out JsonElement last);
                long upTo = (isBreak ? last : step.GetProperty("arrives")).GetInt64();
                HeldEvent[] next = [.. events.Where(one => one.Number > newest && one.Number <= upTo)];
                long gone = step.TryGetProperty(AgesOut, out JsonElement number) ? number.GetInt64() : -1;
                newest = upTo;
                if (isBreak)
                {
                    int openings = 0;
                    await breakAnd(() =>
                    {
                        // The receiver that ends is one of them.
                        openings = hub.Openings.Count;
                        hub.Partition().ArriveAndAgeOut(gone, next);
                    });
                    // The stream would be the same without a break. So the reader has to ask for another receiver.
                    await SignInStage.UntilAsync(() => hub.Openings.Count > openings || reading.IsCompleted);
                }
                else
                {
                    hub.Partition().Step(gone, NumberIn(step, "loses"), NumberIn(step, "brings"), next);
                    await hasArrived();
                }
            }
        }
        string[] expected = await File.ReadAllLinesAsync(Path.Combine(folder, "expected.jsonl"), stop.Token);
        if (JsonNode.Parse(expected[^1])?["end"] is null)
        {
            // It waits for more, and nothing but the program ends it.
            reading.IsCompleted.ShouldBeFalse();
            await stop.CancelAsync();
        }
        await SignInStage.SoonAsync(reading);
        if (reader.Failure is null)
        {
            // After a failure, it has closed its receiver by itself.
            reader.Close();
        }

        SwitchCaseTests.ShouldBe(lines, folder);
        CheckFailure(reader.Failure, question, lines);
        FirstCheckpoints.ShouldBe(reader.FirstCheckpoint, StartOf(question), FirstCheckpoints.Of(question, StartOf));
    }

    /// <summary>Moves the clock until the reader has asked the hub, and until a new receiver has had its time if the reader opens one.</summary>
    private static async Task RunOutAsync(SetClock clock, HubStandIn hub, HubReader reader, string time, Task reading)
    {
        // An opening over a connection takes a while, and has a time of its own.
        await SignInStage.UntilAsync(() => reader.LastTrouble is null || reading.IsCompleted);
        (int asked, int opened) = (hub.Questions, hub.Openings.Count);
        if (string.Equals(time, "answer-time", StringComparison.Ordinal))
        {
            await WaitsForAsync(s_answerTime);
            clock.Advance(s_answerTime);
            await SignInStage.UntilAsync(() => hub.Questions > asked || reading.IsCompleted);
            // Less than the half minute after which the connection counts as repaired. By then, the answer has been heard.
            await WaitsForAsync(LastingReceiver.RepairedAfter - s_answerTime);
            return;
        }
        time.ShouldBe("silence-of-the-live-link");
        TimeSpan latest = Now() + (2 * s_silence);
        while (true)
        {
            // The question sets a timer too, just before it is asked. To move the clock for that one would cut into the next silence.
            TimeSpan? next = null;
            await SignInStage.UntilAsync(() =>
                hub.Questions > asked
                || reading.IsCompleted
                || ((next = clock.Next) is { } time && time != s_answerTime)
            );
            if (hub.Questions > asked || reading.IsCompleted)
            {
                break;
            }
            clock.Advance(next.GetValueOrDefault());
            Now().ShouldBeLessThanOrEqualTo(latest, "the reader has to ask after its silence");
        }
        await SignInStage.UntilAsync(() =>
            hub.Openings.Count > opened || clock.WaitsFor(Now() + s_silence) || reading.IsCompleted
        );
        if (hub.Openings.Count > opened)
        {
            await WaitsForAsync(s_answerTime);
            clock.Advance(s_answerTime);
        }

        TimeSpan Now() => TimeSpan.FromTicks(clock.GetTimestamp());
        Task WaitsForAsync(TimeSpan left) =>
            SignInStage.UntilAsync(() => clock.WaitsFor(Now() + left) || reading.IsCompleted);
    }

    /// <summary>A number that a case or a step can have. Null if it doesn't have it.</summary>
    internal static long? NumberIn(JsonElement from, string name) =>
        from.TryGetProperty(name, out JsonElement number) ? number.GetInt64() : null;

    /// <summary>The step names nothing but events that the hub removes.</summary>
    private static bool IsAgeing(JsonElement step, out long upTo)
    {
        bool isOnly = !step.TryGetProperty(Breaks, out _) && !step.TryGetProperty("arrives", out _);
        upTo = isOnly ? step.GetProperty(AgesOut).GetInt64() : -1;
        return isOnly;
    }

    /// <summary>A break before anything new has come counts as a failed try, and the one behind it succeeds. It waits for no time, so no test has to move a clock for it.</summary>
    internal static CountedTries OneMoreTry() => new(most: 2);

    internal static int CountOf(List<JsonNode> lines)
    {
        lock (lines)
        {
            return lines.Count;
        }
    }

    /// <summary>The step in front of the first item. At every start but the newest event, it waits for nothing and asks nobody.</summary>
    /// <returns>False if the read has ended there.</returns>
    private static async Task<bool> FindFirstAsync(
        HubReader reader,
        JsonElement question,
        HubStandIn hub,
        CancellationToken stop
    )
    {
        Start start = StartOf(question);
        ValueTask<bool> step = reader.FindFirstCheckpointAsync(stop);
        bool isThere = step.IsCompleted;
        if (!await step)
        {
            return false;
        }
        (isThere || start is Start.Newest).ShouldBeTrue("only the newest event has to be asked for");
        (hub.Openings.Count, hub.Questions > 0).ShouldBe((0, start is Start.Newest));
        FirstCheckpoints.ShouldBeKnown(reader.FirstCheckpoint, start, FirstCheckpoints.Of(question, StartOf));
        return true;
    }

    /// <param name="reader">The reader.</param>
    /// <param name="lines">Get what comes.</param>
    /// <param name="question">The case.</param>
    /// <param name="stepsAt">The hub, if the step goes in front of the first item. Null if nobody asks for it.</param>
    /// <param name="stop">Ends the read.</param>
    private static async Task ReadAllAsync(
        HubReader reader,
        List<JsonNode> lines,
        JsonElement question,
        HubStandIn? stepsAt,
        CancellationToken stop
    )
    {
        bool includeOffset = question.GetProperty("include_offset").GetBoolean();
        bool goesOn = stepsAt is null || await FindFirstAsync(reader, question, stepsAt, stop);
        while (true)
        {
            PartitionItem item;
            try
            {
                item = goesOn ? await reader.ReadAsync(stop) : PartitionItem.Failed;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            lock (lines)
            {
                switch (item)
                {
                    case PartitionItem.Events:
                        reader.Events.ShouldNotBeEmpty();
                        lines.AddRange(CheckpointLines.Of(reader.Events, one => Written(one, includeOffset)));
                        break;
                    case PartitionItem.Gap:
                        lines.Add(Written(reader.Gap));
                        break;
                    default:
                        item.ShouldBe(PartitionItem.Failed);
                        lines.Add(CanonicalForm.End(NameOf(reader.Failure.ShouldNotBeNull())));
                        break;
                }
            }
            if (item is PartitionItem.Failed)
            {
                (await reader.ReadAsync(stop)).ShouldBe(PartitionItem.End, "nothing comes after the end");
                return;
            }
        }
    }

    /// <summary>What the error of a case says beside its name.</summary>
    private static void CheckFailure(LiveFailure? failure, JsonElement question, List<JsonNode> lines)
    {
        if (failure is null)
        {
            return;
        }
        failure.LastSequenceNumber.ShouldBe(
            lines.Select(line => (long?)line["event"]?["seq"]).LastOrDefault(n => n is not null)
        );
        if (failure.Mismatch is { } mismatch)
        {
            mismatch.Expected.ShouldBe(StartOf(question).ShouldBeOfType<Start.Resume>().Event);
            mismatch.Found.ShouldBe(ReferenceOf(question.GetProperty("other_event")));
        }
        if (failure.OffsetNotFound is not null)
        {
            question.GetProperty("unread").GetArrayLength().ShouldBe(0);
            JsonElement other = question.TryGetProperty("other_number", out JsonElement number) ? number : default;
            failure.OtherNumber.ShouldBe(other.ValueKind is JsonValueKind.Number ? other.GetInt64() : null);
        }
    }

    internal static string NameOf(LiveFailure failure) =>
        failure switch
        {
            { Mismatch: not null } => "position-mismatch",
            { OffsetNotFound: not null } => "offset-not-found",
            { Error.Fault: LiveFault.SequenceNumberUnusable } => "sequence-number-unusable",
            { Error.Fault: LiveFault.EnqueuedTimeUnusable } => "enqueued-time-unusable",
            { Error.Fault: LiveFault.OffsetUnusable } => "offset-unusable",
            { Error.Fault: LiveFault.SequenceNumberNotRising } => "sequence-number-not-rising",
            _ => $"{failure.Ending}",
        };

    internal static JsonObject Written(EventHubsEvent found, bool includeOffset, string origin = "live")
    {
        JsonObject line = CanonicalForm.Written(found, includeOffset);
        line["event"].ShouldNotBeNull()["origin"] = origin;
        return line;
    }

    internal static JsonObject Written(Gap gap)
    {
        JsonObject item = new()
        {
            ["last_known"] = Written(gap.LastKnown),
            ["next_found"] = Written(gap.NextFound),
            ["reason"] = gap.Reason switch
            {
                GapReason.LivePositionMissing => "live-position-missing",
                GapReason.FilesPositionMissing => "files-position-missing",
                GapReason.FilesContinuityUnproven => "files-continuity-unproven",
                GapReason.LiveContinuityUnproven => "live-continuity-unproven",
                GapReason.EventUnreadable => "event-unreadable",
                GapReason.PositionUnproven => "position-unproven",
                GapReason.PositionMismatch => "position-mismatch",
                GapReason.KnownEventMissing => "known-event-missing",
                GapReason.StartUnavailable => "start-unavailable",
                _ => throw new InvalidDataException($"{gap.Reason}"),
            },
            ["requested"] = gap.Requested,
        };
        if (gap.UnreadableEvent is not null)
        {
            item["unreadable_event"] = Written(gap.UnreadableEvent);
        }
        return new JsonObject { ["gap"] = item };
    }

    private static JsonObject? Written(EventPosition? position) =>
        position is { } known
            ? new() { ["seq"] = known.SequenceNumber, ["enqueued"] = CanonicalForm.WrittenTime(known.EnqueuedTime) }
            : null;
}
