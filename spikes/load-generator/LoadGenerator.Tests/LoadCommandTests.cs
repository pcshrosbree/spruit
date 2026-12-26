using System.Text.Json;
using Azure.Identity;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Producer;
using Shouldly;
using Xunit;

namespace Spruit.Spikes.LoadGenerator.Tests;

/// <summary>The command without a hub: what it refuses, what it hands the SDK's producer, and the manifest.</summary>
public sealed class LoadCommandTests : IDisposable
{
    private const long Seed = 42;
    private const int LargeBody = 900_000;

    /// <summary>The largest message a Standard hub's link allows, which bounds a batch.</summary>
    private const long BatchLimit = 1_048_576;

    private readonly string _folder = Directory.CreateTempSubdirectory("spruit-load-generator-").FullName;
    private readonly FakeClock _clock = new();

    private string ManifestPath => Path.Combine(_folder, "manifest.json");

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Fact]
    public void Credential_Managed_IsTheManagedIdentityCredential() =>
        LoadCommand
            .Credential(new IdentityChoice(IdentityKind.ManagedIdentity, null, null, null))
            .ShouldBeOfType<ManagedIdentityCredential>();

    [Fact]
    public void Credential_ServicePrincipal_IsTheCertificateCredential() =>
        LoadCommand
            .Credential(new IdentityChoice(IdentityKind.ServicePrincipal, "tenant", "client", "/path/cert.pem"))
            .ShouldBeOfType<ClientCertificateCredential>();

    [Fact]
    public void Credential_Cli_IsTheAzureCliCredential() =>
        LoadCommand
            .Credential(new IdentityChoice(IdentityKind.AzureCli, null, null, null))
            .ShouldBeOfType<AzureCliCredential>();

    // The manifest that these commands name exists already, so a command that gets past the check under test is refused
    // for that, with another message, before it connects. The clock stands at midnight UTC on 1 January 2027.
    [Theory]
    [InlineData("--body-bytes", "0", null, "--body-bytes must be")]
    [InlineData("--count", "0", null, "--count and --batch-events must be")]
    [InlineData("--partition", "", null, "--partition must be")]
    [InlineData("--partition", " ", null, "--partition must be")]
    [InlineData("--count", "1", "2027-01-01T00:00:00Z", "has passed")]
    [InlineData("--count", "1", "2027-01-01T08:00:00+08:00", "has passed")]
    [InlineData("--count", "1", "2026-12-31T19:00:00-05:00", "has passed")]
    [InlineData("--count", "1", "2027-01-01T08:00:01+08:00", "exists; give a new file name")]
    [InlineData("--count", "1", "2026-12-31T19:00:01-05:00", "exists; give a new file name")]
    [InlineData("--count", "1", null, "exists; give a new file name")]
    public async Task Run_SomethingToRefuse_RefusedBeforeConnecting(
        string flag,
        string value,
        string? expires,
        string why
    )
    {
        File.WriteAllText(ManifestPath, "");

        UsageException refusal = await Should.ThrowAsync<UsageException>(() => RunAsync(null, expires, (flag, value)));

        refusal.Message.ShouldContain(why);
    }

    [Fact]
    public async Task Run_ManifestCannotBeMade_RefusedAndNothingAskedOrSent()
    {
        var producer = new FakeProducer(BatchLimit);

        UsageException refusal = await Should.ThrowAsync<UsageException>(() =>
            RunAsync(producer, null, ("--manifest", Path.Combine(_folder, new string('m', 300))))
        );

        refusal.Message.ShouldContain("cannot be made");
        producer.Lookups.ShouldBeEmpty();
        producer.Partitions.ShouldBeEmpty();
    }

    [Fact]
    public async Task Run_WholeLoad_SentToThePartitionAndExit0()
    {
        var producer = new FakeProducer(BatchLimit);

        int exit = await RunAsync(producer, "2027-01-02T00:00:00Z", ("--batch-events", "2"));

        exit.ShouldBe(0);
        producer.Lookups.ShouldBe(["3", "3"]);
        producer.Partitions.ShouldBe(["3", "3"]);
        producer.Sent.Select(batch => batch.Length).ShouldBe([2, 1]);
        producer.Disposed.ShouldBeTrue();
    }

    [Fact]
    public async Task Run_StopsAtItsExpiry_SendCancelledAndExit1()
    {
        // The expiry timer fires while the second send waits.
        var producer = new FakeProducer(BatchLimit) { OnSend = send => FireAt(send, 2) };

        int exit = await RunAsync(producer, "2027-01-02T00:00:00Z", ("--batch-events", "1"));

        exit.ShouldBe(1);
        producer.Lookups.ShouldBe(["3", "3"]);
        _clock.Delays.ShouldBe([TimeSpan.FromDays(1), TimeSpan.FromDays(1)]);
        JsonElement manifest = ReadManifest();
        manifest.GetProperty("stopReason").GetString()!.ShouldStartWith("SendCancelledAtExpiry");
        manifest.GetProperty("accepted").GetInt64().ShouldBe(1);
        manifest.GetProperty("inDoubtFirstIndex").GetInt64().ShouldBe(11);
        manifest.GetProperty("expires").GetDateTimeOffset().ShouldBe(_clock.Now.AddDays(1));
    }

    [Theory]
    [InlineData(0, "accepted: 3 events from index 10; none in doubt")]
    [InlineData(2, "accepted: 1 events from index 10; in doubt: indexes 11 to 11")]
    public async Task Run_ManifestCannotBeWritten_SaysWhatWasSentAndExit1(int failOnSend, string expected)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows doesn't remove a file that is open.");
        // The manifest's folder goes away during the first send.
        var producer = new FakeProducer(BatchLimit)
        {
            FailOnSend = failOnSend,
            OnSend = send =>
            {
                if (send == 1)
                {
                    Directory.Delete(_folder, recursive: true);
                }
            },
        };
        TextWriter console = Console.Error;
        using var error = new StringWriter();
        Console.SetError(error);
        int exit;
        try
        {
            exit = await RunAsync(producer, null, ("--batch-events", "1"));
        }
        finally
        {
            Console.SetError(console);
        }

        exit.ShouldBe(1);
        error.ToString().ShouldContain("could not be written: IOException: the file is gone");
        error.ToString().ShouldContain(expected);
    }

    [Theory]
    [InlineData(null, 1_024)]
    [InlineData("8", 8)]
    [InlineData("900000", 900_000)]
    [InlineData("1000000", 1_000_000)]
    public void BodyBytes_SizeTheGeneratorCanMake_Taken(string? value, int expected) =>
        LoadCommand.BodyBytes(BodyFlags(value)).ShouldBe(expected);

    [Theory]
    [InlineData("0")]
    [InlineData("-8")]
    [InlineData("900001")]
    [InlineData("1000008")]
    [InlineData("4294968320")] // 1,024 once cut to 32 bits
    [InlineData("large")]
    public void BodyBytes_SizeTheGeneratorCannotMake_AUsageError(string value) =>
        Should.Throw<UsageException>(() => LoadCommand.BodyBytes(BodyFlags(value)));

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    public async Task TryAdd_BodyUnder8Bytes_RefusedWhateverMadeTheEvent(int bodyBytes)
    {
        using ILoadBatch batch = await new PartitionTarget(new FakeProducer(BatchLimit), "0").CreateBatchAsync(
            TestContext.Current.CancellationToken
        );

        Should
            .Throw<ArgumentException>(() => batch.TryAdd(new GeneratedEvent(0, new byte[bodyBytes], [])))
            .Message.ShouldContain("a body of at least 8 bytes");
        batch.Count.ShouldBe(0);
    }

    [Fact]
    public async Task Send_SmallBodies_EveryEventReachesThePartitionAsGenerated()
    {
        var producer = new FakeProducer(BatchLimit);

        LoadOutcome outcome = await SendAsync(producer, count: 5, 8);

        outcome.ShouldBe(new LoadOutcome(5, null, null, LoadStop.None));
        producer.Partitions.ShouldBe(["3"]);
        EventData[] sent = producer.Sent.ShouldHaveSingleItem();
        for (int i = 0; i < 5; i++)
        {
            GeneratedEvent generated = EventGenerator.Generate(Seed, i, 8);
            IDictionary<string, object> properties = sent[i].Properties;
            properties.Count.ShouldBe(generated.Properties.Count);
            Hash(
                    sent[i].EventBody.ToArray(),
                    [.. generated.Properties.Select(p => KeyValuePair.Create(p.Key, properties[p.Key]))]
                )
                .ShouldBe(Hash(generated.Body, generated.Properties));
        }
    }

    [Fact]
    public async Task Send_LargeBodiesInBatchesOf1MiB_OneEventEach()
    {
        var producer = new FakeProducer(BatchLimit);

        LoadOutcome outcome = await SendAsync(producer, count: 5, LargeBody);

        outcome.ShouldBe(new LoadOutcome(5, null, null, LoadStop.None));
        producer
            .Sent.Select(batch => batch.ShouldHaveSingleItem().Properties[EventGenerator.IndexProperty])
            .ShouldBe([0L, 1L, 2L, 3L, 4L]);
    }

    [Fact]
    public async Task Send_LargestBody_FitsABatchOf1MiB()
    {
        LoadOutcome outcome = await SendAsync(new FakeProducer(BatchLimit), count: 2, EventGenerator.LargestBodyBytes);

        outcome.ShouldBe(new LoadOutcome(2, null, null, LoadStop.None));
    }

    [Fact]
    public async Task Send_EventLargerThanABatch_StopsSayingWhichEventAndSendsNothing()
    {
        var producer = new FakeProducer(LargeBody);

        LoadOutcome outcome = await SendAsync(producer, count: 5, LargeBody);

        outcome.Accepted.ShouldBe(0);
        outcome.Stop.ShouldBe(LoadStop.MakeFailed);
        outcome
            .Error.ShouldNotBeNull()
            .Message.ShouldBe("event 0, with a body of 900000 bytes, does not fit in an empty batch");
        producer.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task Manifest_WholeLoad_RecordsWhatWasSentAndWhere()
    {
        JsonElement manifest = await LoadAsync(new FakeProducer(BatchLimit));

        manifest.GetProperty("schema").GetString().ShouldBe("spruit-load-manifest-1");
        manifest.GetProperty("seed").GetInt64().ShouldBe(Seed);
        manifest.GetProperty("generationRule").GetInt32().ShouldBe(2);
        manifest.GetProperty("bodyBytes").GetInt32().ShouldBe(LargeBody);
        manifest.GetProperty("requested").GetInt64().ShouldBe(3);
        manifest.GetProperty("accepted").GetInt64().ShouldBe(3);
        manifest.GetProperty("firstIndex").GetInt64().ShouldBe(10);
        manifest.GetProperty("lastIndex").GetInt64().ShouldBe(12);
        manifest.GetProperty("inDoubtFirstIndex").ValueKind.ShouldBe(JsonValueKind.Null);
        manifest.GetProperty("namespace").GetString().ShouldBe("example");
        manifest.GetProperty("hub").GetString().ShouldBe("hub");
        manifest.GetProperty("partition").GetString().ShouldBe("3");
        manifest.GetProperty("lastSequenceBefore").GetInt64().ShouldBe(100);
        manifest.GetProperty("lastSequenceAfter").GetInt64().ShouldBe(103);
        manifest.GetProperty("verification").GetString().ShouldBe("sent");
        manifest.GetProperty("expectedFirstSequence").GetInt64().ShouldBe(101);
        manifest.GetProperty("expectedLastSequence").GetInt64().ShouldBe(103);
        manifest.GetProperty("stopReason").ValueKind.ShouldBe(JsonValueKind.Null);
        manifest
            .GetProperty("commandLine")
            .EnumerateArray()
            .Select(a => a.GetString())
            .ShouldBe([
                "load-generator",
                "--namespace",
                "example.servicebus.windows.net",
                "--hub",
                "hub",
                "--partition",
                "3",
                "--identity",
                "cli",
                "--seed",
                "42",
                "--count",
                "3",
                "--start-index",
                "10",
                "--manifest",
                ManifestPath,
                "--body-bytes",
                "900000",
            ]);
        manifest
            .GetProperty("versions")
            .GetProperty("Azure.Messaging.EventHubs")
            .GetString()!
            .ShouldStartWith("5.12.2");
    }

    [Fact]
    public async Task Manifest_SendFailed_RecordsTheBatchInDoubtAndWhy()
    {
        JsonElement manifest = await LoadAsync(new FakeProducer(BatchLimit) { FailOnSend = 2 });

        manifest.GetProperty("accepted").GetInt64().ShouldBe(1);
        manifest.GetProperty("lastIndex").GetInt64().ShouldBe(10);
        manifest.GetProperty("inDoubtFirstIndex").GetInt64().ShouldBe(11);
        manifest.GetProperty("inDoubtLastIndex").GetInt64().ShouldBe(11);
        manifest.GetProperty("verification").GetString().ShouldBe("unverifiable");
        manifest.GetProperty("stopReason").GetString().ShouldBe("SendFailed: TimeoutException");
    }

    [Fact]
    public async Task Manifest_NothingAccepted_HasNoIndexes()
    {
        JsonElement manifest = await LoadAsync(new FakeProducer(BatchLimit) { FailOnSend = 1 });

        manifest.GetProperty("firstIndex").ValueKind.ShouldBe(JsonValueKind.Null);
        manifest.GetProperty("lastIndex").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    private static string Hash(byte[] body, IReadOnlyList<KeyValuePair<string, object>> properties)
    {
        using var hash = new EventHash();
        hash.Add(body, properties);
        return hash.Finish();
    }

    private static Flags BodyFlags(string? value) =>
        Flags.Parse(value is null ? [] : ["--body-bytes", value], ["body-bytes"]);

    private static Task<LoadOutcome> SendAsync(FakeProducer producer, long count, int bodyBytes) =>
        LoadSender.SendAsync(
            new PartitionTarget(producer, "3"),
            Seed,
            0,
            count,
            int.MaxValue,
            null,
            new FakeClock(),
            bodyBytes
        );

    /// <summary>A run of the command that sends three large events from index 10; its manifest.</summary>
    private async Task<JsonElement> LoadAsync(FakeProducer producer)
    {
        await RunAsync(producer, null, ("--body-bytes", "900000"));
        return ReadManifest();
    }

    private JsonElement ReadManifest() => JsonElement.Parse(File.ReadAllText(ManifestPath));

    /// <summary>
    /// The command, for three events from index 10 to partition 3 unless <paramref name="changes"/> says otherwise. It
    /// must not connect if <paramref name="producer"/> is null.
    /// </summary>
    private Task<int> RunAsync(FakeProducer? producer, string? expires, params (string Flag, string Value)[] changes)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["--namespace"] = "example.servicebus.windows.net",
            ["--hub"] = "hub",
            ["--partition"] = "3",
            ["--identity"] = "cli",
            ["--seed"] = "42",
            ["--count"] = "3",
            ["--start-index"] = "10",
            ["--manifest"] = ManifestPath,
        };
        foreach ((string flag, string value) in changes)
        {
            options[flag] = value;
        }
        return LoadCommand.RunAsync(
            [.. options.SelectMany(option => new[] { option.Key, option.Value })],
            name => string.Equals(name, Expiry.Variable, StringComparison.Ordinal) ? expires : null,
            (host, hub, credential) =>
            {
                host.ShouldBe("example.servicebus.windows.net");
                hub.ShouldBe("hub");
                credential.ShouldBeOfType<AzureCliCredential>();
                return producer.ShouldNotBeNull();
            },
            _clock
        );
    }

    private void FireAt(int send, int at)
    {
        if (send == at)
        {
            _clock.FireTimers();
        }
    }

    /// <summary>
    /// The SDK's producer with the service taken away. Batches are bounded by bytes, as the hub's link bounds
    /// them: an event counts as its AMQP message, encoded by the SDK, and the 8 bytes a batch adds for it. The
    /// partition's last number starts at 100.
    /// </summary>
    private sealed class FakeProducer(long limit) : EventHubProducerClient
    {
        private readonly Dictionary<EventDataBatch, List<EventData>> _batches = [];
        private int _sends;

        public List<string?> Partitions { get; } = [];

        public List<EventData[]> Sent { get; } = [];

        public int FailOnSend { get; init; }

        /// <summary>Called with each send's number, from 1, before the send is answered.</summary>
        public Action<int>? OnSend { get; init; }

        /// <summary>The partition of each question for the last number.</summary>
        public List<string> Lookups { get; } = [];

        public bool Disposed { get; private set; }

        public override ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }

        public override ValueTask<EventDataBatch> CreateBatchAsync(
            CreateBatchOptions options,
            CancellationToken cancellationToken = default
        )
        {
            Partitions.Add(options.PartitionId);
            var events = new List<EventData>();
            long bytes = 0;
            EventDataBatch batch = EventHubsModelFactory.EventDataBatch(limit, events, options, data =>
            {
                long size = data.GetRawAmqpMessage().ToBytes().ToMemory().Length + 8;
                if (bytes + size > limit)
                {
                    return false;
                }
                bytes += size;
                return true;
            });
            _batches.Add(batch, events);
            return ValueTask.FromResult(batch);
        }

        public override Task SendAsync(EventDataBatch eventBatch, CancellationToken cancellationToken = default)
        {
            _sends++;
            OnSend?.Invoke(_sends);
            cancellationToken.ThrowIfCancellationRequested();
            if (_sends == FailOnSend)
            {
                throw new TimeoutException("no answer");
            }
            Sent.Add([.. _batches[eventBatch]]);
            return Task.CompletedTask;
        }

        public override Task<PartitionProperties> GetPartitionPropertiesAsync(
            string partitionId,
            CancellationToken cancellationToken = default
        )
        {
            Lookups.Add(partitionId);
            return Task.FromResult(
                EventHubsModelFactory.PartitionProperties(
                    "hub",
                    partitionId,
                    false,
                    0,
                    100 + Sent.Sum(batch => batch.Length),
                    "0",
                    DateTimeOffset.UnixEpoch
                )
            );
        }
    }
}
