using System.Collections.Concurrent;
using Azure.Core;
using Microsoft.Azure.Amqp.Framing;
using Shouldly;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tests.Reading;
using Xunit;
using static Spruit.EventHubs.Tests.Live.AmqpBytes;
using static Spruit.EventHubs.Tests.Live.SignInStage;

#pragma warning disable IDISP001, IDISP003 // The class closes what it has opened.
#pragma warning disable VSTHRD003 // The tests start something, do something else meanwhile, and wait for it only then.

namespace Spruit.EventHubs.Tests.Live;

/// <summary>
/// An opening of a receiver needs a token, and the program's strategy is asked before that is fetched. If an exception of the strategy ends the fetch, or memory runs out, the read ends with that (decision 0132, points 1 and 7).
/// The rules for the other failures of a token are as ever. Each connection that comes about has a hub of its own on this machine.
/// </summary>
public sealed class TokenFailureTests : IAsyncDisposable
{
    private readonly SetClock _clock = new();

    /// <summary>The clock stands still. So without a bound, a read that should have ended would try for ever.</summary>
    private readonly NotedStrategy _openings = new() { Most = 3 };
    private readonly TokenStrategy _tokens = new();
    private readonly Credential _credential = new();

    /// <summary>Spruit connects on a thread of its own, so the test can look while another one comes.</summary>
    private readonly ConcurrentQueue<FakeHub> _hubs = new();
    private readonly ConcurrentQueue<FakePartition> _partitions = new();
    private HubReader? _reader;

    /// <summary>The first look at the time of day behind the next connection fails with this. Spruit looks there as it hands the token over.</summary>
    private Exception? _fails;

    /// <summary>The first look behind that fails with this: the hub has the token of the next connection, and has just been asked for the receiver. Null once that has happened.</summary>
    private Exception? _failsBehindTheToken;

    public async ValueTask DisposeAsync()
    {
        _reader?.Close();
        foreach (FakeHub hub in _hubs)
        {
            await hub.DisposeAsync();
        }
        foreach (FakePartition partition in _partitions)
        {
            partition.Dispose();
        }
    }

    private static ReceiverRequest Request { get; } =
        new(
            "example.servicebus.windows.net",
            "hub",
            "$Default",
            "0",
            HubPlace.Beginning,
            new WaitingLimits(100, long.MaxValue)
        );

    private HubConnector Connector() => new(_credential, _tokens, _clock, (_, _) => ConnectAsync());

    private HubReader Reader() =>
        _reader = new HubReader(
            new HubAccess(
                Connector(),
                _openings,
                TimeSpan.FromMinutes(5),
                new StorageMemory(),
                _clock,
                new NothingConfirmed()
            ),
            Request,
            new Start.Earliest(),
            LiveMessages.MostEntries,
            answerTime: TimeSpan.FromSeconds(30)
        );

    private async Task<HubStreamOpening> ConnectAsync()
    {
        FakePartition partition = new() { Confirms = FailBehindTheToken };
        _partitions.Enqueue(partition);
        FakeHub hub = await FakeHub.StartAsync(desk: new FakeTokenDesk(), partition: partition);
        _hubs.Enqueue(hub);
        _clock.NextLookFailsWith = _fails;
        return new HubStreamOpening(hub.Client);
    }

    private Source FailBehindTheToken(Source asked)
    {
        if (_failsBehindTheToken is { } failure)
        {
            _failsBehindTheToken = null;
            _clock.NextLookFailsWith = failure;
        }
        return asked;
    }

    private static byte[] Message(long number) =>
        [.. Section(0x72, LongMap(LiveMessages.HubsOwn(number))), .. Section(0x75, Binary(1, 2, 3))];

    private static Task<PartitionItem> ReadAsync(HubReader reader) => SoonAsync(reader.ReadAsync(Cancel).AsTask());

    /// <summary>The hub of the last connection sends these, and they come out.</summary>
    private async Task ShouldGiveAsync(HubReader reader, int connections, long[] sent, params long[] given)
    {
        Task<PartitionItem> reading = ReadAsync(reader);
        await UntilAsync(() => _partitions.Count == connections || reading.IsCompleted);
        _partitions.Count.ShouldBe(connections, $"{reader.Failure?.Ending}");
        await SoonAsync(_partitions.Last().Asked);
        await SoonAsync(_partitions.Last().ArriveAsync([.. sent.Select(Message)]));
        (await reading).ShouldBe(PartitionItem.Events, $"{reader.Failure?.Ending}");
        reader.Events.Select(static one => one.SequenceNumber).ShouldBe(given);
    }

    /// <summary>A read that has yet to open its first receiver, or one that has had event 5 and whose connection has broken behind it.</summary>
    private async Task<HubReader> BeforeAnOpeningAsync(bool isAfterABreak)
    {
        HubReader reader = Reader();
        if (isAfterABreak)
        {
            await ShouldGiveAsync(reader, connections: 1, sent: [5], given: 5);
            _openings.Heard.Clear();
            _hubs.Last().StopSending();
        }
        return reader;
    }

    private async Task ShouldHaveNothingLeftAsync(int connections)
    {
        _hubs.Count.ShouldBe(connections);
        foreach (FakeHub hub in _hubs)
        {
            await SoonAsync(hub.Closed);
        }
        // Nobody waits for a connection to close, and it lets go of its timers a moment after the hub has seen its end.
        await UntilAsync(() => _clock.Waiting == 0);
    }

    /// <summary>The program gets the token strategy's exception. The receiver opening has sent nothing to the hub, so its strategy hears <see cref="TryResult.Abandoned"/> exactly once.</summary>
    [Theory]
    [InlineData("WaitBefore", false)]
    [InlineData("WaitBefore", true)]
    [InlineData("MaySend", false)]
    [InlineData("MaySend", true)]
    [InlineData("Ended", false)]
    [InlineData("Ended", true)]
    public async Task Read_TheStrategyThrowsInTheFetch_EndsWithThat(string where, bool isAfterABreak)
    {
        HubReader reader = await BeforeAnOpeningAsync(isAfterABreak);
        _tokens.ThrowsIn = where;

        (await ReadAsync(reader)).ShouldBe(PartitionItem.Failed);

        LiveFailure failure = reader.Failure.ShouldNotBeNull();
        RequestEnd end = failure.Tries.ShouldNotBeNull();
        (end.Reason, end.Exception).ShouldBe((RequestEndReason.StrategyThrew, _tokens.Mistake));
        failure.LastSequenceNumber.ShouldBe(isAfterABreak ? 5 : null);
        reader.LastTrouble.ShouldNotBeNull().Ending.ShouldBe(failure.Ending);
        _openings.Heard.ShouldBe(["may I, 0 failed", "Abandoned"]);
        await ShouldHaveNothingLeftAsync(connections: isAfterABreak ? 1 : 0);
    }

    /// <summary>Memory runs out in the credential, or in Spruit's own part of the fetch. That is no failure of a try, and the read ends with it.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Read_MemoryRunsOutInTheFetch_EndsWithThat(bool isInTheCredential, bool isAfterABreak)
    {
        HubReader reader = await BeforeAnOpeningAsync(isAfterABreak);
        _credential.Fails = isInTheCredential ? Lack() : null;
        _clock.NextLookFailsWith = isInTheCredential ? null : Lack();

        await Should.ThrowAsync<OutOfMemoryException>(() => ReadAsync(reader));

        _openings.Heard.ShouldBe(["may I, 0 failed", "Abandoned"]);
        await ShouldHaveNothingLeftAsync(connections: isAfterABreak ? 1 : 0);
    }

    /// <summary>The credential has given the token, and memory runs out as that goes to the hub. So a try was under way, and it has failed.</summary>
    [Fact]
    public async Task Read_MemoryRunsOutInTheHandOver_EndsWithThat()
    {
        _fails = Lack();

        await Should.ThrowAsync<OutOfMemoryException>(() => ReadAsync(Reader()));

        _clock.NextLookFailsWith.ShouldBeNull();
        _openings.Heard.ShouldBe(["may I, 0 failed", "Failed"]);
        await ShouldHaveNothingLeftAsync(connections: 1);
    }

    /// <summary>The hub has taken the token, and memory runs out as the receiver opens. That is a connection's own lack, and there is another try as ever.</summary>
    [Fact]
    public async Task Read_MemoryRunsOutBehindTheToken_OpensAgain()
    {
        _failsBehindTheToken = Lack();

        await ShouldGiveAsync(Reader(), connections: 2, sent: [5], given: 5);

        _clock.NextLookFailsWith.ShouldBeNull();
        _openings.Heard.ShouldBe(["may I, 0 failed", "Failed", "may I, 1 failed: BrokenOff", "Answered"]);
    }

    /// <summary>The caller gives the opening up while the strategy is asked, and that throws then. The exception counts, as in every request (decision 0104, point 2).</summary>
    [Fact]
    public async Task Open_TheCallerGivesUpAsTheStrategyThrows_HasTheException()
    {
        using CancellationTokenSource stop = new();
        _tokens.ThrowsIn = "WaitBefore";
#pragma warning disable MA0045, VSTHRD103, S6966 // The strategy is no asynchronous method.
        _tokens.OnThrows = () => stop.Cancel();
#pragma warning restore MA0045, VSTHRD103, S6966

        HubOpening opening = await SoonAsync(Connector().OpenAsync(Request, stop.Token));

        opening.Ending.ShouldBe(new HubEnding(HubEndingKind.NoToken, HubStep.SignIn));
        opening.Thrown.ShouldNotBeNull().Exception.ShouldBe(_tokens.Mistake);
    }

    /// <summary>Memory runs out while the token of an open receiver is renewed. That ends the read, although it waits for no token (decision 0132, point 7). An event that had come before still comes out.</summary>
    [Fact]
    public async Task Read_MemoryRunsOutInARenewal_EndsWithThat()
    {
        // It is due before the hub has been silent for too long.
        _credential.Lasts = HubSilence.Limit - TimeSpan.FromSeconds(10);
        HubReader reader = Reader();
        await ShouldGiveAsync(reader, connections: 1, sent: [5], given: 5);
        // Only the renewal fails. If the read opened the hub again after it, that would work.
        _credential.NextFailsWith = Lack();
        await UntilAsync(() => _clock.WaitsFor(HubTokenRules.Pause));
        int asked = _credential.Asked;
        FakePartition partition = _partitions.Last();
        await SoonAsync(partition.ArriveAsync(Message(6)));
        await SoonAsync(partition.HasReadAllAsync());

        _clock.Advance(HubTokenRules.Pause);
        await UntilAsync(() => _credential.Asked > asked);

        (await ReadAsync(reader)).ShouldBe(PartitionItem.Events);
        reader.Events.Select(static one => one.SequenceNumber).ShouldBe([6]);
        await Should.ThrowAsync<OutOfMemoryException>(() => ReadAsync(reader));
        _credential.Asked.ShouldBe(asked + 1);
        _openings.Heard.ShouldBe(["may I, 0 failed", "Answered"]);
        await ShouldHaveNothingLeftAsync(connections: 1);
    }

    /// <summary>The credential fails, or the strategy lets no other try of the fetch go out. Neither ends a read that has had a token before: the strategy is asked about another opening.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_TheTokenDoesNotComeAfterABreak_OpensAgain(bool isHeldBack)
    {
        HubReader reader = await BeforeAnOpeningAsync(isAfterABreak: true);
        _tokens.HoldsNextBack = isHeldBack;
        _credential.NextFailsWith = isHeldBack ? null : new InvalidOperationException("made up");

        await ShouldGiveAsync(reader, connections: 2, sent: [5, 6], given: 6);

        _openings.Heard.ShouldBe(["may I, 0 failed", "Failed", "may I, 1 failed: NoToken", "Answered"]);
    }

#pragma warning disable CA2201, MA0012 // It stands for the runtime's own one.
    private static OutOfMemoryException Lack() => new("made up");
#pragma warning restore CA2201, MA0012

    /// <summary>The program's strategy, as far as it is asked about tokens. A fetch has one try.</summary>
    private sealed class TokenStrategy : IRetryStrategy
    {
        public string? ThrowsIn { get; set; }

        /// <summary>It lets no try of the next fetch go out. False once that has happened.</summary>
        public bool HoldsNextBack { get; set; }

        public Exception Mistake { get; } = new InvalidOperationException("the program's mistake");

        /// <summary>Runs just before it throws.</summary>
        public Action? OnThrows { get; set; }

        public TimeSpan? WaitBefore(RetryContext next)
        {
            next.Kind.ShouldBe(RequestKind.GetToken);
            Throw("WaitBefore");
            bool isHeldBack = HoldsNextBack;
            HoldsNextBack = false;
            return isHeldBack || next.FailedTries > 0 ? null : TimeSpan.Zero;
        }

        public bool MaySend(RetryContext next)
        {
            Throw("MaySend");
            return true;
        }

        public void Ended(RetryContext what, TryResult result) => Throw("Ended");

        private void Throw(string where)
        {
            if (string.Equals(ThrowsIn, where, StringComparison.Ordinal))
            {
                OnThrows?.Invoke();
                throw Mistake;
            }
        }
    }

    /// <summary>Gives a token for each call, or fails.</summary>
    private sealed class Credential : TokenCredential
    {
        public TimeSpan Lasts { get; set; } = TimeSpan.FromHours(1);

        public Exception? Fails { get; set; }

        /// <summary>Only the next call fails. Null once it has.</summary>
        public Exception? NextFailsWith { get; set; }

        public int Asked { get; private set; }

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Spruit must not block a thread.");

        public override ValueTask<AccessToken> GetTokenAsync(
            TokenRequestContext requestContext,
            CancellationToken cancellationToken
        )
        {
            Asked++;
            Exception? fails = NextFailsWith ?? Fails;
            NextFailsWith = null;
            return fails is { } failure
                ? ValueTask.FromException<AccessToken>(failure)
                : ValueTask.FromResult(new AccessToken("made up", DateTimeOffset.UnixEpoch + Lasts));
        }
    }
}
