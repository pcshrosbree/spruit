using System.Runtime.CompilerServices;
using Spruit.EventHubs.Live;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>
/// A connector whose receivers give what the test has put there, one after the other: what one has not given, the next one does. So a test can write down what comes
/// before a break and behind it. What the hub would give, the test has to know: <see cref="HubStandIn"/> works that out by itself.
/// </summary>
internal sealed class ScriptedConnector : IHubConnector, IHubReceiver
{
    public static readonly HubEnding GivenUp = new(HubEndingKind.GivenUp, HubStep.Tcp);

    private readonly Queue<HubDelivery> _deliveries = new();
    private readonly TaskCompletionSource _speaks = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _change = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Openings end with this. Null if they don't.</summary>
    public HubEnding? Refuses { get; set; }

    /// <summary>What comes of the next openings, before the others count. Null for one that works.</summary>
    public Queue<HubEnding?> Next { get; } = new();

    /// <summary>Openings get no answer, until <see cref="Speak"/>.</summary>
    public bool IsSilent { get; set; }

    /// <summary>A silent opening goes on also if nobody waits for it any more.</summary>
    public bool HearsNoStop { get; set; }

    public Stack<Exception> OpeningFails { get; } = new();

    public Stack<Exception> CallFails { get; } = new();

    /// <summary>The next call that has waited in vain fails with this as its wait ends. Null once it has happened, so a test can check that.</summary>
    public Exception? EndOfWaitFails { get; set; }

    /// <summary>The token of the last opening.</summary>
    public CancellationToken Stop { get; private set; }

    public int Openings => Places.Count;

    /// <summary>Where each opening was to begin.</summary>
    public List<HubPlace> Places { get; } = [];

    /// <summary>Which connection each opening was to avoid.</summary>
    public List<long?> Avoided { get; } = [];

    /// <summary>How many calls for messages have waited or brought something. A look that finds nothing and waits for nothing is none.</summary>
    public int Calls { get; private set; }

    /// <summary>The last call that could wait, as long as something else holds it.</summary>
    public WeakReference? LastWait { get; private set; }

    /// <summary>How many receivers are open.</summary>
    public int Open { get; private set; }

    /// <summary>How many were closed.</summary>
    public int Closed { get; private set; }

    /// <summary>The most that were open at the same time.</summary>
    public int MostOpen { get; private set; }

    public HubPlace Asked => Places[^1];

    public long Connection => 3;

    public void Give(params ReadOnlySpan<ReadOnlyMemory<byte>> messages)
    {
        if (messages.Length > 0)
        {
            Add(new HubDelivery(messages.ToArray()));
        }
    }

    /// <summary>Gives one delivery, and keeps only a weak hold on it.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public WeakReference GiveAndForget(params ReadOnlySpan<ReadOnlyMemory<byte>> messages)
    {
        ReadOnlyMemory<byte>[] own = messages.ToArray();
        Add(new HubDelivery(own));
        return new WeakReference(own);
    }

    public void End(HubEnding ending) => Add(new HubDelivery(ending));

    /// <summary>The silent openings are answered now, and there are no others.</summary>
    public void Speak()
    {
        IsSilent = false;
        _speaks.SetResult();
    }

    private void Add(HubDelivery delivery)
    {
        TaskCompletionSource change;
        lock (_deliveries)
        {
            _deliveries.Enqueue(delivery);
            (change, _change) = (_change, new(TaskCreationOptions.RunContinuationsAsynchronously));
        }
        change.SetResult();
    }

    public async Task<HubOpening> OpenAsync(ReceiverRequest request, CancellationToken stop)
    {
        Stop = stop;
        Places.Add(request.Place);
        Avoided.Add(request.AvoidConnection);
        if (Openings > 1_000)
        {
            throw new InvalidOperationException("It opens again and again.");
        }
        if (OpeningFails.TryPop(out Exception? failure))
        {
            throw failure;
        }
        if (IsSilent)
        {
            await _speaks
                .Task.WaitAsync(HearsNoStop ? CancellationToken.None : stop)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (!_speaks.Task.IsCompleted)
            {
                return new HubOpening(GivenUp);
            }
        }
        if ((Next.TryDequeue(out HubEnding? next) ? next : Refuses) is { } ending)
        {
            return new HubOpening(ending);
        }
        Open++;
        MostOpen = Math.Max(MostOpen, Open);
        return new HubOpening(this);
    }

    public ValueTask<HubDelivery> ReceiveAsync(CancellationToken stop)
    {
        bool isLook = stop.IsCancellationRequested;
        Task<HubDelivery> call = TakeAsync(isLook, stop);
        LastWait = isLook ? LastWait : new WeakReference(call);
        return new ValueTask<HubDelivery>(call);
    }

    private async Task<HubDelivery> TakeAsync(bool isLook, CancellationToken stop)
    {
        if (!isLook)
        {
            Calls++;
        }
        if (CallFails.TryPop(out Exception? failure))
        {
            throw failure;
        }
        while (true)
        {
            Task change;
            lock (_deliveries)
            {
                if (_deliveries.TryDequeue(out HubDelivery delivery))
                {
                    Calls += isLook ? 1 : 0;
                    return delivery;
                }
                change = _change.Task;
            }
            if (stop.IsCancellationRequested)
            {
                if (!isLook && EndOfWaitFails is { } late)
                {
                    EndOfWaitFails = null;
                    throw late;
                }
                return default;
            }
            // What comes together with the end of the wait is taken, as the hub's own receiver does it.
            await change.WaitAsync(stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    public void Close()
    {
        Open--;
        Closed++;
    }
}
