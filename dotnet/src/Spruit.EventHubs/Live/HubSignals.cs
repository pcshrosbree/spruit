using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Live;

/// <summary>
/// Wakes whoever waits in the middle of a try once the connection is over or the hub was closed. Nobody can ask it whether that is so: a decision goes by the fact, in a
/// step of the rules, and never by a signal. Whoever was woken looks there.
/// </summary>
internal sealed class HubOverSignal
{
    private readonly TaskCompletionSource _told = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Wakes them, and whoever comes to wait later. It fails for nothing, and calls nobody.</summary>
    public void Tell() => Waiting.End(_told);

    /// <summary>Waits until this was told, or the work has ended, or the caller gives up. It does not say which.</summary>
    /// <param name="work">The work. What comes of it is the caller's matter.</param>
    /// <param name="stop">Fires when the caller gives up.</param>
    public async Task WaitBesideAsync(Task work, CancellationToken stop)
    {
        TaskCompletionSource givenUp = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration givingUp = stop.UnsafeRegister(_ => givenUp.TrySetResult(), null);
        await using (givingUp.ConfigureAwait(false))
        {
#pragma warning disable VSTHRD003 // Whoever ends one of them needs no thread of this one.
            await Task.WhenAny(work, _told.Task, givenUp.Task).ConfigureAwait(false);
#pragma warning restore VSTHRD003
        }
    }
}

/// <summary>
/// Stops the waits for a fetch once the hub was closed. It comes just after that was noted, so nobody can ask it either: whoever comes later looks at the fact.
/// </summary>
internal sealed class HubClosingSignal
{
    private readonly WorkStop _stop = new();

    /// <summary>Stops them. Never under the lock.</summary>
    public void Tell() => _stop.Tell();

    /// <summary>For a call that takes nothing else. It is handed on, and never looked at.</summary>
    public CancellationToken ToHandToACallThatWaits() => _stop.Token;
}
