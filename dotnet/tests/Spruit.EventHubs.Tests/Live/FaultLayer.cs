using Spruit.EventHubs.Live;

#pragma warning disable VSTHRD003 // No thread that waits here has to do the work: the test or the hub does it.

namespace Spruit.EventHubs.Tests.Live;

/// <summary>What the layer does with openings.</summary>
internal enum OpeningFault
{
    None,

    /// <summary>It waits until the layer is told otherwise.</summary>
    Delay,

    /// <summary>It opens nothing, and gives an ending.</summary>
    Refuse,

    /// <summary>It opens for real and keeps that to itself. The caller hears nothing until it gives up.</summary>
    LoseReply,
}

/// <summary>
/// Stands around any connector and makes faults. It uses nothing but the interface, which shows that the interface lets faults in without a
/// change. It never makes up a message, and never leaves one out and goes on.
/// </summary>
internal sealed class FaultLayer(IHubConnector inner) : IHubConnector
{
    private readonly Lock _sync = new();

    /// <summary>Those that are not closed, also if the caller has not heard of them.</summary>
    private readonly List<Receiver> _receivers = [];
    private readonly HashSet<long> _cut = [];
    private readonly HashSet<long> _silent = [];
    private OpeningFault _opening;
    private TaskCompletionSource _change = NewSource();

    /// <summary>What a refused opening gives.</summary>
    public static HubEnding Refusal { get; } = new(HubEndingKind.Busy, HubStep.OpeningLink, HubCondition.ServerBusy);

    /// <summary>What happens to openings from now on, those included that are held back.</summary>
    public void SetOpening(OpeningFault fault) => Change(() => _opening = fault);

    /// <summary>
    /// Nothing comes over this connection any more, for any of its receivers. What arrives meanwhile stays in the inner receivers, within
    /// their limits. The layer takes nothing out, since that would make room for more.
    /// </summary>
    public async Task SilenceAsync(long connection)
    {
        foreach (Receiver receiver in Mark(_silent, connection))
        {
            await receiver.StopWaitAsync();
        }
    }

    /// <summary>The silence of this connection is over.</summary>
    public void EndSilence(long connection) => Change(() => _silent.Remove(connection));

    /// <summary>
    /// This connection breaks, for all of its receivers, also in a silence. What the inner receivers have comes first, up to their limits. A
    /// message that arrives while the layer collects them can be among them, in its order.
    /// </summary>
    public async Task CutAsync(long connection)
    {
        foreach (Receiver receiver in Mark(_cut, connection))
        {
            await receiver.EndAsync();
        }
    }

    public async Task<HubOpening> OpenAsync(ReceiverRequest request, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            OpeningFault fault;
            Task change;
            lock (_sync)
            {
                (fault, change) = (_opening, _change.Task);
            }
            if (fault is OpeningFault.Refuse)
            {
                return new HubOpening(Refusal);
            }
            if (fault is not OpeningFault.Delay)
            {
                return await OpenNowAsync(request, fault, stop);
            }
            await WaitAsync(change, stop);
        }
        return new HubOpening(new HubEnding(HubEndingKind.GivenUp, HubStep.Name));
    }

    private async Task<HubOpening> OpenNowAsync(ReceiverRequest request, OpeningFault fault, CancellationToken stop)
    {
        HubOpening opening = await inner.OpenAsync(request, stop);
        if (!opening.IsOpen)
        {
            return opening;
        }
        Receiver receiver = new(this, opening.Receiver, request.Limits);
        bool isCut;
        lock (_sync)
        {
            _receivers.Add(receiver);
            isCut = _cut.Contains(receiver.Connection);
        }
        if (isCut)
        {
            // It was not there when the connection was cut, so nothing can have come to it.
            receiver.End(null);
        }
        if (fault is not OpeningFault.LoseReply)
        {
            return new HubOpening(receiver);
        }
        // Nothing but the caller ends this wait.
        await WaitAsync(NewSource().Task, stop);
        receiver.Close();
        long connection = receiver.Connection;
        return new HubOpening(new HubEnding(HubEndingKind.GivenUp, HubStep.OpeningLink, Connection: connection));
    }

    /// <summary>Puts the connection among those with a fault, and gives its receivers. None, if it is there already.</summary>
    private Receiver[] Mark(HashSet<long> connections, long connection)
    {
        lock (_sync)
        {
            return connections.Add(connection)
                ? [.. _receivers.Where(receiver => receiver.Connection == connection)]
                : [];
        }
    }

    /// <summary>Changes something, and wakes everybody who waits for a change.</summary>
    private void Change(Action change)
    {
        TaskCompletionSource before;
        lock (_sync)
        {
            change();
            before = _change;
            _change = NewSource();
        }
        before.SetResult();
    }

    /// <summary>Waits until the task ends or the caller gives up.</summary>
    private static async Task WaitAsync(Task task, CancellationToken stop)
    {
        TaskCompletionSource stopped = NewSource();
        await using (stop.UnsafeRegister(_ => stopped.TrySetResult(), null))
        {
            await Task.WhenAny(task, stopped.Task);
        }
    }

    private static TaskCompletionSource NewSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// A receiver behind the layer. Whatever the inner one gives is kept first, and only then the layer decides whether it may go out. So a
    /// message that comes just when a fault begins is neither lost nor let through.
    /// </summary>
    private sealed class Receiver(FaultLayer layer, IHubReceiver inner, WaitingLimits limits) : IHubReceiver
    {
        /// <summary>What the inner receiver has given and the caller has not had yet.</summary>
        private readonly List<ReadOnlyMemory<byte>> _kept = [];
        private HubEnding? _ending;

        /// <summary>The caller has had the ending, so it stays, whatever happens to the connection.</summary>
        private bool _isEnded;
        private bool _isClosed;

        /// <summary>The wait that is open at the inner receiver, if there is one, and what ends it.</summary>
        private Task<HubDelivery>? _wait;
        private Action? _stopWait;

        public long Connection => inner.Connection;

        private bool IsCut => layer._cut.Contains(Connection);

        private bool IsSilent => layer._silent.Contains(Connection) && !IsCut;

        public async ValueTask<HubDelivery> ReceiveAsync(CancellationToken stop)
        {
            while (true)
            {
                using CancellationTokenSource stopWait = CancellationTokenSource.CreateLinkedTokenSource(stop);
                Task<HubDelivery>? wait = null;
                Task change;
                lock (layer._sync)
                {
                    if (_isClosed)
                    {
                        return default;
                    }
                    if (TryTake(out HubDelivery kept))
                    {
                        return kept;
                    }
                    change = layer._change.Task;
                    if (!IsSilent && !IsCut)
                    {
                        _stopWait = stopWait.Cancel;
                        _wait = wait = inner.ReceiveAsync(stopWait.Token).AsTask();
                    }
                }
                if (wait is not null)
                {
                    HubDelivery there = await wait;
                    EndWait(wait, there);
                    if (!there.IsGivenUp)
                    {
                        continue;
                    }
                }
                else
                {
                    // The silence has to end, or the cut has to have collected what is there.
                    await WaitAsync(change, stop);
                }
                if (stop.IsCancellationRequested)
                {
                    return default;
                }
            }
        }

        public void Close()
        {
            lock (layer._sync)
            {
                _isClosed = true;
                layer._receivers.Remove(this);
            }
            inner.Close();
            layer.Change(() => { });
        }

        /// <summary>Ends the wait at the inner receiver, if there is one. What it still brings is kept.</summary>
        public async Task StopWaitAsync()
        {
            Task<HubDelivery>? wait;
            lock (layer._sync)
            {
                wait = _wait;
                _stopWait?.Invoke();
            }
            if (wait is not null)
            {
                EndWait(wait, await wait);
            }
        }

        /// <summary>
        /// The connection has been cut. Collects what is there, message by message, until as much has come as the limits let wait. The inner
        /// receiver fills up the room that each answer makes, so what comes behind that has come later. A real ending that is there already
        /// stays.
        /// </summary>
        public async Task EndAsync()
        {
            await StopWaitAsync();
            HubEnding? ending;
            lock (layer._sync)
            {
                ending = _ending;
            }
            // What a wait has brought before is not counted, since the inner receiver has filled up the room behind it already.
            int count = 0;
            long bytes = 0;
            bool isOver = false;
            while (ending is null && !isOver)
            {
                HubDelivery there = await inner.ReceiveAsync(new CancellationToken(canceled: true));
                ending = there.Ending;
                isOver = there.IsGivenUp;
                foreach (ReadOnlyMemory<byte> message in there.Messages ?? [])
                {
                    if (count >= limits.Messages || bytes >= limits.Bytes)
                    {
                        isOver = true;
                        break;
                    }
                    count++;
                    bytes += message.Length;
                    lock (layer._sync)
                    {
                        _kept.Add(message);
                    }
                }
            }
            End(ending);
        }

        /// <summary>Closes the inner receiver, and gives the caller this ending, or that of a broken connection if there is none.</summary>
        public void End(HubEnding? ending)
        {
            inner.Close();
            layer.Change(() =>
                _ending ??= ending
                    ?? new HubEnding(HubEndingKind.ConnectionFailed, HubStep.Receiving, Connection: Connection)
            );
        }

        /// <summary>Keeps what a wait has brought, unless somebody has done that already.</summary>
        private void EndWait(Task<HubDelivery> wait, HubDelivery there)
        {
            lock (layer._sync)
            {
                if (_wait == wait)
                {
                    _kept.AddRange(there.Messages ?? []);
                    _ending ??= there.Ending;
                    _wait = null;
                    _stopWait = null;
                }
            }
        }

        private bool TryTake(out HubDelivery there)
        {
            there = default;
            if (_isEnded || (!IsSilent && _kept.Count == 0 && _ending is not null))
            {
                _isEnded = true;
                there = new HubDelivery(_ending!.Value); // It is there in both cases.
            }
            else if (!IsSilent && _kept.Count > 0)
            {
                there = new HubDelivery([.. _kept]);
                _kept.Clear();
            }
            return !there.IsGivenUp;
        }
    }
}

#pragma warning restore VSTHRD003
