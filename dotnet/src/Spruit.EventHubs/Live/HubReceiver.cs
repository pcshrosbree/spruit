using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Framing;
using Spruit.EventHubs.Connecting;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Live;

/// <summary>
/// Reads one partition on a connection of its own. The connection and the sign-in belong to it, and end with it.
/// </summary>
/// <remarks>
/// The hub sends only what it was asked for. Each message that it was asked for counts as one of the largest, whether it has come or not. So the limit in
/// bytes holds without a look at the messages.
/// <para>
/// The first ending stands, and nothing that comes after it gets out. The library's threads only note things here, under a lock under which nobody is called.
/// </para>
/// </remarks>
internal sealed class HubReceiver : IHubReceiver
{
    /// <summary>The largest message that Spruit takes, in bytes (decision 0123, point 9).</summary>
    public const int LargestMessage = 2 * 1024 * 1024;

    private readonly HubConnection _connection;
    private readonly HubSignIn _signIn;
    private readonly HubSeat _seat;
    private readonly HubSource _source;
    private readonly long? _epoch;

    /// <summary>So many messages may wait, with those that were asked for and have not come.</summary>
    private readonly int _most;
    private readonly Lock _gate = new();

    /// <summary>The opening has nothing more to wait for. It is made before, so that a lack of memory can be told.</summary>
    private readonly TaskCompletionSource _over = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private AmqpSession? _session;
    private ReceivingAmqpLink? _link;
    private HubReceiving? _receiving;

    /// <summary>What has come and was not taken. Null if there is nothing.</summary>
    private List<ReadOnlyMemory<byte>>? _there;

    /// <summary>At most so many messages can still come of those that were asked for.</summary>
    private int _open;

    /// <summary>The number that the hub gave to the last message on this link. Null before the first one.</summary>
    private uint? _last;
    private HubStep _step = HubStep.OpeningLink;
    private HubEnding? _end;
    private bool _isClosed;

    /// <summary>Wakes whoever waits. Null if nobody does.</summary>
    private TaskCompletionSource? _waits;

    /// <param name="connection">The connection, which nobody else uses.</param>
    /// <param name="signIn">The sign-in, which nobody else uses.</param>
    /// <param name="seat">The connection at the sign-in. The hub has taken a token on it.</param>
    /// <param name="source">What to read.</param>
    /// <param name="limits">How much may wait.</param>
    /// <param name="epoch">The rank among the group's readers, or null.</param>
    public HubReceiver(
        HubConnection connection,
        HubSignIn signIn,
        HubSeat seat,
        HubSource source,
        WaitingLimits limits,
        long? epoch
    )
    {
        _connection = connection;
        _signIn = signIn;
        _seat = seat;
        _source = source;
        _epoch = epoch;
        _most = MostOf(limits);
    }

    /// <inheritdoc/>
    public long Connection => _connection.Number;

    /// <summary>How many of the largest messages fit into the limits. One always does, so that a read goes on.</summary>
    internal static int MostOf(WaitingLimits limits) =>
        (int)Math.Max(1, Math.Min(limits.Messages, limits.Bytes / LargestMessage));

    /// <summary>Opens the link to the partition. Whatever comes of it, whoever has made this closes it.</summary>
    /// <param name="stop">Fires when the caller gives up.</param>
    /// <returns>Why it is not open. Null if it is.</returns>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    public async Task<HubEnding?> OpenAsync(CancellationToken stop)
    {
        // The library can take its time until it notices the end of the connection.
        _connection.Ended.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(EndByTheHub);
        CancellationTokenRegistration givingUp = stop.UnsafeRegister(
            static receiver => ((HubReceiver)receiver!).End(HubEndingKind.GivenUp), // It gets the receiver.
            this
        );
        await using (givingUp.ConfigureAwait(false))
        {
            Task opening = OpenLinkAsync();
            LeftBehind.Observe(opening);
#pragma warning disable VSTHRD003 // The library's reading ends both, and needs no thread of whoever waits.
            await Task.WhenAny(opening, _over.Task).ConfigureAwait(false);
#pragma warning restore VSTHRD003
        }
        if (stop.IsCancellationRequested)
        {
            // Something else that waits for the same token can hold up the call from it.
            End(HubEndingKind.GivenUp);
        }
        if (Ending is { } ending)
        {
            return ending;
        }
        _receiving = _seat.Receives();
        _receiving.HasToEnd.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(EndWithoutMemoryForTheToken);
        lock (_gate)
        {
            // From now on, an ending is one of the reading. One that has come just now still belongs to the opening.
            _step = HubStep.Receiving;
            return _end;
        }
    }

    private HubEnding? Ending
    {
        get
        {
            lock (_gate)
            {
                return _end;
            }
        }
    }

    private async Task OpenLinkAsync()
    {
        try
        {
            _session = _connection.NewSession();
            _link = new ReceivingAmqpLink(_session, Settings());
            _link.RegisterMessageListener(Hear);
            _session.Closed += (_, _) => EndByTheHub();
            _link.Closed += (_, _) => EndByTheHub();
            await _session.OpenAsync(CancellationToken.None).ConfigureAwait(false);
            await _link.OpenAsync(CancellationToken.None).ConfigureAwait(false);
            if (!_source.IsConfirmedBy(_link.Settings.Source as Source))
            {
                End(HubEndingKind.BadAnswer);
            }
        }
#pragma warning disable CA1031 // The library does not say what it throws if the hub refuses. What the hub has said is looked up.
        catch (Exception failure)
#pragma warning restore CA1031
        {
            EndBy(failure);
        }
    }

    private AmqpLinkSettings Settings()
    {
        AmqpLinkSettings settings = new()
        {
            LinkName = $"partition-{Guid.NewGuid()}",
            Role = true,
            SettleType = SettleMode.SettleOnSend,
            Source = _source.ToSource(),
            Target = new Target { Address = "reader" },
            // Room is made in one place, and the library makes none by itself.
            AutoSendFlow = false,
            TotalLinkCredit = 0,
            MaxMessageSize = LargestMessage,
        };
        if (_epoch is { } epoch)
        {
            settings.Properties = new Fields { { "com.microsoft:epoch", epoch } };
        }
        return settings;
    }

    /// <summary>A message has come. The library calls this from its reading, one at a time, and holds no lock then.</summary>
    private void Hear(AmqpMessage message)
    {
        try
        {
#pragma warning disable IDISP007 // The library leaves it to whoever listens.
            using (message)
#pragma warning restore IDISP007
            {
                if (_link?.IsClosing() == true)
                {
                    // The library has found something wrong, and waits for the hub to confirm the end. What still comes then is no message to go by.
                    EndByTheHub();
                    return;
                }
                uint number = message.DeliveryId.Value;
                // The caller gets memory of its own. The library uses its own again.
                using Stream bytes = message.ToStream();
                byte[] whole = new byte[checked((int)bytes.Length)];
                bytes.ReadExactly(whole);
                // Without this, the hub could send no more after some thousands of messages.
                _link?.DisposeDelivery(message, settled: true, AmqpConstants.AcceptedOutcome);
                Take(number, whole);
            }
        }
#pragma warning disable CA1031 // The library's reading runs here. What has failed ends the read, so that nothing comes out behind a message that is missing.
        catch (Exception failure)
#pragma warning restore CA1031
        {
            EndBy(failure);
        }
    }

    private void Take(uint number, byte[] whole)
    {
        TaskCompletionSource? waits;
        lock (_gate)
        {
            if (_end is not null || _isClosed)
            {
                return;
            }
            // The hub counts the messages of a session, and this link is the only one on its session.
            if (_last is { } last && number != unchecked(last + 1))
            {
                waits = EndUnderTheLock(HubEndingKind.BadAnswer);
            }
            else
            {
                (_there ??= []).Add(whole);
                _last = number;
                _open--;
                waits = TakeWaits();
            }
        }
        Waiting.End(waits);
    }

    /// <inheritdoc/>
    public async ValueTask<HubDelivery> ReceiveAsync(CancellationToken stop)
    {
        while (true)
        {
            try
            {
                if (TakeOrAsk() is { } delivery)
                {
                    return delivery;
                }
                if (stop.IsCancellationRequested)
                {
                    return default;
                }
                await WaitAsync(stop).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // No call here fails. If one can't go on, the read ends, and the next step here says so.
            catch (Exception failure)
#pragma warning restore CA1031
            {
                EndBy(failure);
            }
        }
    }

    /// <summary>Gives what is there, and makes room for as much as may wait. This is the only place that makes room.</summary>
    /// <returns>Null if there is nothing yet.</returns>
    private HubDelivery? TakeOrAsk()
    {
        List<ReadOnlyMemory<byte>>? taken;
        int more = 0;
        lock (_gate)
        {
            if (_isClosed)
            {
                return default(HubDelivery);
            }
            taken = _there;
            _there = null;
            if (taken is null && _end is { } end)
            {
                return new HubDelivery(end);
            }
            if (_end is null && _open <= _most / 2)
            {
                // What is still open can come before the library hears of this. The new number takes the place of the old one. So together no more than the most come.
                more = _most - _open;
                _open = _most;
            }
        }
        if (more > 0)
        {
            Ask(more);
        }
        return taken is null ? null : new HubDelivery(taken);
    }

    /// <summary>Never under the lock: the library takes its own ones, and writes.</summary>
    private void Ask(int more)
    {
        try
        {
            _link?.IssueCredit((uint)more, drain: false, AmqpConstants.NullBinary);
        }
#pragma warning disable CA1031 // The library does not say what it throws on a link that is over. What was taken still gets to the caller, and the ending after it.
        catch (Exception failure)
#pragma warning restore CA1031
        {
            EndBy(failure);
        }
    }

    /// <summary>Waits until something has changed, or the caller gives up.</summary>
    private async Task WaitAsync(CancellationToken stop)
    {
        TaskCompletionSource waits;
        lock (_gate)
        {
            if (_there is not null || _end is not null || _isClosed)
            {
                return;
            }
            // A wait that has failed can have left one here. It is as good as a new one.
            waits = _waits ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        CancellationTokenRegistration givingUp = stop.UnsafeRegister(
            static waits => Waiting.End(waits as TaskCompletionSource),
            waits
        );
        await using (givingUp.ConfigureAwait(false))
        {
#pragma warning disable VSTHRD003 // Whoever changes something ends it, and needs no thread of whoever waits.
            await waits.Task.ConfigureAwait(false);
#pragma warning restore VSTHRD003
        }
        lock (_gate)
        {
            if (ReferenceEquals(_waits, waits))
            {
                _waits = null;
            }
        }
    }

    /// <summary>Whoever waits, for the caller to wake once the lock is free. Only under the lock.</summary>
    private TaskCompletionSource? TakeWaits()
    {
        TaskCompletionSource? waits = _waits;
        _waits = null;
        return waits;
    }

    /// <summary>Notes the ending, if there is none yet. Only under the lock.</summary>
    /// <returns>Whom to wake once the lock is free.</returns>
    private TaskCompletionSource? EndUnderTheLock(HubEndingKind kind, HubCondition condition = HubCondition.None)
    {
        _end ??= new HubEnding(kind, _step, condition, _connection.Number);
        return TakeWaits();
    }

    private void End(HubEndingKind kind, HubCondition condition = HubCondition.None)
    {
        TaskCompletionSource? waits;
        lock (_gate)
        {
            waits = EndUnderTheLock(kind, condition);
        }
        Waiting.End(_over);
        Waiting.End(waits);
    }

    private void EndWithoutMemory() => End(HubEndingKind.ConnectionLacksMemory);

    /// <summary>The token was being renewed. What has come before that still goes to the caller.</summary>
    private void EndWithoutMemoryForTheToken() => End(HubEndingKind.TokenLacksMemory);

    /// <summary>Something has thrown here. If the link or the connection is over, that is the reason, and otherwise the failure is one of this side.</summary>
    private void EndBy(Exception failure)
    {
        if (LackOfMemory.IsIn(failure))
        {
            EndWithoutMemory();
        }
        else if (_connection.HowItEnded is not null || _link?.IsClosing() == true || _session?.IsClosing() == true)
        {
            EndByTheHub();
        }
        else
        {
            End(HubEndingKind.Other);
        }
    }

    /// <summary>The link, its session or the connection is over. The connection's own reason goes before the others: it can be the reason for them.</summary>
    private void EndByTheHub()
    {
        if (_connection.HowItEnded is { } end)
        {
            if (end.Condition is HubCondition.None)
            {
                End(end.Kind);
            }
            else
            {
                EndBecauseOf(end.Condition);
            }
            return;
        }
        Exception? failure = _link?.TerminalException ?? _session?.TerminalException;
        if (failure is not null && LackOfMemory.IsIn(failure))
        {
            EndWithoutMemory();
            return;
        }
        Error? error = (failure as AmqpException)?.Error;
        if (error is not null && IsBrokenRule(error))
        {
            End(HubEndingKind.BadAnswer);
            return;
        }
        if (failure is not null && error is null)
        {
            End(HubEndingKind.BadAnswer);
            return;
        }
        EndBecauseOf(HubConditions.Of(error));
    }

    /// <summary>The hub has ended the link, its session or the connection, and has said this.</summary>
    private void EndBecauseOf(HubCondition said)
    {
        bool hasRunOut;
        try
        {
            // Then it is a break, whatever the hub says, unless another reader has taken over (decision 0110, point 14).
            hasRunOut = said is not HubCondition.LinkStolen && _seat.HasRunOut;
        }
#pragma warning disable CA1031 // The clock has failed. The read ends all the same, with what the hub has said.
        catch (Exception)
#pragma warning restore CA1031
        {
            hasRunOut = false;
        }
        End(hasRunOut ? HubEndingKind.TokenRanOut : KindOf(said), said);
    }

    /// <summary>The library ends a link with one of these if the hub sends more than it was asked for, or a message that is too large.</summary>
    private static bool IsBrokenRule(Error error) =>
        error.Condition.Equals(AmqpErrorCode.MessageSizeExceeded)
        || error.Condition.Equals(AmqpErrorCode.TransferLimitExceeded)
        || error.Condition.Equals(AmqpErrorCode.WindowViolation);

    /// <summary>What it means that the hub ends a receiver with this.</summary>
    private HubEndingKind KindOf(HubCondition said)
    {
        // Some hubs open the link first, and refuse it at once. So it is a refusal as long as nothing has come.
        bool isRefusal;
        lock (_gate)
        {
            isRefusal = _last is null;
        }
        return said switch
        {
            HubCondition.LinkStolen => HubEndingKind.AnotherReader,
            HubCondition.ArgumentError or HubCondition.InvalidOffset when isRefusal => HubEndingKind.PlaceRefused,
            HubCondition.ResourceLimitExceeded when isRefusal => HubEndingKind.TooManyReaders,
            _ => HubConnection.KindOf(said),
        };
    }

    /// <inheritdoc/>
    public void Close()
    {
        TaskCompletionSource? waits;
        lock (_gate)
        {
            if (_isClosed)
            {
                return;
            }
            _isClosed = true;
            _there = null;
            waits = TakeWaits();
        }
        Waiting.End(_over);
        Waiting.End(waits);
        CloseAll(_receiving, _signIn, _connection);
    }

    /// <summary>
    /// Closes what a receiver has, each part even if another one fails. The hub is told, and nobody waits for its answer. The caller is over at once, and
    /// hears of no failure: there is nothing that it could do.
    /// </summary>
    public static void CloseAll(HubReceiving? receiving, HubSignIn? signIn, HubConnection? connection)
    {
        // The connection comes first: with it, the hub's right to send ends.
        CloseOne(connection, static one => LeftBehind.Observe(one.DisposeAsync().AsTask()));
        CloseOne(receiving, static one => one.Dispose());
        CloseOne(signIn, static one => one.Close());
    }

    private static void CloseOne<T>(T? part, Action<T> close)
        where T : class
    {
        try
        {
            if (part is not null)
            {
                close(part);
            }
        }
#pragma warning disable CA1031 // A best effort. The other parts are still to be closed.
        catch (Exception)
#pragma warning restore CA1031
        {
            // It is not used any more in any case.
        }
    }
}
