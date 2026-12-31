using System.Globalization;
using System.Text.RegularExpressions;
using Azure.Core;
using Microsoft.Azure.Amqp.Encoding;
using Microsoft.Azure.Amqp.Framing;
using Shouldly;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tests.Reading;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>
/// Puts the real receiver, AMQP and a hub on this machine in front of the stand-in. The stand-in says which events a receiver gets, and here they go over a
/// connection. For one receiver.
/// </summary>
internal sealed class AmqpHub(HubStandIn hub) : IHubConnector, IAsyncDisposable
{
    private static readonly Regex s_filter = new(
        @"^amqp\.annotation\.x-opt-(?<what>offset|sequence-number|enqueued-time) (?<compared>>=|>) '(?<value>[^']+)'$",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
        TimeSpan.FromSeconds(10)
    );

    private readonly FakePartition _partition = new();
    private FakeHub? _served;
    private IHubReceiver? _source;
    private IHubReceiver? _opened;
    private bool _isSilent;
    private bool _hasLeft;
    private bool _hasAnswered;
    private int _given;

    /// <summary>The stand-in's receiver has one caller at a time.</summary>
    private readonly SemaphoreSlim _one = new(1);

    public async Task<HubOpening> OpenAsync(ReceiverRequest request, CancellationToken stop)
    {
        _partition.Confirms = asked => Decide(request, asked);
        HubConnector connector = new(new OneToken(), new OneTry(), new SetClock(), async (host, _) =>
        {
            host.ShouldBe(request.Namespace);
            _served = await FakeHub.StartAsync(desk: new FakeTokenDesk(), partition: _partition);
            return new HubStreamOpening(_served.Client);
        });
        HubOpening opening = await connector.OpenAsync(request, stop);
        _opened = opening.Receiver;
        await SendAsync();
        return opening;
    }

    /// <summary>
    /// The hub goes by what has come over the connection. That has to be all that the test has asked for: two places can begin with the same event.
    /// </summary>
    /// <returns>What it confirms. By the protocol, a hub that refuses a link answers without a source, and ends the link then.</returns>
    private Source? Decide(ReceiverRequest request, Source asked)
    {
        string[] address = $"{asked.Address}".Split('/');
        address.Length.ShouldBe(5);
        (address[1], address[3]).ShouldBe(("ConsumerGroups", "Partitions"));
        ReceiverRequest heard = request with
        {
            Hub = address[0],
            ConsumerGroup = address[2],
            Partition = address[4],
            Place = PlaceOf(asked),
        };
        heard.ShouldBe(request);
#pragma warning disable VSTHRD002 // The stand-in answers at once.
        HubOpening there = hub.OpenAsync(heard, CancellationToken.None).GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
        _source = there.Receiver;
        if (there.Ending is { } refused)
        {
            _partition.RefusesWith = NameOf(refused.Condition);
            return null;
        }
        return asked;
    }

    private static HubPlace PlaceOf(Source asked)
    {
        object filter = asked.FilterSet.ShouldHaveSingleItem().Value;
        Match words = s_filter.Match($"{filter.ShouldBeOfType<DescribedType>().Value}");
        words.Success.ShouldBeTrue($"The hub does not know the filter {filter}.");
        if (words.Groups["what"].Value is "enqueued-time")
        {
            words.Groups["compared"].Value.ShouldBe(">");
            long milliseconds = long.Parse(words.Groups["value"].Value, CultureInfo.InvariantCulture);
            return HubPlace.After(DateTimeOffset.FromUnixTimeMilliseconds(milliseconds));
        }
        (bool isNumber, bool isAt, string value) = (
            words.Groups["what"].Value is "sequence-number",
            words.Groups["compared"].Value is ">=",
            words.Groups["value"].Value
        );
        return (isNumber, isAt) switch
        {
            (true, true) => HubPlace.At(long.Parse(value, CultureInfo.InvariantCulture)),
            (true, false) => HubPlace.After(long.Parse(value, CultureInfo.InvariantCulture)),
            (false, false) when value is "-1" => HubPlace.Beginning,
            (false, true) => HubPlace.At(value),
            _ => HubPlace.After(value),
        };
    }

    /// <summary>The opening is over, whatever came of it. <see cref="AmqpLine"/> sets it, once it knows the receiver.</summary>
    public bool HasAnswered
    {
        get => Volatile.Read(ref _hasAnswered);
        set => Volatile.Write(ref _hasAnswered, value);
    }

    /// <summary>So many messages have gone to the receiver, or are on their way.</summary>
    public int Given => Volatile.Read(ref _given);

    /// <summary>Somebody has connected to it.</summary>
    public bool HasConnected => _served is not null;

    /// <summary>So many messages it has sent.</summary>
    public int Sent => (int)_partition.Sent;

    /// <summary>
    /// Ends when the client has said that it closes the connection, which the hub reads in a silence too. There may never have been one. Nothing is sent after that.
    /// </summary>
    public async Task HasNoClientAsync(CancellationToken stop)
    {
        while (_served is not null && !_hasLeft)
        {
            _hasLeft = await _served.NextAsync(stop) is Close;
        }
    }

    /// <summary>
    /// What has arrived at the stand-in goes over the connection. Ends when the hub has heard what the client had asked for, and the client has read what it got,
    /// but for a silence.
    /// </summary>
    public async Task HasArrivedAsync()
    {
        if (!_hasLeft)
        {
            await SendAsync();
            await HasReadAllAsync();
        }
    }

    /// <summary>The hub ends the receiver. What it had sent before comes first.</summary>
    public async Task EndAsync(HubEndingKind kind, HubCondition condition)
    {
        await HasArrivedAsync();
        hub.Partition().EndReceivers(kind, condition);
        await _partition.DetachAsync(NameOf(condition));
        await HasReadAllAsync();
    }

    public async Task FallSilentAsync()
    {
        _isSilent = true;
        await Served.FallSilentAsync();
    }

    public async Task ResumeAsync()
    {
        _isSilent = false;
        await Served.ResumeAsync();
        await HasReadAllAsync();
    }

    /// <summary>
    /// The connection breaks. What was held back in a silence is lost. Ends when the client has closed its own end, since it has noticed that. The receiver on it
    /// can hear so a moment later.
    /// </summary>
    public async Task BreakAsync()
    {
        Served.StopSending();
#pragma warning disable VSTHRD003 // The hub's own reading ends it, and needs no thread of whoever waits.
        await Served.Closed;
#pragma warning restore VSTHRD003
    }

    private FakeHub Served => _served ?? throw new InvalidOperationException("Nobody has come yet.");

    /// <summary>
    /// The client's last request can still be on its way. When it answers the first echo, the hub has heard that request, and has sent what it asked for. When it
    /// answers the second one, it has read that too.
    /// </summary>
    private async Task HasReadAllAsync()
    {
        if (_opened is not null && !_isSilent)
        {
            await _partition.HasReadAllAsync();
            await _partition.HasReadAllAsync();
        }
    }

    private static string? NameOf(HubCondition condition) =>
        condition switch
        {
            HubCondition.None => null,
            HubCondition.ArgumentError => "com.microsoft:argument-error",
            HubCondition.DetachForced => "amqp:link:detach-forced",
            HubCondition.LinkStolen => "amqp:link:stolen",
            HubCondition.ServerBusy => "com.microsoft:server-busy",
            _ => throw new InvalidOperationException($"No test has needed the name of {condition} yet."),
        };

    /// <summary>What has come to the stand-in's receiver goes on to the real one. A test calls it after it has let events arrive.</summary>
    public async Task SendAsync()
    {
        await _one.WaitAsync();
        try
        {
            while (
                _source is not null
                && (await _source.ReceiveAsync(new CancellationToken(canceled: true))).Messages is { } messages
            )
            {
                Interlocked.Add(ref _given, messages.Count);
                await _partition.ArriveAsync([.. messages.Select(static one => one.ToArray())]);
            }
        }
        finally
        {
            _one.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _opened?.Close();
        _source?.Close();
        if (_served is not null)
        {
            await _served.DisposeAsync();
        }
        _partition.Dispose();
        _one.Dispose();
    }

    private sealed class OneToken : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Spruit must not block a thread.");

        public override ValueTask<AccessToken> GetTokenAsync(
            TokenRequestContext requestContext,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(new AccessToken("made up", DateTimeOffset.UnixEpoch.AddHours(1)));
    }

    private sealed class OneTry : IRetryStrategy
    {
        public TimeSpan? WaitBefore(RetryContext next) => next.FailedTries == 0 ? TimeSpan.Zero : null;
    }
}
