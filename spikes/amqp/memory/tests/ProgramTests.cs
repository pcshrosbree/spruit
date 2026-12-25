using System.Diagnostics;
using System.Text.Json;
using Azure.Core;
using Shouldly;
using Xunit;

namespace Spruit.Spikes.Amqp.Memory.Tests;

// The program as it is started for a run: a process of its own, with its command line and environment. The
// certificates that a process trusts are read once, so TLS can only be tried this way.
public sealed class ProgramTests : IDisposable
{
    private readonly string _ca = Path.GetTempFileName();

    public void Dispose() => File.Delete(_ca);

    private static Process Start(string arguments, string? trust = null)
    {
        var start = new ProcessStartInfo("dotnet", $"\"{typeof(MemoryProgram).Assembly.Location}\" {arguments}")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment.Remove("SSL_CERT_FILE");
        if (trust is not null)
        {
            start.Environment["SSL_CERT_FILE"] = trust;
        }

        return Process.Start(start).ShouldNotBeNull();
    }

    private static async Task<(int Exit, List<JsonElement> Lines, string Error)> RunAsync(
        string arguments,
        string? trust = null
    )
    {
        using Process p = Start(arguments, trust);
        CancellationToken stop = TestContext.Current.CancellationToken;
        Task<string> error = p.StandardError.ReadToEndAsync(stop);
        string output = await p.StandardOutput.ReadToEndAsync(stop);
        await p.WaitForExitAsync(stop);
        var lines = output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => JsonDocument.Parse(x).RootElement)
            .ToList();
        return (p.ExitCode, lines, await error);
    }

    // Starts the fake hub, asks with its port, and ends it by closing its input.
    private static async Task WithPeerAsync(string arguments, Func<string, Task> ask)
    {
        using Process peer = Start("peer " + arguments);
        string? port = await peer.StandardOutput.ReadLineAsync(TestContext.Current.CancellationToken);
        await ask(port.ShouldNotBeNull());
        peer.StandardInput.Close();
        await peer.WaitForExitAsync(TestContext.Current.CancellationToken);
        peer.ExitCode.ShouldBe(0);
    }

    private static string Text(JsonElement line, string name) => line.GetProperty(name).GetString().ShouldNotBeNull();

    [Theory]
    [InlineData("azure", "Microsoft.Azure.Amqp")]
    [InlineData("lite", "AMQPNetLite.Core")]
    public Task Memory_OverTls_RecordsWhatTheCommandLineAsksFor(string library, string package) =>
        WithPeerAsync($"--ca {_ca} --body 2000", async port =>
        {
            string run = $"memory --library {library} --port {port} --tls yes --body 2000 --partitions 3";
            (int exit, List<JsonElement> lines, string error) = await RunAsync(
                run + " --readings 10 --step 300 --sitting here --leak \"native steady 512\"",
                _ca
            );
            exit.ShouldBe(0, error);
            Text(lines[0], "mode").ShouldBe("memory");
            Text(lines[0], "library").ShouldBe(package);
            Text(lines[0], "sitting").ShouldBe("here");
            Text(lines[0], "leak").ShouldBe("native steady 512");
            Text(lines[0], "tls").ShouldStartWith("OpenSSL");
            lines[0].GetProperty("partitions").GetInt32().ShouldBe(3);
            JsonElement last = lines.Last(l =>
                l.TryGetProperty("event", out JsonElement e) && e.GetString() == "memory"
            );
            last.GetProperty("events").GetInt64().ShouldBe(3000);
            last.GetProperty("bodyBytes").GetInt64().ShouldBe(3000 * 2000);
            last.GetProperty("leaked").GetInt64().ShouldBe(2100 * 512); // from the end of the warm-up, 900 events, on
            Text(lines[^1], "result").ShouldBe("evidence recorded");
        });

    // Without the certificate among those it trusts, the program must not go on.
    [Theory]
    [InlineData("azure")]
    [InlineData("lite")]
    public Task Memory_OverTlsWithAStranger_IsInconclusive(string library) => WithPeerAsync($"--ca {_ca}", async port =>
        {
            (int exit, List<JsonElement> lines, _) = await RunAsync(
                $"memory --library {library} --port {port} --tls yes --readings 10 --step 300"
            );
            exit.ShouldBe(3);
            Text(lines[^1], "result").ShouldBe("inconclusive");
            Text(lines[^1], "why").ShouldContain("Authentication");
        });

    // The list, then the credit run with the times that the rules ask for: the run's events are the list's first.
    [Fact]
    public Task Credit_ByTheRules_BringsTheListsFirstEvents() =>
        WithPeerAsync("--count 1500 --partitions 2", async port =>
        {
            string on = $"--library lite --port {port} --partition 1";
            (int exit, List<JsonElement> lines, string error) = await RunAsync("list " + on);
            exit.ShouldBe(0, error);
            List<long> list =
            [
                .. lines.ShouldHaveSingleItem().GetProperty("sequences").EnumerateArray().Select(n => n.GetInt64()),
            ];
            list.Count.ShouldBe(1000);
            (exit, lines, error) = await RunAsync("credit " + on);
            exit.ShouldBe(0, error);
            Text(lines[0], "partition").ShouldBe("1");
            Sequences(lines, "delivery").ShouldBe(list[..223]);
            Sequences(lines, "next-event").ShouldBe([list[223]]);
            (exit, _, error) = await RunAsync($"list {on} --count 1501");
            exit.ShouldBe(3);
            error.ShouldContain("too few events");
        });

    private static IEnumerable<long> Sequences(List<JsonElement> lines, string name) =>
        lines
            .Where(l => l.TryGetProperty("event", out JsonElement e) && e.GetString() == name)
            .Select(l => l.GetProperty("sequence").GetInt64());

    [Fact]
    public Task MaySend_ExitCode_IsTheAnswer() => WithPeerAsync("", async port =>
        {
            (int exit, List<JsonElement> lines, _) = await RunAsync($"may-send --port {port}");
            exit.ShouldBe(1);
            Text(lines.ShouldHaveSingleItem(), "result").ShouldBe("opened");
        });

    [Theory]
    [InlineData("a command, then pairs")]
    [InlineData("the command is", "nonsense")]
    [InlineData("a command, then pairs", "memory", "--port")]
    [InlineData("is no new name", "memory", "port", "1")]
    [InlineData("is no new name", "memory", "--port", "1", "--port", "2")]
    [InlineData("--port needs a whole number", "memory", "--port", "-1", "--library", "azure")]
    [InlineData("--library is required", "memory", "--port", "1")]
    [InlineData("--library is azure or lite", "memory", "--port", "1", "--library", "other")]
    [InlineData("--library is azure or lite", "list", "--port", "1", "--library", "Azure")]
    [InlineData("--library is azure or lite", "takeover", "--port", "1", "--library", "other")]
    [InlineData("--leak is none", "memory", "--port", "1", "--library", "lite", "--leak", "native  steady 5")]
    [InlineData("--leak is none", "memory", "--port", "1", "--library", "lite", "--leak", "other steady 5")]
    [InlineData("--leak is none", "memory", "--port", "1", "--library", "lite", "--leak", "native other 5")]
    [InlineData("--leak is none", "memory", "--port", "1", "--library", "lite", "--leak", "native steady -5")]
    [InlineData("--leak is none", "memory", "--port", "1", "--library", "lite", "--leak", "native steady 0")]
    [InlineData("--leak is none", "memory", "--port", "1", "--library", "lite", "--leak", "native steady x")]
    [InlineData("--leak is none", "memory", "--port", "1", "--library", "lite", "--leak", "")]
    [InlineData("--dispose-delivery is yes or no", "window", "--port", "1", "--dispose-delivery", "maybe")]
    public async Task Run_WithWrongOptions_SaysWhich(string words, params string[] args)
    {
        var error = new StringWriter();
        (await MemoryProgram.RunAsync(args, _ => null, error)).ShouldBe(2);
        error.ToString().ShouldContain(words);
    }

    [Fact]
    public async Task Entra_AToken_IsAskedForEventHubsAndSentAsAJwt()
    {
        DateTimeOffset ends = DateTimeOffset.UtcNow.AddHours(1);
        string[]? asked = null;
        TokenCredential credential = DelegatedTokenCredential.Create(
            (context, _) =>
            {
                asked = context.Scopes;
                return new AccessToken("the token", ends);
            }
        );
        SpikeToken token = await new EntraTokenSource(credential).GetAsync(
            "amqp://some-name/hub",
            TestContext.Current.CancellationToken
        );
        token.ShouldBe(new SpikeToken("the token", "jwt", ends));
        asked.ShouldBe(["https://eventhubs.azure.net/.default"]);
    }

    // From event 1,000 to 11,000 at 256 bytes an event: what is kept after a share of them.
    [Theory]
    [InlineData("managed", "steady", 1000, 0)]
    [InlineData("managed", "steady", 1001, 1)]
    [InlineData("native", "steady", 3500, 2500)]
    [InlineData("native", "steps", 1999, 0)]
    [InlineData("native", "steps", 2000, 1000)]
    [InlineData("native", "steps", 3999, 2000)]
    [InlineData("managed", "late", 9999, 0)]
    [InlineData("managed", "late", 10000, 10000)]
    [InlineData("managed", "steady", 11001, 0)]
    [InlineData("none", "steady", 5000, 0)]
    public void Leak_EachShape_KeepsWhatIsOwedByThen(string kind, string shape, long events, long blocks)
    {
        var leak = new Leak(kind, shape, 256, 1000, 11000);
        leak.After(events);
        leak.Bytes.ShouldBe(blocks * 256);
    }
}
