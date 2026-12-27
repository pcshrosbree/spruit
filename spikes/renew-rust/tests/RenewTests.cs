using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Shouldly;
using Spruit.Spikes.Amqp.Peer;
using Xunit;

namespace Spruit.Spikes.Renew.Tests;

// The renewal run against the fake hub in ../../amqp/peer. SPIKE_RUST_RENEW names its binary, built with the
// test-harness feature, the one build that connects to the loopback port in SPIKE_AMQP_TEST_PEER.
// `just spikes-renew-rust-test` builds it and sets the variable.
public sealed class RenewTests
{
    private const string Partition = "hub/ConsumerGroups/$Default/Partitions/0";

    private static readonly string s_binary = Environment.GetEnvironmentVariable("SPIKE_RUST_RENEW")
        ?? throw new InvalidOperationException("run these tests with: just spikes-renew-rust-test");

    private static readonly string[] s_base =
    [
        "receive",
        "--library",
        "fe2o3-amqp",
        "--mode",
        "renew",
        "--auth",
        "sas",
        "--namespace",
        "fake.example",
        "--hub",
        "hub",
    ];

    private static Task<(int Exit, JsonElement[] Lines, string Output)> Run(FakePeer peer, params string[] args) =>
        Start(peer, [.. s_base, .. args]);

    private static async Task<(int Exit, JsonElement[] Lines, string Output)> Start(
        FakePeer peer,
        string[] args,
        params (string Name, string Value)[] env
    )
    {
        var start = new ProcessStartInfo(s_binary) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in args)
        {
            start.ArgumentList.Add(a);
        }

        start.Environment["SPRUIT_SAS_KEY_NAME"] = "the-policy";
        start.Environment["SPRUIT_SAS_KEY"] = "a2V5";
        foreach (
            string other in new[]
            {
                "SPRUIT_SAS_KEY_FILE",
                "SPIKE_AMQP_TEST_CA",
                "SPIKE_DELAY_LINK_MS",
                "SPIKE_DELAY_CONNECTION_MS",
            }
        )
        {
            start.Environment.Remove(other);
        }

        start.Environment["SPIKE_AMQP_TEST_PEER"] = peer.Port.ToString(CultureInfo.InvariantCulture);
        foreach ((string name, string value) in env)
        {
            start.Environment[name] = value;
        }

        using Process p = Process.Start(start)!; // Start returns a process for a file name
        Task<string> output = p.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        Task<string> error = p.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await p.WaitForExitAsync(TestContext.Current.CancellationToken);
        (await error).ShouldBeEmpty();
        string text = await output;
        JsonElement[] lines =
        [
            .. text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => JsonDocument.Parse(l).RootElement.Clone()),
        ];
        return (p.ExitCode, lines, text);
    }

    private static JsonElement[] Events(JsonElement[] lines, string name) =>
        [.. lines.Where(l => Text(l, "kind") == "evidence" && Text(l, "event") == name)];

    private static string? Text(JsonElement e, string field) => e.GetProperty(field).GetString();

    private static DateTimeOffset Utc(JsonElement e, string field = "utc") =>
        DateTimeOffset.Parse(Text(e, field).ShouldNotBeNull(), CultureInfo.InvariantCulture);

    [Fact]
    public async Task Renewal_OutlivesTheFirstToken_AndTheLinkStaysOpen()
    {
        await using var peer = new FakePeer(new FakePeerOptions { FeedPath = Partition });
        (int exit, JsonElement[] lines, string output) = await Run(
            peer,
            ["--sas-lifetime", "7s", "--renew-every", "1s", "--duration", "9s", "--timeout", "2s"]
        );
        exit.ShouldBe(0, output);
        Text(lines[0], "kind").ShouldBe("start");
        output.ShouldNotContain("fake.example");
        output.ShouldNotContain("the-policy");
        Text(lines[^1], "result").ShouldBe("evidence recorded", output);
        JsonElement[] replies = Events(lines, "cbs-reply");
        replies.ShouldAllBe(r => Text(r, "status") == "accepted");
        // None started without room for its whole timeout before the window's end.
        (
            Utc(Events(lines, "window-end").ShouldHaveSingleItem()) - Utc(Events(lines, "cbs-request")[^1])
        ).ShouldBeGreaterThan(TimeSpan.FromSeconds(1.9));
        DateTimeOffset firstExpiry = Utc(replies[0], "expiresAt");
        replies.Skip(1).ShouldContain(r => Utc(r) < firstExpiry && Utc(r, "expiresAt") > firstExpiry, output);
        Events(lines, "delivery").ShouldContain(d => Utc(d) > firstExpiry, output);
        Events(lines, "link-close").ShouldAllBe(e => e.GetProperty("afterObservation").GetBoolean(), output);
        Events(lines, "connection-close")
            .ShouldHaveSingleItem(output)
            .GetProperty("afterObservation")
            .GetBoolean()
            .ShouldBeTrue();
        JsonElement final = Events(lines, "connection-state").ShouldHaveSingleItem();
        final.GetProperty("connectionOpen").GetBoolean().ShouldBeTrue();
        final.GetProperty("linkEnded").GetBoolean().ShouldBeFalse();

        // The peer saw one connection, and every token on it was for the hub.
        peer.Connections().Length.ShouldBe(1);
        peer.PutTokens.Count.ShouldBe(replies.Length);
        peer.PutTokens.ShouldAllBe(t => t.Refusal == null && t.Audience == "amqp://fake.example/hub");
    }

    // The peer speaks TLS from the first byte, as Event Hubs' port 5671 does, and refuses anything else. The
    // program checks its certificate: one that it doesn't trust, or for another name, ends the run.
    [Theory]
    [InlineData("fake.example", true, null)]
    [InlineData("fake.example", false, "TLS: InvalidData")]
    [InlineData("other.example", true, "TLS: InvalidData")]
    public async Task Tls_FromTheFirstByte_WithACheckedCertificate(string name, bool trusted, string? failure)
    {
        string trust = Path.GetTempFileName();
        string other = Path.GetTempFileName();
        try
        {
            using X509Certificate2 certificate = FakePeer.SelfSigned(name, trust);
            using X509Certificate2 stranger = FakePeer.SelfSigned(name, other);
            await using var peer = new FakePeer(new FakePeerOptions { Certificate = certificate });
            (int exit, JsonElement[] lines, string output) = await Start(
                peer,
                [.. s_base, "--sas-lifetime", "4s", "--renew-every", "1s", "--duration", "6s", "--timeout", "2s"],
                ("SPIKE_AMQP_TEST_CA", trusted ? trust : other)
            );
            exit.ShouldBe(failure is null ? 0 : 3, output);
            peer.PutTokens.IsEmpty.ShouldBe(failure is not null);
            if (failure is not null)
            {
                Text(lines[^1], "why").ShouldNotBeNull().ShouldContain(failure);
            }
        }
        finally
        {
            File.Delete(trust);
            File.Delete(other);
        }
    }

    // A server that takes the connection and says nothing: the run names the step that it waited in.
    [Theory]
    [InlineData(true, "TLS: timeout")]
    [InlineData(false, "AMQP: timeout")]
    public async Task Open_AgainstASilentServer_NamesTheStep(bool tls, string why)
    {
        var silent = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        silent.Start();
        string trust = Path.GetTempFileName();
        try
        {
            using X509Certificate2 certificate = FakePeer.SelfSigned("fake.example", trust);
            await using var unused = new FakePeer();
            int port = ((System.Net.IPEndPoint)silent.LocalEndpoint).Port;
            List<(string, string)> env = [("SPIKE_AMQP_TEST_PEER", port.ToString(CultureInfo.InvariantCulture))];
            if (tls)
            {
                env.Add(("SPIKE_AMQP_TEST_CA", trust));
            }

            (int exit, JsonElement[] lines, string output) = await Start(
                unused,
                [.. s_base, "--timeout", "1s"],
                [.. env]
            );
            exit.ShouldBe(3, output);
            Text(lines[^1], "why").ShouldNotBeNull().ShouldContain(why);
        }
        finally
        {
            silent.Stop();
            File.Delete(trust);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Control_RecordsTheEnding_WithTheHubsCondition(bool wholeConnection)
    {
        await using var peer = new FakePeer(
            new FakePeerOptions { FeedPath = Partition, CloseOnExpiry = wholeConnection }
        );
        (int exit, JsonElement[] lines, string output) = await Run(
            peer,
            ["--no-renew", "--sas-lifetime", "2s", "--duration", "10s", "--expiry-grace", "3s"]
        );
        exit.ShouldBe(0, output);
        DateTimeOffset expiry = Utc(Events(lines, "cbs-reply").ShouldHaveSingleItem(), "expiresAt");
        JsonElement close = Events(lines, "link-close").ShouldHaveSingleItem();
        string expected = wholeConnection ? "amqp:connection:forced" : "amqp:unauthorized-access";
        Text(close, "condition").ShouldBe(expected, output);
        // The peer's text is "the token has expired".
        Text(close, "reason").ShouldBe("token-expiry", output);
        close.GetProperty("reasonWords").EnumerateArray().Select(w => w.GetString()).ShouldBe(["token", "expired"]);
        close.GetProperty("connectionClosed").GetBoolean().ShouldBe(wholeConnection, output);
        close.GetProperty("afterObservation").GetBoolean().ShouldBeFalse();
        (Utc(close) - expiry).ShouldBeInRange(TimeSpan.FromSeconds(-1), TimeSpan.FromSeconds(2));
        JsonElement connection = Events(lines, "connection-close").ShouldHaveSingleItem();
        Text(connection, "condition").ShouldBe(wholeConnection ? expected : null, output);
        connection.GetProperty("afterObservation").GetBoolean().ShouldBe(!wholeConnection, output);
        JsonElement final = Events(lines, "connection-state").ShouldHaveSingleItem();
        final.GetProperty("linkEnded").GetBoolean().ShouldBeTrue();
    }

    // A service might echo the token in its error. The kind and the listed words show that this text was read, for no
    // other text of the peer gives them; nothing else of it is written.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Control_WhoseEndingEchoesTheToken_WritesOnlyItsKind(bool wholeConnection)
    {
        const string Signature = "bGVhay1tZS1ub3Q";
        await using var peer = new FakePeer(
            new FakePeerOptions
            {
                CloseOnExpiry = wholeConnection,
                ErrorText = $"The token 'SharedAccessSignature sr=x&sig={Signature}&se=1&skn=some-policy' was revoked",
            }
        );
        (int exit, JsonElement[] lines, string output) = await Run(
            peer,
            ["--no-renew", "--sas-lifetime", "2s", "--duration", "10s", "--expiry-grace", "3s"]
        );
        exit.ShouldBe(0, output);
        JsonElement close = Events(lines, wholeConnection ? "connection-close" : "link-close")
            .ShouldHaveSingleItem(output);
        Text(close, "reason").ShouldBe("other-cause", output);
        close.GetProperty("reasonWords").EnumerateArray().Select(w => w.GetString()).ShouldBe(["token", "revoked"]);
        output.ShouldNotContain("a2V5");
        output.ShouldNotContain(Signature);
        output.ShouldNotContain("SharedAccessSignature");
        output.ShouldNotContain("some-policy");
    }

    // There is room for several renewals, and the control puts its first token only.
    [Fact]
    public async Task Control_WhoseLinkNeverEnds_IsRecordedWithoutAnEnding()
    {
        await using var peer = new FakePeer(new FakePeerOptions { FeedPath = Partition, IgnoreExpiry = true });
        (int exit, JsonElement[] lines, string output) = await Run(
            peer,
            [
                "--no-renew",
                "--renew-every",
                "1s",
                "--timeout",
                "1s",
                "--sas-lifetime",
                "2s",
                "--duration",
                "5s",
                "--expiry-grace",
                "1s",
            ]
        );
        exit.ShouldBe(0, output);
        peer.PutTokens.Count.ShouldBe(1);
        Events(lines, "link-close").ShouldAllBe(e => e.GetProperty("afterObservation").GetBoolean(), output);
        JsonElement final = Events(lines, "connection-state").ShouldHaveSingleItem();
        final.GetProperty("connectionOpen").GetBoolean().ShouldBeTrue();
        final.GetProperty("linkEnded").GetBoolean().ShouldBeFalse();
    }

    // After 0.5 seconds the peer ends the link, or closes the whole connection without an error, and
    // the program is held back between seeing that and recording it, for the link or for the
    // connection. The window ends at 1.5 seconds and the last look comes at 3.5. An ending recorded
    // before that is a real one. One recorded later must not pass for the program's own closing.
    [Theory]
    [InlineData("LINK", "2000", false, 0)]
    [InlineData("LINK", "4500", false, 3)]
    [InlineData("CONNECTION", "4500", true, 3)]
    public async Task Control_AnEndingRecordedLate_IsNotTakenForTeardown(
        string what,
        string delay,
        bool cleanClose,
        int code
    )
    {
        await using var peer = new FakePeer(
            new FakePeerOptions
            {
                ValidityCap = TimeSpan.FromMilliseconds(500),
                CloseOnExpiry = cleanClose,
                CloseWithoutError = cleanClose,
            }
        );
        (int exit, JsonElement[] lines, string output) = await Start(
            peer,
            [.. s_base, "--no-renew", "--sas-lifetime", "1h", "--duration", "1500ms"],
            ($"SPIKE_DELAY_{what}_MS", delay)
        );
        exit.ShouldBe(code, output);
        JsonElement close = Events(lines, what == "LINK" ? "link-close" : "connection-close")
            .ShouldHaveSingleItem(output);
        close.GetProperty("afterObservation").GetBoolean().ShouldBe(code != 0, output);
        JsonElement final = Events(lines, "connection-state").ShouldHaveSingleItem();
        final.GetProperty("linkEnded").GetBoolean().ShouldBe(code == 0 || cleanClose, output);
        if (code != 0)
        {
            lines[^1].ToString().ShouldContain("after the last look");
        }
    }

    // The control's token expires within the window, but its grace ends after it.
    [Fact]
    public async Task Control_WatchedForLessThanItsGrace_IsInconclusive()
    {
        await using var peer = new FakePeer(new FakePeerOptions { IgnoreExpiry = true });
        (int exit, JsonElement[] lines, string output) = await Run(
            peer,
            ["--no-renew", "--sas-lifetime", "2s", "--duration", "3s", "--expiry-grace", "1m"]
        );
        exit.ShouldBe(3, output);
        Text(lines[^1], "why").ShouldBe("the window ended before the first token's expiry plus the grace", output);
    }

    [Fact]
    public async Task Window_ShorterThanTheToken_IsInconclusive()
    {
        await using var peer = new FakePeer();
        (int exit, JsonElement[] lines, string output) = await Run(
            peer,
            ["--sas-lifetime", "1h", "--duration", "500ms"]
        );
        exit.ShouldBe(3, output);
        Text(lines[^1], "why").ShouldBe("the window ended before the first token's expiry", output);
    }

    [Fact]
    public async Task FirstToken_Refused_IsRecordedAndNotRepeated()
    {
        await using var peer = new FakePeer(
            new FakePeerOptions { ErrorText = "echo SharedAccessSignature", RefuseTokensAfter = 0 }
        );
        (int exit, JsonElement[] lines, string output) = await Run(peer, ["--duration", "2s"]);
        exit.ShouldBe(3, output);
        JsonElement reply = Events(lines, "cbs-reply").ShouldHaveSingleItem();
        Text(reply, "status").ShouldBe("refused", output);
        reply.GetProperty("statusCode").GetInt32().ShouldBe(401, output);
        Text(lines[^1], "why").ShouldBe("the first put-token was not accepted: refused");
        peer.PutTokens.Count.ShouldBe(1);
        output.ShouldNotContain("SharedAccessSignature");
    }

    // The second renewal is refused: it is recorded, no other is put, and the watch goes on until the
    // hub ends the link for the last accepted token's expiry.
    [Fact]
    public async Task Renewal_RefusedAfterOthers_IsRecordedAndTheWatchGoesOn()
    {
        await using var peer = new FakePeer(new FakePeerOptions { FeedPath = Partition, RefuseTokensAfter = 2 });
        (int exit, JsonElement[] lines, string output) = await Run(
            peer,
            ["--sas-lifetime", "3s", "--renew-every", "1s", "--duration", "10s", "--timeout", "1s"]
        );
        exit.ShouldBe(0, output);
        JsonElement[] replies = Events(lines, "cbs-reply");
        replies.Select(r => Text(r, "status")).ShouldBe(["accepted", "accepted", "refused"], output);
        JsonElement close = Events(lines, "link-close").ShouldHaveSingleItem();
        Utc(close).ShouldBeGreaterThan(Utc(replies[1], "expiresAt") - TimeSpan.FromSeconds(1));
        Utc(close).ShouldBeLessThanOrEqualTo(Utc(Events(lines, "window-end").ShouldHaveSingleItem()), output);
        Events(lines, "delivery").ShouldContain(d => Utc(d) > Utc(replies[2]), output);
        peer.PutTokens.Count.ShouldBe(3);
    }

    [Fact]
    public async Task FirstToken_Unanswered_IsATimeout()
    {
        await using var peer = new FakePeer(
            new FakePeerOptions { FeedPath = Partition, CbsReplyDelay = TimeSpan.FromSeconds(1) }
        );
        (int exit, JsonElement[] lines, string output) = await Run(
            peer,
            ["--sas-lifetime", "1h", "--duration", "2s", "--timeout", "500ms"]
        );
        exit.ShouldBe(3, output);
        Text(Events(lines, "cbs-reply").ShouldHaveSingleItem(), "status").ShouldBe("timeout", output);
        peer.PutTokens.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Epoch_TakenOver_EndsTheLinkAsStolen()
    {
        await using var peer = new FakePeer(new FakePeerOptions { FeedPath = Partition });
        Task<(int Exit, JsonElement[] Lines, string Output)> first = Run(
            peer,
            ["--epoch", "1", "--sas-lifetime", "1h", "--duration", "10s"]
        );
        // The second starts once the first is attached and has given credit.
        PeerLink? open = null;
        SpinWait
            .SpinUntil(
                () =>
                    (open = peer.Connections().SelectMany(c => c.ReceiversOn(Partition)).FirstOrDefault(l => l.Granted))
                        is not null,
                TimeSpan.FromSeconds(10)
            )
            .ShouldBeTrue();
        open.ShouldNotBeNull().Epoch.ShouldBe(1);
        await Run(peer, ["--epoch", "2", "--sas-lifetime", "1h", "--duration", "1s"]);
        (int exit, JsonElement[] lines, string output) = await first;
        exit.ShouldBe(0, output);
        Text(Events(lines, "link-close").ShouldHaveSingleItem(), "condition").ShouldBe("amqp:link:stolen", output);
    }

    [Fact]
    public async Task Options_OneThatIsWrong_EndsWithoutARecordAndIsNotRepeated()
    {
        var start = new ProcessStartInfo(s_binary, ["receive", "--auth", "some-secret"])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using Process p = Process.Start(start)!; // Start returns a process for a file name
        Task<string> error = p.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        (await p.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken)).ShouldBeEmpty();
        await p.WaitForExitAsync(TestContext.Current.CancellationToken);
        p.ExitCode.ShouldBe(2);
        (await error).ShouldContain("--auth");
        (await error).ShouldNotContain("some-secret");
    }

    [Fact]
    public async Task Deliveries_BeyondTheFirstCredit_KeepComing()
    {
        await using var peer = new FakePeer();
        peer.Enqueue(Partition, Messages.Events(450));
        (int _, JsonElement[] lines, string output) = await Run(peer, ["--sas-lifetime", "1h", "--duration", "2s"]);
        JsonElement[] deliveries = Events(lines, "delivery");
        deliveries.Select(d => d.GetProperty("delivered").GetInt32()).ShouldBe(Enumerable.Range(1, 450), output);
        output.ShouldNotContain("decodeFailed");
        JsonElement[] grants = Events(lines, "grant");
        grants[0].GetProperty("allowedAfter").GetInt32().ShouldBe(100);
        grants.Length.ShouldBeGreaterThan(4);
    }
}
