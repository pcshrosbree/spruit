using System.Text.Json;
using Shouldly;
using Spruit.Spikes.Amqp.Peer;
using Xunit;

namespace Spruit.Spikes.Amqp.Memory.Tests;

// The recorders against the fake peer, with short waits. What a log must hold is checked against
// judge/records.json here; whether it is a verdict is the judge's own tests' matter.
public class RecorderTests
{
    internal const string Partition = "hub/ConsumerGroups/$Default/Partitions/";

    private static readonly CreditTimes s_times = new(TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(5));

    // Quiet windows in which an event that nobody asked for has time to arrive, on a busy machine too.
    private static readonly CreditTimes s_patient = s_times with { Quiet = TimeSpan.FromSeconds(3) };

    public static TheoryData<string> Libraries => ["azure", "lite"];

    internal static FakePeer Peer(FakePeerOptions? options = null)
    {
        var peer = new FakePeer(options);
        for (int p = 0; p < 4; p++)
        {
            peer.Enqueue(Partition + p, Messages.Events(400));
        }

        return peer;
    }

    private static Target Hub(FakePeer peer) =>
        new(peer.Endpoint, "hub", "$Default", new SasTokenSource("k", "k", TimeSpan.FromHours(1), TimeProvider.System));

    private static RunSettings Settings(string mode, string library, int partitions = 1) =>
        new("r", "s", mode, library, 1024, partitions, false);

    private static List<JsonElement> Read(StringWriter output, string mode) => Read(output.ToString(), mode);

    // The log's lines after the start, each checked against the schema.
    internal static List<JsonElement> Read(string output, string mode)
    {
        JsonElement tables = JsonDocument.Parse(File.ReadAllText("records.json")).RootElement;
        List<JsonElement> lines =
        [
            .. output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement),
        ];
        Text(lines[0], "kind").ShouldBe("start");
        Text(lines[^1], "kind").ShouldBe("run");
        lines[1..^1].ShouldAllBe(l => Text(l, "kind") == "evidence");
        Fits(lines[0], tables.GetProperty("start"));
        Fits(lines[0], tables.GetProperty("startOf").GetProperty(mode));
        Fits(lines[^1], tables.GetProperty("run"));
        long n = 0;
        long mono = 0;
        foreach (JsonElement line in lines[1..^1])
        {
            Fits(line, tables.GetProperty("common"));
            Fits(line, tables.GetProperty("events").GetProperty(mode).GetProperty(Name(line)));
            line.GetProperty("n").GetInt64().ShouldBe(++n);
            line.GetProperty("mono").GetInt64().ShouldBeGreaterThanOrEqualTo(mono);
            mono = line.GetProperty("mono").GetInt64();
        }

        lines[^1].GetProperty("evidenceRecords").GetInt64().ShouldBe(n);
        return lines[1..];
    }

    private static void Fits(JsonElement line, JsonElement fields)
    {
        foreach (JsonProperty field in fields.EnumerateObject())
        {
            JsonValueKind kind = line.GetProperty(field.Name).ValueKind;
            bool fits = field.Value.GetString() switch
            {
                "int" => kind == JsonValueKind.Number && line.GetProperty(field.Name).TryGetInt64(out _),
                "bool" => kind is JsonValueKind.True or JsonValueKind.False,
                "text" => kind == JsonValueKind.String && line.GetProperty(field.Name).GetString() != "",
                _ => kind == JsonValueKind.Null
                    || (kind == JsonValueKind.String && line.GetProperty(field.Name).GetString() != ""),
            };
            fits.ShouldBeTrue(field.Name + " in " + line);
        }
    }

    internal static string Name(JsonElement line) =>
        line.TryGetProperty("event", out JsonElement e) ? e.GetString()! : ""; // the reader's schema has it as text

    internal static string? Text(JsonElement line, string name) => line.GetProperty(name).GetString();

    private static async Task<(string? Why, List<JsonElement> Lines)> Memory(string library, FakePeer peer, Leak leak)
    {
        var output = new StringWriter();
        var log = new RunLog(output);
        RunSettings settings = Settings("memory", library, partitions: 3);
        log.Start(settings, w => w.WriteString("leak", leak.Kind));
        string? why = await MemoryRun.RunAsync(
            Clients.Make(library),
            Hub(peer),
            settings,
            3,
            100,
            leak,
            log,
            MemoryTimes.Rules
        );
        log.End(why);
        return (why, Read(output, "memory"));
    }

    [Theory]
    [MemberData(nameof(Libraries))]
    public async Task Memory_AWholeRun_CountsEveryEventAndClosesInOrder(string library)
    {
        await using FakePeer peer = Peer();
        (string? why, List<JsonElement> lines) = await Memory(
            library,
            peer,
            new Leak("managed", "steady", 512, 100, 300)
        );
        why.ShouldBeNull();
        List<JsonElement> readings = [.. lines.Where(l => Name(l) == "memory")];
        readings.Select(r => r.GetProperty("events").GetInt64()).ShouldBe([0, 100, 200, 300]);
        readings.Select(r => r.GetProperty("leaked").GetInt64()).ShouldBe([0, 0, 51_200, 102_400]);
        readings[^1].GetProperty("bodyBytes").GetInt64().ShouldBe(300 * 16);
        readings[^1].GetProperty("smallestBody").GetInt64().ShouldBe(16);
        readings[^1].GetProperty("largestBody").GetInt64().ShouldBe(16);
        // Every message is encoded alike, and both libraries count just the message.
        readings[^1].GetProperty("wireBytes").GetInt64().ShouldBe(300 * Messages.Event(0).Length);
        lines.Count(l => Name(l) == "link-open").ShouldBe(3);
        lines.Count(l => Name(l) == "link-close").ShouldBe(3);
        lines.Count(l => Name(l) == "connection-close").ShouldBe(1);
        lines
            .Where(l => Name(l).EndsWith("-close", StringComparison.Ordinal))
            .ShouldAllBe(l => l.GetProperty("afterObservation").GetBoolean());
    }

    // 100 events are not a multiple of 3 links: each partition holds just its share of the whole run.
    [Theory]
    [MemberData(nameof(Libraries))]
    public async Task Memory_PartitionsWithJustTheirShare_AreReadToTheEnd(string library)
    {
        await using var peer = new FakePeer();
        for (int p = 0; p < 3; p++)
        {
            peer.Enqueue(Partition + p, Messages.Events(100));
        }

        (string? why, List<JsonElement> lines) = await Memory(library, peer, new Leak("none", "steady", 0, 0, 0));
        why.ShouldBeNull();
        lines.Last(l => Name(l) == "memory").GetProperty("events").GetInt64().ShouldBe(300);
    }

    [Theory]
    [MemberData(nameof(Libraries))]
    public async Task Memory_ABodyOfAnotherSize_ShowsInTheRecord(string library)
    {
        await using FakePeer peer = Peer();
        List<byte[]> partition = peer.Partition(Partition + "1");
        partition[150 / 3] = Messages.Event(50, 70_000); // in the second step, and in five frames
        (string? why, List<JsonElement> lines) = await Memory(library, peer, new Leak("none", "steady", 0, 0, 0));
        why.ShouldBeNull();
        List<JsonElement> readings = [.. lines.Where(l => Name(l) == "memory")];
        readings.Select(r => r.GetProperty("largestBody").GetInt64()).ShouldBe([0, 16, 70_000, 70_000]);
        readings[^1].GetProperty("bodyBytes").GetInt64().ShouldBe((299 * 16) + 70_000);
        readings[^1]
            .GetProperty("wireBytes")
            .GetInt64()
            .ShouldBe((299 * Messages.Event(0).Length) + partition[50].Length);
    }

    // The session window of Microsoft.Azure.Amqp is 5,000 transfers: with it, a run goes further only if
    // deliveries are reported back to the library.
    [Theory]
    [MemberData(nameof(Libraries))]
    public async Task Memory_MoreEventsThanTheSessionWindow_AllArrive(string library)
    {
        await using FakePeer peer = Peer(new FakePeerOptions { Repeat = Messages.Event(0) });
        var output = new StringWriter();
        var log = new RunLog(output);
        RunSettings settings = Settings("memory", library);
        var none = new Leak("none", "steady", 0, 0, 0);
        Task<string?> run = MemoryRun.RunAsync(
            Clients.Make(library),
            Hub(peer),
            settings,
            2,
            6000,
            none,
            log,
            MemoryTimes.Rules
        );
        (await run.WaitAsync(TimeSpan.FromSeconds(50), TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    [Theory]
    [MemberData(nameof(Libraries))]
    public async Task Memory_AnEndingInTheRun_IsRecordedAndEndsIt(string library)
    {
        await using FakePeer peer = Peer(new FakePeerOptions { ValidityCap = TimeSpan.FromSeconds(4) });
        peer.Partition(Partition + "2").Clear(); // so that the run is still waiting when the token ends
        (string? why, List<JsonElement> lines) = await Memory(library, peer, new Leak("none", "steady", 0, 0, 0));
        why.ShouldBe("a link or the connection ended");
        lines.ShouldContain(l =>
            Name(l) == "link-close"
            && !l.GetProperty("afterObservation").GetBoolean()
            && Text(l, "condition") == "amqp:unauthorized-access"
        );
    }

    private static async Task<(string? Why, List<JsonElement> Lines)> Slow(
        string library,
        FakePeer peer,
        MemoryTimes times
    )
    {
        var output = new StringWriter();
        var log = new RunLog(output);
        RunSettings settings = Settings("memory", library);
        log.Start(settings, w => w.WriteString("leak", "none"));
        var none = new Leak("none", "steady", 0, 0, 0);
        string? why = await MemoryRun.RunAsync(Clients.Make(library), Hub(peer), settings, 1, 10, none, log, times);
        log.End(why);
        return (why, Read(output, "memory"));
    }

    // One step of ten events, one every 300 milliseconds: tokens are renewed in its course, not after it. The
    // step lasts three times as long as no event may come, which is no silence.
    [Theory]
    [MemberData(nameof(Libraries))]
    public async Task Memory_ALongStep_RenewsTheTokenWithinIt(string library)
    {
        await using var peer = new FakePeer(
            new FakePeerOptions { FeedPath = Partition + "0", FeedEvery = TimeSpan.FromMilliseconds(300) }
        );
        var times = new MemoryTimes(TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(500));
        (string? why, List<JsonElement> lines) = await Slow(library, peer, times);
        why.ShouldBeNull();
        int renewed = lines.Count(l => Name(l) == "token-renewed");
        renewed.ShouldBeGreaterThanOrEqualTo(3);
        peer.PutTokens.Count.ShouldBe(renewed + 1);
    }

    // The peer's tokens last a minute, less than the four minutes before a token's end at which it is
    // renewed, so renewals come as often as they may and not only every ten seconds.
    [Theory]
    [MemberData(nameof(Libraries))]
    public async Task Memory_ATokenThatEndsSoon_IsRenewedBeforeItsTime(string library)
    {
        await using var peer = new FakePeer(
            new FakePeerOptions { FeedPath = Partition + "0", FeedEvery = TimeSpan.FromMilliseconds(300) }
        );
        var client = Clients.Make(library);
        var output = new StringWriter();
        var log = new RunLog(output);
        RunSettings settings = Settings("memory", library);
        log.Start(settings, w => w.WriteString("leak", "none"));
        Target target = Hub(peer) with
        {
            Tokens = new SasTokenSource("k", "k", TimeSpan.FromMinutes(1), TimeProvider.System),
        };
        var times = new MemoryTimes(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(10));
        var none = new Leak("none", "steady", 0, 0, 0);
        (await MemoryRun.RunAsync(client, target, settings, 1, 10, none, log, times)).ShouldBeNull();
        peer.PutTokens.Count.ShouldBeInRange(4, 8); // every half second in about three
    }

    // Silence counts from the last event, or from the start: an event that comes later doesn't save the run.
    [Theory]
    [InlineData("azure", 0)]
    [InlineData("lite", 0)]
    [InlineData("azure", 3)]
    [InlineData("lite", 3)]
    public async Task Memory_NoEventForTooLong_EndsTheRun(string library, int before)
    {
        await using var peer = new FakePeer(
            new FakePeerOptions { FeedPath = Partition + "0", FeedEvery = TimeSpan.FromSeconds(1.5) }
        );
        peer.Enqueue(Partition + "0", Messages.Events(before));
        (string? why, List<JsonElement> lines) = await Slow(
            library,
            peer,
            new MemoryTimes(TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(20))
        );
        why.ShouldBe("no event came for too long");
        lines.Count(l => Name(l) == "memory").ShouldBe(1);
    }

    // All events come at once after 1.5 seconds, while a renewal keeps the run from looking: from 0.5 to
    // about 2. So the silence before them is too long, and the one after them is not.
    [Theory]
    [MemberData(nameof(Libraries))]
    public async Task Memory_ASilenceDuringARenewal_EndsTheRunToo(string library)
    {
        await using var peer = new FakePeer(new FakePeerOptions { CbsReplyDelay = TimeSpan.FromSeconds(1.5) });
        var opened = new TaskCompletionSource();
        int tokens = 0;
        peer.TokenArrived += _ =>
        {
            if (Interlocked.Increment(ref tokens) == 2)
            {
                opened.TrySetResult();
            }
        };
        Task<(string? Why, List<JsonElement> Lines)> run = Slow(
            library,
            peer,
            new MemoryTimes(TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(500))
        );
        await opened.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        await timer.WaitForNextTickAsync(TestContext.Current.CancellationToken);
        peer.Enqueue(Partition + "0", Messages.Events(10));
        (await run).Why.ShouldBe("no event came for too long");
    }

    // The hub's refusal has a type of its own, so that it isn't taken for a failure of the link.
    [Theory]
    [MemberData(nameof(Libraries))]
    public async Task Connect_ATokenThatTheHubRefuses_IsARefusal(string library)
    {
        await using FakePeer peer = Peer(new FakePeerOptions { RefuseTokensAfter = 0 });
        await using IClient client = Clients.Make(library);
        await Should.ThrowAsync<CbsRefusedException>(() =>
            client.ConnectAsync(Hub(peer), (_, _) => { }, TestContext.Current.CancellationToken)
        );
    }

    // A reply that belongs to another request says nothing about this one: here a refusal, before the acceptance.
    [Theory]
    [MemberData(nameof(Libraries))]
    public async Task Connect_AReplyToAnotherRequest_IsPassedOver(string library)
    {
        await using FakePeer peer = Peer(new FakePeerOptions { StrayReply = "refused" });
        await using IClient client = Clients.Make(library);
        await client.ConnectAsync(Hub(peer), (_, _) => { }, TestContext.Current.CancellationToken);
        client.Open.ShouldBeTrue();
    }

    // The other way round: an acceptance of another request, before this one's refusal.
    [Theory]
    [MemberData(nameof(Libraries))]
    public async Task Connect_AReplyToAnotherRequestAndThenARefusal_IsARefusal(string library)
    {
        await using FakePeer peer = Peer(new FakePeerOptions { StrayReply = "accepted", RefuseTokensAfter = 0 });
        await using IClient client = Clients.Make(library);
        await Should.ThrowAsync<CbsRefusedException>(() =>
            client.ConnectAsync(Hub(peer), (_, _) => { }, TestContext.Current.CancellationToken)
        );
    }

    // The hub never answers the attach, and then the connection is cut: attaching fails, and doesn't pass for done.
    [Theory]
    [MemberData(nameof(Libraries))]
    public async Task Attach_AConnectionThatEndsBeforeTheAnswer_Fails(string library)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using FakePeer peer = Peer();
        Target hub = Hub(peer);
        await using var relay = new Relay(hub.Endpoint.ConnectHost, hub.Endpoint.ConnectPort);
        await using IClient client = Clients.Make(library);
        Target through = hub with { Endpoint = hub.Endpoint with { ConnectPort = relay.Port } };
        await client.ConnectAsync(through, (_, _) => { }, ct);
        (await relay.SilenceAsync()).ShouldBeNull();
        Task attach = client.AttachAsync(
            new LinkPlan(hub.Path("0"), EventHubsLink.Earliest),
            new CountingSink(_ => _ => { }),
            (_, _) => { },
            ct
        );
        attach.IsCompleted.ShouldBeFalse();
        relay.Reset().ShouldBeNull();
        await Task.WhenAny(attach).WaitAsync(TimeSpan.FromSeconds(20), ct);
        attach.IsCompletedSuccessfully.ShouldBeFalse(); // Microsoft's library ends it as cancelled
        if (library == "lite")
        {
            attach.Exception.ShouldNotBeNull().InnerException.ShouldBeOfType<LinkRefusedException>();
        }
    }

    private static async Task<(string? Why, List<JsonElement> Lines)> Credit(
        string library,
        FakePeer peer,
        CreditTimes? times = null
    )
    {
        var output = new StringWriter();
        var log = new RunLog(output);
        log.Start(Settings("credit", library), w =>
        {
            w.WriteBoolean("autoCredit", false);
            w.WriteString("partition", "1");
        });
        string? why = await CreditRun.RunAsync(library, Hub(peer), "1", log, times ?? s_times);
        log.End(why);
        return (why, Read(output, "credit"));
    }

    [Theory]
    [MemberData(nameof(Libraries))]
    public async Task Credit_AWholeRun_RecordsEachDeliveryAndTheNextEvent(string library)
    {
        await using FakePeer peer = Peer();
        (string? why, List<JsonElement> lines) = await Credit(library, peer);
        why.ShouldBeNull();
        List<JsonElement> deliveries = [.. lines.Where(l => Name(l) == "delivery")];
        deliveries
            .Select(d => d.GetProperty("ordinal").GetInt64())
            .ShouldBe(Enumerable.Range(1, 223).Select(i => (long)i));
        deliveries
            .Select(d => d.GetProperty("sequence").GetInt64())
            .ShouldBe(Enumerable.Range(0, 223).Select(i => (long)i));
        lines.Single(l => Name(l) == "next-event").GetProperty("sequence").GetInt64().ShouldBe(223);
        lines
            .Where(l => Name(l) == "grant-start")
            .Select(l => l.GetProperty("credit").GetInt64())
            .ShouldBe([1, 10, 100, 1, 10, 100, 1]);
    }

    [Theory]
    [MemberData(nameof(Libraries))]
    public async Task Credit_APeerThatSendsOneTooMany_IsRecorded(string library)
    {
        await using FakePeer peer = Peer(new FakePeerOptions { ExtraAfterGrant = true });
        (_, List<JsonElement> lines) = await Credit(library, peer, s_patient);
        int window = lines.FindIndex(l => Name(l) == "window-end" && l.GetProperty("window").GetInt64() == 1);
        int before = window < 0 ? lines.Count : window;
        bool delivered = lines[..before].Count(l => Name(l) == "delivery") > 1;
        (delivered || RefusedTheExcess(lines)).ShouldBeTrue(string.Join('\n', lines));
    }

    // A library may refuse an event beyond the credit instead of handing it on; only this condition says so.
    private static bool RefusedTheExcess(List<JsonElement> lines) =>
        lines.Any(l =>
            Name(l) == "link-close"
            && !l.GetProperty("afterObservation").GetBoolean()
            && Text(l, "condition") == "amqp:link:transfer-limit-exceeded"
        );

    // An event without its number can't be compared with the list, so neither run may pass for evidence.
    [Theory]
    [MemberData(nameof(Libraries))]
    public async Task Credit_AnEventWithoutANumber_IsNoEvidence(string library)
    {
        await using FakePeer peer = Peer();
        List<byte[]> partition = peer.Partition(Partition + "1");
        partition[5] = Hex.B("005375 a0 01 00"); // a body and no annotations
        (await Credit(library, peer)).Why.ShouldBe("an event came without its sequence number");
        (await CreditRun.ListAsync(library, Hub(peer), "1", 10, s_times.Arrival, new StringWriter())).ShouldBe(
            "an event came without its sequence number"
        );
        partition[5] = Messages.Event(5);
        partition[223] = Hex.B("005375 a0 01 00");
        (await Credit(library, peer)).Why.ShouldBe("an event came without its sequence number");
    }

    // The link's opening has a record before the event can come.
    [Theory]
    [MemberData(nameof(Libraries))]
    public async Task Credit_APeerThatSendsAsTheLinkOpens_IsRecorded(string library)
    {
        await using FakePeer peer = Peer(new FakePeerOptions { UnaskedAtAttach = true });
        (_, List<JsonElement> lines) = await Credit(library, peer, s_patient);
        Name(lines[0]).ShouldBe("link-attach");
        int first = lines.FindIndex(l => Name(l) == "delivery");
        int granted = lines.FindIndex(l => Name(l) == "grant-start");
        bool delivered = first > 0 && (granted < 0 || first < granted);
        (delivered || RefusedTheExcess(lines)).ShouldBeTrue(string.Join('\n', lines));
    }

    [Theory]
    [MemberData(nameof(Libraries))]
    public async Task Credit_TheReadingAfterIt_IsMadeWithTheOther(string library)
    {
        await using FakePeer peer = Peer();
        (await Credit(library, peer)).Why.ShouldBeNull();
        string[] both = ["MSSBCBS", "ANONYMOUS"];
        peer.Chosen.ShouldBe(library == "azure" ? both : both.Reverse());
    }

    [Theory]
    [MemberData(nameof(Libraries))]
    public async Task List_IsReadByTheOtherLibrary_InOrder(string library)
    {
        await using FakePeer peer = Peer();
        var output = new StringWriter();
        (await CreditRun.ListAsync(library, Hub(peer), "1", 300, s_times.Arrival, output)).ShouldBeNull();
        peer.Chosen.ShouldBe([library == "azure" ? "ANONYMOUS" : "MSSBCBS"]);
        JsonElement list = JsonDocument.Parse(output.ToString()).RootElement;
        Text(list, "partition").ShouldBe("1");
        list.GetProperty("sequences")
            .EnumerateArray()
            .Select(e => e.GetInt64())
            .ShouldBe(Enumerable.Range(0, 300).Select(i => (long)i));
        (
            await CreditRun.ListAsync(library, Hub(peer), "1", 401, s_times.Arrival, new StringWriter())
        ).ShouldNotBeNull();
    }

    [Theory]
    [MemberData(nameof(Libraries))]
    public async Task Takeover_AWholeRun_RecordsEachCaseAndItsEndings(string library)
    {
        await using FakePeer peer = Peer();
        var output = new StringWriter();
        var log = new RunLog(output);
        log.Start(Settings("takeover", library, partitions: 4));
        var waits = new Waits(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        await TakeoverRun.RunAsync(library, Hub(peer), 4, 1, waits, log);
        log.End(null);
        List<JsonElement> lines = Read(output, "takeover");
        string[] kinds = ["displaced", "reset", "closed", "silent"];
        lines
            .Where(l => Name(l) == "case-end")
            .Select(l => Text(l, "case"))
            .ShouldBe(Enumerable.Range(1, 3).SelectMany(r => kinds.Select(k => k + " " + r)));
        for (int round = 1; round <= 3; round++)
        {
            foreach (string kind in kinds)
            {
                List<JsonElement> own =
                [
                    .. lines.Where(l =>
                        l.TryGetProperty("case", out JsonElement c) && c.GetString() == kind + " " + round
                    ),
                ];
                List<string?> link =
                [
                    .. own.Where(l =>
                            Name(l) == "notice" && Text(l, "receiver") == "first" && Text(l, "origin") == "link"
                        )
                        .Select(l => Text(l, "condition")),
                ];
                link.Contains("amqp:link:stolen").ShouldBe(kind == "displaced", kind);
                bool noticed = own.Exists(l => Name(l) == "notice");
                noticed.ShouldBe(kind != "silent", kind);
                foreach (string origin in new[] { "link", "connection" })
                {
                    // Of each origin there is a notice, or a record that there was none; never both.
                    List<string> said =
                    [
                        .. own.Where(l =>
                                Name(l) is "notice" or "no-notice"
                                && Text(l, "receiver") == "first"
                                && Text(l, "origin") == origin
                            )
                            .Select(Name),
                    ];
                    if (kind == "silent" || said.Contains("no-notice"))
                    {
                        said.ShouldBe(["no-notice"], kind + " " + origin);
                    }
                    else
                    {
                        said.ShouldNotBeEmpty(kind + " " + origin);
                    }
                }

                own.Count(l => Name(l) == "relay").ShouldBe(kind == "displaced" ? 0 : 1, kind);
                own.Count(l => Name(l) == "relay-end").ShouldBe(kind == "silent" ? 1 : 0, kind);
            }
        }

        lines.Where(l => Name(l) == "relay-end").ShouldAllBe(l => l.GetProperty("passedBytes").GetInt64() == 0);
    }

    // The first receiver loses its link while the challenger still signs in: no takeover is begun. A token
    // ends nine seconds after it was sent, and the reply to it takes six. So the first receiver has three
    // seconds to open, and its link ends three seconds before the challenger is ready.
    [Theory]
    [MemberData(nameof(Libraries))]
    public async Task Takeover_ALossBeforeTheChallengerIsReady_IsNoDisplacement(string library)
    {
        await using FakePeer peer = Peer(
            new FakePeerOptions { CbsReplyDelay = TimeSpan.FromSeconds(6), ValidityCap = TimeSpan.FromSeconds(9) }
        );
        var output = new StringWriter();
        var log = new RunLog(output);
        log.Start(Settings("takeover", library, partitions: 4));
        var waits = new Waits(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100));
        await TakeoverRun.CaseAsync(library, Hub(peer), "displaced", "displaced 1", "0", 1, waits, log);
        log.End(null);
        List<JsonElement> own = Read(output, "takeover");
        own.Single(l => Name(l) == "still-open").GetProperty("open").GetBoolean().ShouldBeFalse();
        own.ShouldNotContain(l => Name(l) == "open-start" && Text(l, "receiver") == "challenger");
    }

    [Theory]
    [MemberData(nameof(Libraries))]
    public async Task Takeover_AReceiverThatCannotOpen_EndsItsCaseOnly(string library)
    {
        await using FakePeer peer = Peer(new FakePeerOptions { RefuseTokensAfter = 0 });
        var output = new StringWriter();
        var log = new RunLog(output);
        log.Start(Settings("takeover", library));
        await TakeoverRun.RunAsync(library, Hub(peer), 1, 1, Waits.Rules, log);
        log.End(null);
        List<JsonElement> lines = Read(output, "takeover");
        lines.Count(l => Name(l) == "case-end").ShouldBe(12);
        lines
            .Where(l => Name(l) == "connect")
            .Select(l => l.GetProperty("ok").GetBoolean())
            .ShouldBe(Enumerable.Repeat(false, 12));
        lines.ShouldNotContain(l => Name(l) == "open-start" || Name(l) == "no-notice");
    }
}
