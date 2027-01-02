using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Questions;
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
    private const int AtLeast = 220;

    /// <summary>What the hub is like until the stream has given its first event.</summary>
    private const string AtFirst = "at_first";

    private const string NeedsLiveFirst = "a read that prefers the hub";

    /// <summary>Real time, and far more than the reader needs from one timer to the next.</summary>
    private static readonly TimeSpan s_moment = TimeSpan.FromMilliseconds(50);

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
        ["events-go-behind-the-files-and-a-file-holds-them"] = NeedsLiveFirst,
        ["events-go-behind-the-files-and-the-next-file-lacks-them-too"] = NeedsLiveFirst,
        ["live-first-and-both-hold-the-start"] = NeedsLiveFirst,
        ["live-first-and-the-hub-lacks-the-start"] = NeedsLiveFirst,
        ["the-files-end-before-an-event-that-the-hub-never-gives"] = NeedsLiveFirst,
        ["the-files-hold-an-event-that-the-hub-never-gives"] = NeedsLiveFirst,
    };

    /// <summary>A read that takes the files first gives the same stream here, but for the reason of its switches to the hub.</summary>
    private static readonly string[] s_sameFromTheFiles =
    [
        "events-go-behind-the-files-and-a-file-holds-them",
        "the-files-end-before-an-event-that-the-hub-never-gives",
        "the-files-hold-an-event-that-the-hub-never-gives",
    ];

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

    public static TheoryData<string> CasesOfAReadThatPrefersTheHub() => [.. s_sameFromTheFiles];

    /// <summary>These cases are of a read that prefers the hub. In them, a read that takes the files first comes to the same places, so it has to say the same of each event. Only, it calls a switch to the hub by another reason.</summary>
    [Theory]
    [MemberData(nameof(CasesOfAReadThatPrefersTheHub))]
    public async Task Read_CaseOfAReadThatPrefersTheHub_GivesTheSameStreamFromTheFilesFirst(string name)
    {
        foreach (int most in new[] { 1, 100 })
        {
            await PlayAsync(name, most, static line =>
                line.Replace("live-available", "caught-up", StringComparison.Ordinal)
            );
        }
    }

    /// <summary>Each of them once without the step in front of the first item, and once with it.</summary>
    public static TheoryData<string, bool> CasesThatStayInTheHub()
    {
        TheoryData<string, bool> rows = [];
        foreach (string name in s_staysInTheHub)
        {
            rows.Add(name, false);
            rows.Add(name, true);
        }
        return rows;
    }

    /// <summary>
    /// At a start at an offset that the hub has, the read goes on in the hub, also if the files hold that event too. So it gives the events of the case, but all of them live, and no mode change. Once the reader looks
    /// into the files there, this fails, and the case has to be played as it is.
    /// </summary>
    [Theory]
    [MemberData(nameof(CasesThatStayInTheHub))]
    public async Task Read_AStartAtAnOffsetThatTheHubHas_GoesOnInTheHub(string name, bool hasStep)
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
            Task reading = ReadWithCheckpointAsync(found.ShouldNotBeNull(), lines, folder, hub, hasStep);
            await SignInStage.UntilAsync(() =>
                (LiveCaseTests.CountOf(lines) >= expected.Count && hub.OpenCalls == 1) || reading.IsCompleted
            );
            await stop.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => SignInStage.SoonAsync(reading));
        });

        lines.Count.ShouldBe(expected.Count, string.Join('\n', lines));
        CheckpointLines.TakeOff(lines, [.. expected.Select(static line => line.ToJsonString())], folder);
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
        if (said.TryGetProperty(AtFirst, out JsonElement first))
        {
            foreach (string key in (string[])["lacks", "begins_early"])
            {
                (said.TryGetProperty(key, out _) || first.TryGetProperty(key, out _)).ShouldBeFalse(
                    $"{key} isn't played beside {AtFirst}"
                );
            }
            HubStandIn another = new();
            another.Partition().Arrive(HeldAs(folder, first, out long gone));
            another.Partition().AgeOut(gone);
            another.Partition().Brings = LiveCaseTests.NumberIn(first, "brings");
            return another;
        }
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
        if (said.TryGetProperty("lacks", out JsonElement lacks))
        {
            foreach (JsonElement one in LiveCaseTests.ItemsOf(lacks))
            {
                hub.Partition().Lose(one.GetInt64());
            }
        }
        hub.Partition().Brings = LiveCaseTests.NumberIn(said, "brings");
        hub.Partition().BeginsEarlyAt = LiveCaseTests.NumberIn(said, "begins_early");
        return hub;
    }

    /// <summary>The events that the hub has had, if a case says so much of it.</summary>
    /// <param name="gone">It has removed all up to this number. -1 for none.</param>
    private static HeldEvent[] HeldAs(string folder, JsonElement said, out long gone)
    {
        JsonElement holds = said.GetProperty("holds");
        long newest = said.GetProperty("last_given").GetInt64();
        gone = holds.ValueKind is JsonValueKind.Null ? newest : holds[0].GetInt64() - 1;
        return [.. LiveCaseTests.EventsOf(folder).Where(one => one.Number <= newest)];
    }

    /// <summary>The stream has given its first event. From now on, the hub is as the case says without the key for the start.</summary>
    private static void EndStart(HubStandIn hub, string folder)
    {
        JsonElement said = LiveCaseTests.JsonOf(folder, "case.json").GetProperty("hub");
        if (said.TryGetProperty(AtFirst, out JsonElement _))
        {
            HeldEvent[] events = HeldAs(folder, said, out long gone);
            hub.Partition().BecomeAnother(gone, events);
            hub.Partition().Brings = LiveCaseTests.NumberIn(said, "brings");
        }
    }

    /// <summary>The hub has never named an event behind the last one of the stream. So nothing says that Capture has stalled.</summary>
    private static bool IsQuiet(JsonElement question, long newest, List<JsonNode> lines)
    {
        if (question.GetProperty("hub").TryGetProperty(AtFirst, out JsonElement first))
        {
            newest = Math.Max(newest, first.GetProperty("last_given").GetInt64());
        }
        lock (lines)
        {
            return lines.FindLast(static line => line["event"] is not null)?["event"]?["seq"]?.GetValue<long>()
                >= newest;
        }
    }

    /// <summary>What an item is as lines of the canonical form.</summary>
    internal static IEnumerable<JsonNode> LinesOf(PartitionReader reader, PartitionItem item, bool includeOffset) =>
        item switch
        {
            PartitionItem.Events => CheckpointLines.Of(reader.Events, one =>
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

    /// <summary>The lines have to be those of the case, one by one, and so does the checkpoint after each event.</summary>
    internal static void ShouldBe(List<JsonNode> lines, string folder, Func<string, string>? asHere = null)
    {
        string[] expected =
        [
            .. File.ReadAllLines(Path.Combine(folder, "expected.jsonl")).Select(line => asHere?.Invoke(line) ?? line),
        ];
        lines.Count.ShouldBe(expected.Length, string.Join('\n', lines));
        CheckpointLines.TakeOff(lines, expected, folder);
        foreach ((JsonNode line, string wanted) in lines.Zip(expected))
        {
            JsonNode.DeepEquals(line, JsonNode.Parse(wanted)).ShouldBeTrue($"{line.ToJsonString()}\n{wanted}");
        }
    }

    /// <summary>The files of a case for which requests fail (<c>requests_fail</c>), and how often the reader has asked for each. For good means here that the program's strategy lets no other try go out.</summary>
    private sealed class FailingFiles
    {
        private readonly Dictionary<string, (bool EveryTime, int Asked)> _files = new(StringComparer.Ordinal);

        public FailingFiles(JsonElement question)
        {
            if (!question.TryGetProperty("requests_fail", out JsonElement fails))
            {
                return;
            }
            string[] paths = [.. LiveCaseTests.ItemsOf(question.GetProperty("files")).Select(static path => $"{path}")];
            using JsonElement.ObjectEnumerator named = fails.EnumerateObject();
            foreach (JsonProperty one in named)
            {
                bool everyTime = $"{one.Value}" switch
                {
                    "every-time" => true,
                    "until-asked-again" => false,
                    _ => throw new InvalidDataException($"{one}"),
                };
                _files.Add(StoredPartition.NameAt(Array.IndexOf(paths, one.Name)), (everyTime, 0));
            }
        }

        public bool Any => _files.Count > 0;

        public bool Has(string? name) => name is not null && _files.ContainsKey(name);

        /// <summary>The answer to a request for this file. Null for the server's own one.</summary>
        public ServerAnswer? AnswerTo(string name)
        {
            lock (_files)
            {
                if (!_files.TryGetValue(name, out (bool EveryTime, int Asked) file))
                {
                    return null;
                }
                _files[name] = file with { Asked = file.Asked + 1 };
                return file.EveryTime || file.Asked == 0 ? StoredPartition.Refusal(503, "ServerBusy") : null;
            }
        }

        /// <summary>The stream doesn't show whether the search for the start has asked again. So this looks.</summary>
        /// <param name="afterTheSearch">So many requests for each file aren't those of the search.</param>
        public void ShouldHaveBeenAskedForAgain(int afterTheSearch)
        {
            lock (_files)
            {
                _files.Values.ShouldAllBe(file => file.Asked - afterTheSearch > 1);
            }
        }
    }

    private static async Task PlayAsync(string name, int most, Func<string, string>? asHere = null)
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

        int listings = 0;
        FailingFiles failing = new(question);
        int[] atRest = [.. LiveCaseTests.ItemsOf(question.GetProperty("lines_at_rest")).Select(one => one.GetInt32())];
        PartitionRead how = new()
        {
            Start = LiveCaseTests.StartOf(question),
            // While a start at a number asks the hub, each step takes the time up to the next question.
            AnswerTime = HasNoTimeLimit(question)
                ? StoredPartition.AnswerTime + (RepeatedQuestion.Between * atRest.Length)
                : null,
            Stop = stop.Token,
            Answer = (name, request) =>
            {
                if (request.Query("comp") is "list")
                {
                    Interlocked.Increment(ref listings);
                }
                return failing.AnswerTo(name);
            },
            HubStrategy = LiveCaseTests.OneMoreTry(),
            HubQuestion = hub,
        };
        SetClock clock = new();
        List<StoredEntry> files = [.. FilesOf(folder)];
        await StoredPartition.JoinAsync(files, how, hub, most, clock, async (found, _) =>
        {
            PartitionReader reader = found.ShouldNotBeNull();
            Task<CaptureFormatException?> reading = ReadWithCheckpointAsync(
                reader,
                lines,
                folder,
                hub,
                hasStep: most == 1
            );
            Queue<JsonElement> steps = new(LiveCaseTests.ItemsOf(question.GetProperty("steps")));
            // The files have stalled, and the hub has nothing for the read. It goes on listing them.
            bool waitsAtSwitch = false;
            foreach (int wanted in atRest)
            {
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
                LiveCaseTests
                    .CountOf(lines)
                    .ShouldBe(wanted, $"{string.Join('\n', lines)}\n{reader.Failure}{reading.Exception}");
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
                        waitsAtSwitch = await RunOutAsync(
                            $"{time}",
                            waitsAtSwitch,
                            IsQuiet(question, newest, lines),
                            hub,
                            clock,
                            () => Volatile.Read(ref listings),
                            () => reading.IsCompleted || LiveCaseTests.CountOf(lines) > wanted,
                            HasNothingNew
                        );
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
                        else if (step.TryGetProperty("arrives", out JsonElement _))
                        {
                            bool asksAtStart = how.Start is Start.AtNumber && wanted == 0 && hub.Openings.Count == 0;
                            hub.Partition()
                                .Step(
                                    gone,
                                    LiveCaseTests.NumberIn(step, "loses"),
                                    LiveCaseTests.NumberIn(step, "brings"),
                                    next
                                );
                            if (asksAtStart)
                            {
                                clock.Advance(RepeatedQuestion.Between);
                            }
                        }
                        else
                        {
                            hub.Partition().ArriveAndAgeOut(gone, next);
                        }
                    }
                }
            }
            await EndAsync(reading, reader, hub, folder, failing, stop);
        });

        hub.OpenReceivers.ShouldBe(0);
        ShouldBe(lines, folder, asHere);
    }

    /// <summary>The steps of the case are over. Its read ends by itself, or waits and is given up.</summary>
    private static async Task EndAsync(
        Task<CaptureFormatException?> reading,
        PartitionReader reader,
        HubStandIn hub,
        string folder,
        FailingFiles failing,
        CancellationTokenSource stop
    )
    {
        if (EndsByItself(folder))
        {
            CaptureFormatException? damaged = await SignInStage.SoonAsync(reading);
            // Behind an event that can't be used, the reader asks the next file where a new read can start.
            failing.ShouldHaveBeenAskedForAgain(afterTheSearch: damaged is null ? 0 : 1);
            if (reader.Failure is { Files.Kind: FileFailureKind.RequestFailed } failure && failing.Any)
            {
                // The start rests on a file that nobody has read. So nobody asks the hub for it (decision 0201, point 2).
                failing.Has(failure.Files.FileName).ShouldBeTrue($"{failure}");
                (damaged, failure.LastSequenceNumber).ShouldBe((null, null));
                (hub.Questions, hub.Openings.Count).ShouldBe((0, 0));
                return;
            }
            CheckEnd(damaged, reader, hub, folder, LiveCaseTests.JsonOf(folder, "case.json"));
            return;
        }
        failing.ShouldHaveBeenAskedForAgain(afterTheSearch: 0);
        reading.IsCompleted.ShouldBeFalse();
        await stop.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => SignInStage.SoonAsync(reading));
    }

    /// <summary>Reads to the end, and compares the checkpoint in front of the first event there.</summary>
    /// <param name="reader">The reader.</param>
    /// <param name="lines">Get what comes.</param>
    /// <param name="folder">The case.</param>
    /// <param name="hub">Its hub.</param>
    /// <param name="hasStep">The step goes in front of the first item. Otherwise nobody asks for it.</param>
    /// <returns>The error of a damaged event in the files, if that ends the read. Otherwise null.</returns>
    private static async Task<CaptureFormatException?> ReadWithCheckpointAsync(
        PartitionReader reader,
        List<JsonNode> lines,
        string folder,
        HubStandIn hub,
        bool hasStep
    )
    {
        JsonElement question = LiveCaseTests.JsonOf(folder, "case.json");
        Start start = LiveCaseTests.StartOf(question);
        Start? first = FirstCheckpoints.Of(question, LiveCaseTests.StartOf);
        try
        {
            if (hasStep)
            {
                ValueTask<bool> step = reader.FindFirstCheckpointAsync();
                // Before the wait: an error of the step would look like one of the first item.
                (step.IsCompletedSuccessfully || start is Start.Newest).ShouldBeTrue(
                    "only the newest event has to be asked for"
                );
                bool hasSaidYes = await step;
                (hasSaidYes || start is Start.Newest).ShouldBeTrue("the place is the start");
                hasSaidYes.ShouldBe(reader.Failure is null, "only the end of the read is a no");
                // After a step that ends the read, the next request for an item brings the same error.
                if (hasSaidYes)
                {
                    (hub.Openings.Count, hub.Questions > 0).ShouldBe((0, start is Start.Newest));
                    FirstCheckpoints.ShouldBeKnown(reader.FirstCheckpoint, start, first);
                }
            }
            return await ReadAllAsync(reader, lines, question.GetProperty("include_offset").GetBoolean(), () =>
                EndStart(hub, folder)
            );
        }
        finally
        {
            FirstCheckpoints.ShouldBe(reader.FirstCheckpoint, start, first);
        }
    }

    /// <summary>Lets one of the times of a case run out.</summary>
    /// <param name="time">Which.</param>
    /// <param name="waitsAtSwitch">The files have stalled, and the read waits at the hub.</param>
    /// <param name="isQuiet">Nobody knows of a later event, so the silence of the files means nothing.</param>
    /// <param name="hub">Its receivers.</param>
    /// <param name="clock">The read's clock.</param>
    /// <param name="listings">How often the files have been listed.</param>
    /// <param name="isOver">The stream has something new, or has ended.</param>
    /// <param name="hasNothingNew">Fails if that is so.</param>
    /// <returns>Whether the read waits at a switch from now on.</returns>
    private static async Task<bool> RunOutAsync(
        string time,
        bool waitsAtSwitch,
        bool isQuiet,
        HubStandIn hub,
        SetClock clock,
        Func<int> listings,
        Func<bool> isOver,
        Action hasNothingNew
    )
    {
        switch (time)
        {
            case "silence-of-the-files":
                await PassSilenceAsync(hub, clock, listings, isOver, hasNothingNew, isQuiet);
                return !isQuiet;
            case "answer-time" when waitsAtSwitch:
                await PassAnswerTimeAtSwitchAsync(hub, clock, isOver, hasNothingNew);
                return true;
            case "answer-time" when hub.OpenCalls == 1:
                await PassCheckAsync(hub, clock, hasNothingNew);
                return false;
            case "answer-time":
                await PassAnswerTimeAsync(clock, isOver, hasNothingNew);
                return false;
            default:
                throw new InvalidDataException(time);
        }
    }

    private static bool HasNoTimeLimit(JsonElement question) =>
        LiveCaseTests
            .ItemsOf(question.GetProperty("steps"))
            .All(static step => !step.TryGetProperty("time_runs_out", out _));

    /// <summary>Lets the silence time of the files go by, in steps that are shorter than each wait of the reader, until it rests at a switch.</summary>
    /// <remarks>The silence stands still while a check is under way, and if the hub holds nothing, each check takes its whole time. So this can take longer than the silence. On a quiet partition it never ends, and nothing follows.</remarks>
    private static async Task PassSilenceAsync(
        HubStandIn hub,
        SetClock clock,
        Func<int> listings,
        Func<bool> isOver,
        Action beforeTheEnd,
        bool isQuiet
    )
    {
        TimeSpan step = TimeSpan.FromSeconds(0.25);
        TimeSpan began = clock.GetElapsedTime(0);
        TimeSpan latest = began + (StoredPartition.Wait.Silence * 3);
        bool isAtSwitch = false;
        while (!isOver() && !isAtSwitch)
        {
            if (isQuiet && clock.GetElapsedTime(0) >= latest)
            {
                return;
            }
            clock.GetElapsedTime(0).ShouldBeLessThan(latest, "the reader never goes to the hub");
            beforeTheEnd();
            isAtSwitch = await PassStepAsync(hub, clock, listings, isOver, step, StoredPartition.Wait.BetweenLists);
        }
        isQuiet.ShouldBeFalse("nobody knows of a later event, and the reader goes to the hub");
        // What was quiet before the reader knew of a later event is no silence.
        (clock.GetElapsedTime(0) - began).ShouldBeGreaterThanOrEqualTo(
            StoredPartition.Wait.Silence,
            "the reader goes to the hub too early"
        );
    }

    /// <summary>Lets a little time go by, and waits until the reader rests in the files, in a check or at a switch.</summary>
    /// <param name="hub">Its receivers.</param>
    /// <param name="clock">The read's clock. The reader rests already.</param>
    /// <param name="listings">How often the files have been listed.</param>
    /// <param name="isOver">What the test waits for has come. Then the reader need not rest.</param>
    /// <param name="step">How much time.</param>
    /// <param name="betweenLists">The time between two listings.</param>
    /// <returns>Whether it is at a switch. If the hub answers at once, that is so for a moment only.</returns>
    internal static async Task<bool> PassStepAsync(
        HubStandIn hub,
        SetClock clock,
        Func<int> listings,
        Func<bool> isOver,
        TimeSpan step,
        TimeSpan betweenLists
    )
    {
        TimeSpan now = clock.GetElapsedTime(0) + step;
        // If this wakes nobody, the reader rests on.
        bool wakes = clock.Next <= step;
        (int listed, int opened, int open, int made) = (listings(), hub.Openings.Count, hub.OpenReceivers, clock.Made);
        // The reader cuts its wait short if a check is due, or if the silence ends. At its end, a switch lists the files once more, and sets the time of its next listing before it opens its receiver. In between it
        // looks just like a rest in the files, and a clock that moves then takes the receiver's time away. So behind such a wait the reader gets a moment of real time to go on. If that isn't enough, this sees the
        // switch a few steps later.
        bool wasCutShort = clock.Limits[^1] < betweenLists;
        long moved = TimeProvider.System.GetTimestamp();
        bool wasAsking = AsksBehindACheck(hub, clock);
        bool HadTime() => !wasCutShort || TimeProvider.System.GetElapsedTime(moved) > s_moment;
        // The reader rests in the files again only behind a listing, or behind a check that has closed its receiver, or behind the question that follows it. And its wait is from after that opening then.
        int before = made;
        hub.OnOpen = () => Volatile.Write(ref before, clock.Made);
        bool RestsInTheFiles() =>
            hub.OpenReceivers == 0
            && (listings() > listed || hub.Openings.Count > opened || open > 0 || wasAsking)
            // The last look: an opening between two looks has set the count by now.
            && clock.HasNewUntil(now + StoredPartition.Wait.BetweenLists, Volatile.Read(ref before));
        // A check waits for its receiver alone.
        bool RestsInACheck() =>
            hub.OpenCalls == 1
            && clock.HasNewUntil(now + StoredPartition.AnswerTime, made)
            && !clock.HasNewUntil(now + StoredPartition.Wait.BetweenLists, made);
        clock.Advance(step);
        bool isAtSwitch = false;
        await SignInStage.UntilAsync(() =>
            isOver()
            || (isAtSwitch = IsAtSwitch(hub, clock))
            || !wakes
            || (HadTime() && RestsInTheFiles())
            || RestsInACheck()
            || (AsksBehindACheck(hub, clock) && clock.HasNewUntil(now + RepeatedQuestion.Between, made))
        );
        return isAtSwitch;
    }

    /// <summary>A switch lists the files again soon, and asks the hub after the answer time. A check waits for its receiver alone, and no other time of its is that short.</summary>
    private static bool IsAtSwitch(HubStandIn hub, SetClock clock) =>
        RestsAtSwitch(hub, clock)
        && WaitsInTheFiles(clock)
        && clock.TimersUntil(clock.GetElapsedTime(0) + StoredPartition.AnswerTime) == 2;

    /// <summary>A check has brought nothing, and the hub's answers are old. So the reader waits for its next question or for the end of its time (decision 0192, point 3).</summary>
    private static bool AsksBehindACheck(HubStandIn hub, SetClock clock) =>
        hub.OpenReceivers == 0
        && TimersSoon(clock) == 2
        && clock.WaitsAtMostUntil(clock.GetElapsedTime(0) + RepeatedQuestion.Between);

    /// <summary>How many timers run within an answer time. The one for how long the hub is tried in all is far later.</summary>
    private static int TimersSoon(SetClock clock) =>
        clock.TimersUntil(clock.GetElapsedTime(0) + StoredPartition.AnswerTime);

    /// <summary>Lets the answer time of a check go by. Its receiver is open and brings nothing. Then the reader finishes what follows: it asks the hub, and rests in the files.</summary>
    private static async Task PassCheckAsync(HubStandIn hub, SetClock clock, Action hasNothingNew)
    {
        TimeSpan step = TimeSpan.FromSeconds(0.25);
        // The check waits for its receiver alone.
        await SignInStage.UntilAsync(() => hub.OpenCalls == 1 && TimersSoon(clock) == 1);
        TimeSpan end = clock.GetElapsedTime(0) + StoredPartition.AnswerTime;
        clock.WaitsFor(end).ShouldBeTrue("the check has just begun");
        int asked = hub.Questions;
        while (end - clock.GetElapsedTime(0) > step)
        {
            clock.Advance(step);
            hasNothingNew();
            hub.OpenCalls.ShouldBe(1);
        }
        hub.Questions.ShouldBe(asked, "the question comes when the check is over");
        bool Rests() => hub.OpenReceivers == 0 && TimersSoon(clock) == 1 && WaitsInTheFiles(clock);
        for (bool isOver = false; !isOver; )
        {
            clock
                .GetElapsedTime(0)
                .ShouldBeLessThan(end + StoredPartition.AnswerTime, "the question has one answer time");
            clock.Advance(step);
            await SignInStage.UntilAsync(() => (isOver = Rests()) || AsksBehindACheck(hub, clock));
            hasNothingNew();
        }
        hub.Questions.ShouldBeGreaterThan(asked);
    }

    /// <summary>Lets the answer time go by while the reader asks the hub again and again. The hub answers at once, so the reader waits for its next question or for the end.</summary>
    private static async Task PassAnswerTimeAsync(SetClock clock, Func<bool> isOver, Action beforeTheEnd)
    {
        TimeSpan step = TimeSpan.FromSeconds(0.25);
        for (TimeSpan left = StoredPartition.AnswerTime - step; left > TimeSpan.Zero; left -= step)
        {
            clock.Advance(step);
            await SignInStage.UntilAsync(() => AsksAgainLater(clock) || isOver());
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
        // The later of the two timers is the receiver's own. So it doesn't matter when this has seen the switch. Near its end, the next listing can be the later one.
        TimeSpan left = clock.Last.ShouldNotBeNull();
        left.ShouldBeGreaterThan(StoredPartition.AnswerTime / 2);
        TimeSpan end = clock.GetElapsedTime(0) + left;
        while (end - clock.GetElapsedTime(0) > step)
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

    /// <param name="reader">The read.</param>
    /// <param name="lines">Gets what comes.</param>
    /// <param name="includeOffset">Whether the lines name the offsets.</param>
    /// <param name="onFirst">Runs behind the first events, before the read is asked for more.</param>
    /// <returns>The error of a damaged event in the files, if that ends the read. Otherwise null.</returns>
    private static async Task<CaptureFormatException?> ReadAllAsync(
        PartitionReader reader,
        List<JsonNode> lines,
        bool includeOffset,
        Action onFirst
    )
    {
        bool hasGiven = false;
        while (true)
        {
            PartitionItem item;
            try
            {
                item = await reader.ReadAsync();
            }
            catch (CaptureFormatException damaged)
            {
                lock (lines)
                {
                    lines.Add(CanonicalForm.End(CanonicalForm.ErrorName(damaged.Error)));
                }
                (await Should.ThrowAsync<CaptureFormatException>(() => reader.ReadAsync().AsTask())).Error.ShouldBe(
                    damaged.Error,
                    "nothing comes after the end"
                );
                return damaged;
            }
            if (item is PartitionItem.Events && !hasGiven)
            {
                hasGiven = true;
                onFirst();
            }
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
                return null;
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
        : failure.Files is { Kind: FileFailureKind.RequestFailed } ? "request-failed"
        : failure.Hub is { Error: not null } hub ? LiveCaseTests.NameOf(hub)
        : $"{failure}";

    /// <summary>What the read says of its end, besides the line in the stream.</summary>
    /// <param name="damaged">The error of the files' event that ends the read. Null if something else does.</param>
    private static void CheckEnd(
        CaptureFormatException? damaged,
        PartitionReader reader,
        HubStandIn hub,
        string folder,
        JsonElement question
    )
    {
        if (damaged is null)
        {
            CheckFailure(reader.Failure.ShouldNotBeNull(), folder, question);
            return;
        }
        (reader.Failure, damaged.LastSequenceNumber).ShouldBe((null, null));
        // The files' first event is damaged, and that ends the read whatever the hub has (decision 0182). So nobody asks it.
        (hub.Questions, hub.Openings.Count).ShouldBe((0, 0));
    }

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
        if (other.Position.SequenceNumber <= last)
        {
            FilesFailure inFiles = (failure.Files?.Files).ShouldNotBeNull();
            // The last event can itself be the hub's other one under that number.
            Reference given =
                other.Position.SequenceNumber == last
                    ? LiveCaseTests
                        .ItemsOf(known.GetProperty("other_events"))
                        .Select(LiveCaseTests.ReferenceOf)
                        .Single()
                    : EventOf(last);
            inFiles.Mismatch.ShouldBe(new Mismatch(given, other));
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

    /// <summary>The first event of the files that fits the start.</summary>
    private static Reference FirstOfFiles(string folder, Reference[] events, Start start) =>
        LiveCaseTests
            .JsonOf(folder, "events.json")
            .GetProperty("files")
            .Deserialize<Dictionary<string, long[][]>>()
            .ShouldNotBeNull()
            .Values.SelectMany(static file => file.SelectMany(static block => block))
            .Select(number => events.Single(one => one.Position.SequenceNumber == number))
            .First(one =>
                start switch
                {
                    Start.AtNumber(var number) => one.Position.SequenceNumber >= number,
                    Start.AtTime(var time) => one.Position.EnqueuedTime >= time,
                    Start.AtOffset(var offset, var number) => string.Equals(
                        one.Offset,
                        offset,
                        StringComparison.Ordinal
                    )
                        && one.Position.SequenceNumber == (number ?? one.Position.SequenceNumber),
                    _ => true,
                }
            );

    /// <summary>The error names both events: the files' own one, and the hub's as the case has it.</summary>
    private static void CheckFailure(PartitionFailure failure, string folder, JsonElement question)
    {
        Reference? other = question.TryGetProperty("other_event", out JsonElement found)
            ? LiveCaseTests.ReferenceOf(found)
            : null;
        if (failure.Hub?.Error is not null)
        {
            // The hub's first event is damaged. Nothing has come out, and no other event is part of the error.
            (failure.LastSequenceNumber, other).ShouldBe((null, null));
            return;
        }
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
        if (failure.Hub is { } live)
        {
            Reference inFiles = events.Single(one => one.Position.SequenceNumber == inHub.Position.SequenceNumber);
            // It stands in the live part, so that is the origin that disagrees.
            live.Mismatch.ShouldBe(new Mismatch(inFiles, inHub));
            (failure.Beginnings, failure.LastSequenceNumber).ShouldBe((null, inFiles.Position.SequenceNumber));
            return;
        }
        failure.ShouldBe(
            new PartitionFailure
            {
                // A case writes null for an offset that can't be used, and the error has none then.
                Beginnings = new BeginningsDiffer(
                    FirstOfFiles(folder, events, LiveCaseTests.StartOf(question)),
                    inHub.Position,
                    inHub.Offset.Length > 0 ? inHub.Offset : null
                ),
            }
        );
    }
}
