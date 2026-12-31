using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Storage;
using Spruit.EventHubs.Tests.Events;
using Spruit.EventHubs.Tests.Live;
using Spruit.EventHubs.Tests.Storage;
using Xunit;

#pragma warning disable VSTHRD003 // The tests start the read, do something else meanwhile, and wait for it only then.

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// The shared live cases (<c>testdata/live</c>) that read files first, as whole streams. The files come from a server of our own, and the hub is a stand-in. Every
/// case of the folder is played here or in <see cref="LiveCaseTests"/>, or is named here with the reason.
/// </summary>
public sealed class SwitchCaseTests
{
    /// <summary>So that cases cannot get lost. There can be more.</summary>
    private const int AtLeast = 170;

    private const string NeedsAGapInABlock = "a gap item in the middle of a block";
    private const string NeedsAGapInAFile = "a gap item between two blocks of one file";
    private const string NeedsLiveFirst = "a read that prefers the hub";

    private const string NeedsTheFilesFirst =
        "a look into the files, once the hub has shown the event at the start's offset (0055, point 11)";

    private static readonly string[] s_staysInTheHub =
    [
        "after-an-offset-that-hub-and-files-hold",
        "at-an-offset-that-hub-and-files-hold",
    ];

    private static readonly Dictionary<string, string> s_notPlayed = new(StringComparer.Ordinal)
    {
        ["after-an-offset-that-hub-and-files-hold"] = NeedsTheFilesFirst,
        ["at-an-offset-that-hub-and-files-hold"] = NeedsTheFilesFirst,
        ["at-an-offset-and-a-check-finds-another-event"] = NeedsAGapInAFile,
        ["at-an-offset-and-the-file-lacks-the-hubs-other-event"] = NeedsAGapInABlock,
        ["live-first-and-both-hold-the-start"] = NeedsLiveFirst,
        ["live-first-and-the-hub-lacks-the-start"] = NeedsLiveFirst,
    };

    public static TheoryData<string> Cases() =>
        [.. NamesOf(IsFilesFirstFromABuiltStart).Where(name => !s_notPlayed.ContainsKey(name))];

    private static IEnumerable<string> NamesOf(Func<JsonElement, bool> which) =>
        Directory
            .EnumerateDirectories(LiveCaseTests.s_root)
            .Where(folder => which(LiveCaseTests.JsonOf(folder, "case.json")))
            .Select(static folder => Path.GetFileName(folder))
            .Order(StringComparer.Ordinal);

    private static bool IsFilesFirstFromABuiltStart(JsonElement question) =>
        question.TryGetProperty("files", out _)
        && $"{question.GetProperty("read")}" is "files-first"
        && LiveCaseTests.NameOfStart(question)
            is "earliest"
                or "newest"
                or "at_sequence_number"
                or "after_sequence_number"
                or "at_time"
                or "at_offset"
                or "after_offset"
                or "after_event"
                or "after_undelivered_event"
                or "at_event";

    [Fact]
    public void Cases_AllOfTheFolder_ArePlayedOrNamedWithAReason()
    {
        string[] all = [.. NamesOf(static _ => true)];
        string[] played = [.. Cases().Select(row => row.Data), .. LiveCaseTests.Cases().Select(row => row.Data)];

        played.Concat(s_notPlayed.Keys).Order(StringComparer.Ordinal).ShouldBe(all);
        all.Length.ShouldBeGreaterThanOrEqualTo(AtLeast);
    }

    /// <summary>Once with a hub that gives one event at a time, and once with one that gives all it has.</summary>
    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Read_CaseWithFilesAndHub_GivesItsExpectedStream(string name)
    {
        foreach (int most in new[] { 1, 100 })
        {
            await PlayAsync(name, most);
        }
    }

    public static TheoryData<string> CasesThatStayInTheHub() => [.. s_staysInTheHub];

    /// <summary>
    /// At a start at an offset that the hub has, the read goes on in the hub, also if the files hold that event too. So it gives the events of the case, but all of them live, and no mode change. Once the reader looks
    /// into the files there, this fails, and the case has to be played as it is.
    /// </summary>
    [Theory]
    [MemberData(nameof(CasesThatStayInTheHub))]
    public async Task Read_AStartAtAnOffsetThatTheHubHas_GoesOnInTheHub(string name)
    {
        string folder = Path.Combine(LiveCaseTests.s_root, name);
        JsonElement question = LiveCaseTests.JsonOf(folder, "case.json");
        HubStandIn hub = HubOf(folder);
        List<JsonNode> lines = [];
        List<JsonNode> expected = [];
        string[] given = await File.ReadAllLinesAsync(
            Path.Combine(folder, "expected.jsonl"),
            TestContext.Current.CancellationToken
        );
        foreach (string line in given)
        {
            JsonNode node = JsonNode.Parse(line).ShouldNotBeNull();
            if (node["event"] is { } found)
            {
                found["origin"] = "live";
                expected.Add(node);
            }
        }
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        PartitionRead how = new()
        {
            Start = LiveCaseTests.StartOf(question),
            Stop = stop.Token,
            HubStrategy = LiveCaseTests.OneMoreTry(),
            HubQuestion = hub,
        };
        await StoredPartition.JoinAsync(FilesOf(folder), how, hub, most: 100, new SetClock(), async (found, _) =>
        {
            Task reading = ReadAllAsync(
                found.ShouldNotBeNull(),
                lines,
                question.GetProperty("include_offset").GetBoolean()
            );
            await SignInStage.UntilAsync(() =>
                (LiveCaseTests.CountOf(lines) >= expected.Count && hub.OpenCalls == 1) || reading.IsCompleted
            );
            await stop.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => SignInStage.SoonAsync(reading));
        });

        lines.Count.ShouldBe(expected.Count, string.Join('\n', lines));
        lines.Zip(expected).ShouldAllBe(static pair => JsonNode.DeepEquals(pair.First, pair.Second));
    }

    /// <summary>The files of a case, in the order of its list.</summary>
    internal static StoredEntry[] FilesOf(string folder) =>
        [
            .. LiveCaseTests
                .ItemsOf(LiveCaseTests.JsonOf(folder, "case.json").GetProperty("files"))
                .Select((path, index) => FileAt(index, folder, $"{path}")),
        ];

    private static StoredEntry FileAt(int index, string folder, string path) =>
        new(StoredPartition.NameAt(index), File.ReadAllBytes(Path.Combine(folder, path)));

    /// <summary>A hub that holds what the case says, as the case begins.</summary>
    private static HubStandIn HubOf(string folder)
    {
        JsonElement said = LiveCaseTests.JsonOf(folder, "case.json").GetProperty("hub");
        JsonElement holds = said.GetProperty("holds");
        long newest = said.GetProperty("last_given").GetInt64();
        bool holdsAny = holds.ValueKind is not JsonValueKind.Null;
        long oldest = holdsAny ? holds[0].GetInt64() : 0;
        HubStandIn hub = new();
        bool isAtOffset =
            LiveCaseTests.StartOf(LiveCaseTests.JsonOf(folder, "case.json")) is Start.AtOffset or Start.AfterOffset;
        // What has gone before its oldest event isn't there at all, so that each lower number counts as one that has gone. Only a start at an offset needs that event itself.
        hub.Partition()
            .Arrive([
                .. LiveCaseTests
                    .EventsOf(folder)
                    .Where(one => (isAtOffset || one.Number >= oldest) && one.Number <= newest),
            ]);
        if (isAtOffset)
        {
            hub.Partition().AgeOut(oldest - 1);
        }
        if (!holdsAny)
        {
            hub.Partition().AgeOut(newest);
        }
        return hub;
    }

    /// <summary>What an item is as lines of the canonical form.</summary>
    internal static IEnumerable<JsonNode> LinesOf(PartitionReader reader, PartitionItem item, bool includeOffset) =>
        item switch
        {
            PartitionItem.Events => reader.Events.Select(one =>
                LiveCaseTests.Written(one, includeOffset, reader.Origin is ReadOrigin.Files ? "files" : "live")
            ),
            PartitionItem.Gap => [LiveCaseTests.Written(reader.Gap)],
            PartitionItem.ModeChange => [Written(reader.ModeChange)],
            _ => throw new InvalidDataException($"{item} {reader.Failure}"),
        };

    private static JsonObject Written(ModeChange change) =>
        new()
        {
            ["mode_change"] = new JsonObject
            {
                ["from"] = change.From is ReadOrigin.Files ? "files" : "live",
                ["to"] = change.To is ReadOrigin.Files ? "files" : "live",
                ["reason"] = change.Reason switch
                {
                    ModeChangeReason.CaughtUp => "caught-up",
                    ModeChangeReason.FilesStalled => "files-stalled",
                    ModeChangeReason.LivePositionExpired => "live-position-expired",
                    _ => throw new InvalidDataException($"{change.Reason}"),
                },
                ["reference"] = change.Reference,
            },
        };

    /// <summary>The lines have to be those of the case, one by one.</summary>
    internal static void ShouldBe(List<JsonNode> lines, string folder)
    {
        string[] expected = File.ReadAllLines(Path.Combine(folder, "expected.jsonl"));
        lines.Count.ShouldBe(expected.Length, string.Join('\n', lines));
        foreach ((JsonNode line, string wanted) in lines.Zip(expected))
        {
            JsonNode.DeepEquals(line, JsonNode.Parse(wanted)).ShouldBeTrue($"{line.ToJsonString()}\n{wanted}");
        }
    }

    private static async Task PlayAsync(string name, int most)
    {
        string folder = Path.Combine(LiveCaseTests.s_root, name);
        JsonElement question = LiveCaseTests.JsonOf(folder, "case.json");
        HeldEvent[] events = LiveCaseTests.EventsOf(folder);
        long newest = question.GetProperty("hub").GetProperty("last_given").GetInt64();
        HubStandIn hub = HubOf(folder);
        List<JsonNode> lines = [];
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );

        PartitionRead how = new()
        {
            Start = LiveCaseTests.StartOf(question),
            Stop = stop.Token,
            HubStrategy = LiveCaseTests.OneMoreTry(),
            HubQuestion = hub,
        };
        SetClock clock = new();
        List<StoredEntry> files = [.. FilesOf(folder)];
        await StoredPartition.JoinAsync(files, how, hub, most, clock, async (found, _) =>
        {
            PartitionReader reader = found.ShouldNotBeNull();
            Task reading = ReadAllAsync(reader, lines, question.GetProperty("include_offset").GetBoolean());
            Queue<JsonElement> steps = new(LiveCaseTests.ItemsOf(question.GetProperty("steps")));
            // The files have stalled, and the hub has nothing for the read. It goes on listing them.
            bool waitsAtSwitch = false;
            foreach (JsonElement atRest in LiveCaseTests.ItemsOf(question.GetProperty("lines_at_rest")))
            {
                int wanted = atRest.GetInt32();
                bool asksAgain =
                    steps.TryPeek(out JsonElement coming)
                    && coming.TryGetProperty("time_runs_out", out JsonElement which)
                    && $"{which}" is "answer-time";
                // The reader waits at the hub and nothing is there for it, or it waits for its next listing or its next question.
                await SignInStage.UntilAsync(() =>
                    (
                        LiveCaseTests.CountOf(lines) >= wanted
                        && (hub.OpenCalls == 1 || WaitsInTheFiles(clock) || (asksAgain && AsksAgainLater(clock)))
                    ) || reading.IsCompleted
                );
                LiveCaseTests.CountOf(lines).ShouldBe(wanted);
                if (steps.TryDequeue(out JsonElement step))
                {
                    if (step.TryGetProperty("file_comes", out JsonElement path))
                    {
                        // The reader waits, so it doesn't look at the list now.
                        files.Add(FileAt(files.Count, folder, $"{path}"));
                        if (waitsAtSwitch)
                        {
                            await SignInStage.UntilAsync(() => RestsAtSwitch(hub, clock));
                        }
                        if (WaitsInTheFiles(clock) || waitsAtSwitch)
                        {
                            clock.Advance(StoredPartition.Wait.BetweenLists);
                        }
                    }
                    else if (step.TryGetProperty("time_runs_out", out JsonElement time))
                    {
                        void HasNothingNew()
                        {
                            reading.IsCompleted.ShouldBeFalse();
                            LiveCaseTests.CountOf(lines).ShouldBe(wanted);
                        }
                        switch ($"{time}")
                        {
                            case "silence-of-the-files":
                                await PassSilenceAsync(clock, reading, HasNothingNew);
                                waitsAtSwitch = true;
                                break;
                            case "answer-time" when waitsAtSwitch:
                                await PassAnswerTimeAtSwitchAsync(
                                    hub,
                                    clock,
                                    () => reading.IsCompleted || LiveCaseTests.CountOf(lines) > wanted,
                                    HasNothingNew
                                );
                                break;
                            case "answer-time":
                                await PassAnswerTimeAsync(clock, reading, HasNothingNew);
                                break;
                            default:
                                throw new InvalidDataException($"{time}");
                        }
                    }
                    else
                    {
                        bool isBreak = step.TryGetProperty(LiveCaseTests.Breaks, out JsonElement last);
                        long upTo =
                            isBreak ? last.GetInt64()
                            : step.TryGetProperty("arrives", out JsonElement arrives) ? arrives.GetInt64()
                            : newest;
                        HeldEvent[] next = [.. events.Where(one => one.Number > newest && one.Number <= upTo)];
                        long gone = step.TryGetProperty(LiveCaseTests.AgesOut, out JsonElement old)
                            ? old.GetInt64()
                            : -1;
                        newest = upTo;
                        if (isBreak)
                        {
                            int openings = hub.Openings.Count;
                            hub.BreakAnd(() => hub.Partition().ArriveAndAgeOut(gone, next));
                            // The stream would be the same without a break. So the reader has to ask for another receiver.
                            await SignInStage.UntilAsync(() => hub.Openings.Count > openings || reading.IsCompleted);
                        }
                        else
                        {
                            hub.Partition().ArriveAndAgeOut(gone, next);
                        }
                    }
                }
            }
            if (EndsByItself(folder))
            {
                await SignInStage.SoonAsync(reading);
                CheckFailure(reader.Failure.ShouldNotBeNull(), folder, question);
                return;
            }
            reading.IsCompleted.ShouldBeFalse();
            await stop.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => SignInStage.SoonAsync(reading));
        });

        hub.OpenReceivers.ShouldBe(0);
        ShouldBe(lines, folder);
    }

    /// <summary>
    /// Lets the silence time of the files go by, in steps that are shorter than each wait of the reader. After each one but the last, the reader rests in the files again:
    /// the hub answers its questions at once.
    /// </summary>
    private static async Task PassSilenceAsync(SetClock clock, Task reading, Action beforeTheEnd)
    {
        TimeSpan step = TimeSpan.FromSeconds(0.25);
        for (TimeSpan left = StoredPartition.Wait.Silence - step; left > TimeSpan.Zero; left -= step)
        {
            clock.Advance(step);
            await SignInStage.UntilAsync(() => WaitsInTheFiles(clock) || reading.IsCompleted);
            beforeTheEnd();
        }
        clock.Advance(step);
    }

    /// <summary>Lets the answer time go by while the reader asks the hub again and again. The hub answers at once, so the reader waits for its next question or for the end.</summary>
    private static async Task PassAnswerTimeAsync(SetClock clock, Task reading, Action beforeTheEnd)
    {
        TimeSpan step = TimeSpan.FromSeconds(0.25);
        for (TimeSpan left = StoredPartition.AnswerTime - step; left > TimeSpan.Zero; left -= step)
        {
            clock.Advance(step);
            await SignInStage.UntilAsync(() => AsksAgainLater(clock) || reading.IsCompleted);
            beforeTheEnd();
        }
        clock.Advance(step);
    }

    /// <summary>The same while a switch after a stall waits: a receiver is open and brings nothing, and the files are listed in between.</summary>
    private static async Task PassAnswerTimeAtSwitchAsync(
        HubStandIn hub,
        SetClock clock,
        Func<bool> isOver,
        Action beforeTheEnd
    )
    {
        await SignInStage.UntilAsync(() => RestsAtSwitch(hub, clock));
        TimeSpan step = TimeSpan.FromSeconds(0.25);
        for (TimeSpan left = StoredPartition.AnswerTime - step; left > TimeSpan.Zero; left -= step)
        {
            await PassAtSwitchAsync(hub, clock, isOver, step);
            beforeTheEnd();
        }
        await PassAtSwitchAsync(hub, clock, isOver, step);
    }

    /// <summary>
    /// A switch after a stall waits for its receiver. Then there are just two timers: for the next listing, and for how long that receiver may bring nothing. A test that moves the clock before both are there loses
    /// that step.
    /// </summary>
    internal static bool RestsAtSwitch(HubStandIn hub, SetClock clock) => hub.OpenCalls == 1 && clock.Waiting == 2;

    /// <summary>Lets a little time go by at a switch, and waits until it rests again or has its next item.</summary>
    /// <param name="hub">Its receivers.</param>
    /// <param name="clock">The read's clock.</param>
    /// <param name="isOver">The switch has come to its end. Then the read rests nowhere, or somewhere else.</param>
    /// <param name="step">How much time.</param>
    internal static async Task PassAtSwitchAsync(HubStandIn hub, SetClock clock, Func<bool> isOver, TimeSpan step)
    {
        int opened = hub.Openings.Count;
        TimeSpan limit = TimeSpan.FromTicks(clock.GetTimestamp()) + step + StoredPartition.AnswerTime;
        int others = clock.TimersFor(limit);
        clock.Advance(step);
        // The question's own limit is a timer too, from before the hub is asked until the answer has been taken in. A new receiver has one that ends at the same moment.
        bool IsAsking() => hub.Openings.Count == opened && clock.TimersFor(limit) > others;
        bool Rests()
        {
            // The reader can go on between two looks. If a timer has come or gone meanwhile, this was no rest.
            int made = clock.Made;
            return RestsAtSwitch(hub, clock) && !IsAsking() && RestsAtSwitch(hub, clock) && clock.Made == made;
        }
        await SignInStage.UntilAsync(() => isOver() || Rests());
    }

    /// <summary>The wait for the next question, and the answer time.</summary>
    private static bool AsksAgainLater(SetClock clock) => clock.Waiting == 2;

    /// <summary>No other time of a read is as short as the one between two listings.</summary>
    internal static bool WaitsInTheFiles(SetClock clock) =>
        clock.WaitsAtMostUntil(clock.GetElapsedTime(0) + StoredPartition.Wait.BetweenLists);

    private static async Task ReadAllAsync(PartitionReader reader, List<JsonNode> lines, bool includeOffset)
    {
        while (true)
        {
            PartitionItem item = await reader.ReadAsync();
            JsonNode[] more =
                item is PartitionItem.Failed
                    ? [CanonicalForm.End(NameOf(reader.Failure.ShouldNotBeNull()))]
                    : [.. LinesOf(reader, item, includeOffset)];
            more.ShouldNotBeEmpty();
            lock (lines)
            {
                lines.AddRange(more);
            }
            if (item is PartitionItem.Failed)
            {
                (await reader.ReadAsync()).ShouldBe(PartitionItem.Failed, "nothing comes after the end");
                return;
            }
        }
    }

    private static bool EndsByItself(string folder) =>
        JsonNode.Parse(File.ReadLines(Path.Combine(folder, "expected.jsonl")).Last())?["end"] is not null;

    private static string NameOf(PartitionFailure failure) =>
        failure.Offset is not null ? "offset-not-found"
        : failure.Beginnings is not null
        || failure.Behind is not null
        || failure.Histories is not null
        || failure.Hub?.Mismatch is not null
        || failure.Files?.Files?.Mismatch is not null
            ? "position-mismatch"
        : $"{failure}";

    /// <summary>
    /// A live read has lost its place, and files and hub show two histories. The error names the files' next event and the hub's one, or the last event and the one that shows that the numbers have begun again.
    /// </summary>
    private static void CheckLostPlace(PartitionFailure failure, string folder, Reference other)
    {
        JsonElement known = LiveCaseTests.JsonOf(folder, "events.json");
        Reference EventOf(long number) =>
            LiveCaseTests
                .ItemsOf(known.GetProperty("events"))
                .Select(LiveCaseTests.ReferenceOf)
                .Single(one => one.Position.SequenceNumber == number);
        // The gap item in front of the end names the last event.
        string gap = File.ReadAllLines(Path.Combine(folder, "expected.jsonl"))[^2];
        long last = (JsonNode.Parse(gap)?["gap"]?["last_known"]?["seq"]).ShouldNotBeNull().GetValue<long>();
        if (other.Position.SequenceNumber < last)
        {
            FilesFailure inFiles = (failure.Files?.Files).ShouldNotBeNull();
            inFiles.Mismatch.ShouldBe(new Mismatch(EventOf(last), other));
            return;
        }
        long next = known
            .GetProperty("files")
            .Deserialize<Dictionary<string, long[][]>>()
            .ShouldNotBeNull()
            .Values.SelectMany(static file => file.SelectMany(static block => block))
            .First(number => number > last);
        failure.ShouldBe(
            new PartitionFailure
            {
                Histories = new HistoriesDiffer(EventOf(next), ReadOrigin.Files, other, ReadOrigin.Live),
            }
        );
    }

    /// <summary>The error names both events: the files' own one, and the hub's as the case has it.</summary>
    private static void CheckFailure(PartitionFailure failure, string folder, JsonElement question)
    {
        Reference? other = question.TryGetProperty("other_event", out JsonElement found)
            ? LiveCaseTests.ReferenceOf(found)
            : null;
        if (failure.Offset is { } offset)
        {
            offset.Files.UnreadCount.ShouldBe(question.GetProperty("unread").GetArrayLength());
            JsonElement number = question.GetProperty("other_number");
            offset.OtherNumber.ShouldBe(number.ValueKind is JsonValueKind.Number ? number.GetInt64() : null);
            return;
        }
        if (failure is { Histories.FoundIn: ReadOrigin.Live } or { Files.Files.Mismatch: not null })
        {
            CheckLostPlace(failure, folder, other.ShouldNotBeNull());
            return;
        }
        if (LiveCaseTests.StartOf(question) is Start.Resume resume)
        {
            Reference another = other.ShouldNotBeNull();
            if (failure.Hub is { } inHubAlone)
            {
                inHubAlone.Mismatch.ShouldBe(new Mismatch(resume.Event, another));
                // Nothing has come out.
                failure.LastSequenceNumber.ShouldBeNull();
                return;
            }
            failure.ShouldBe(
                new PartitionFailure
                {
                    Histories = new HistoriesDiffer(resume.Event, KnownIn: null, another, ReadOrigin.Files),
                }
            );
            return;
        }
        Reference[] events =
        [
            .. LiveCaseTests
                .ItemsOf(LiveCaseTests.JsonOf(folder, "events.json").GetProperty("events"))
                .Select(LiveCaseTests.ReferenceOf),
        ];
        if (failure.Behind is { } behind)
        {
            // The last event of the block with the files' first one from the number or the time on is compared with the hub's newest one, or else the files' last one.
            Start start = LiveCaseTests.StartOf(question);
            bool Belongs(long number) =>
                start is Start.AtTime(var time)
                    ? events.Single(one => one.Position.SequenceNumber == number).Position.EnqueuedTime >= time
                    : number >= start.ShouldBeOfType<Start.AtNumber>().Number;
            Dictionary<string, long[][]> files = LiveCaseTests
                .JsonOf(folder, "events.json")
                .GetProperty("files")
                .Deserialize<Dictionary<string, long[][]>>()
                .ShouldNotBeNull();
            long[][] blocks = [.. files.Values.SelectMany(static file => file)];
            long compared = (blocks.FirstOrDefault(block => block.Any(Belongs)) ?? blocks[^1])[^1];
            Reference last = events.Single(one => one.Position.SequenceNumber == compared);
            behind.ShouldBe(
                new HubIsBehind(
                    new EventFields(last.Position.SequenceNumber, last.Position.EnqueuedTime, last.Offset),
                    other
                )
            );
            return;
        }
        Reference inHub = other.ShouldNotBeNull();
        if (failure.Hub is { } atTheStart && LiveCaseTests.StartOf(question) is Start.AtTime(var from))
        {
            // Nothing has come out. The hub's event is held against the files' last one before the time.
            atTheStart.Mismatch.ShouldBe(new Mismatch(events.Last(one => one.Position.EnqueuedTime < from), inHub));
            (failure.Beginnings, failure.LastSequenceNumber).ShouldBe((null, null));
            return;
        }
        Reference inFiles = events.Single(one => one.Position.SequenceNumber == inHub.Position.SequenceNumber);
        if (failure.Hub is { } live)
        {
            // It stands in the live part, so that is the origin that disagrees.
            live.Mismatch.ShouldBe(new Mismatch(inFiles, inHub));
            (failure.Beginnings, failure.LastSequenceNumber).ShouldBe((null, inFiles.Position.SequenceNumber));
            return;
        }
        failure.ShouldBe(
            new PartitionFailure { Beginnings = new BeginningsDiffer(inFiles, inHub.Position, inHub.Offset) }
        );
    }
}
