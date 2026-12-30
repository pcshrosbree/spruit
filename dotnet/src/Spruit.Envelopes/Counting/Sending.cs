namespace Spruit.Envelopes.Counting;

/// <summary>One call of the send function. Whoever lets go of it notes how the call ended.</summary>
/// <remarks>
/// It is for <c>await using</c>, and not for a plain <c>finally</c>: if memory runs out while the wait for the send is set up, an async method
/// skips that one, and the object would stay blocked.
/// </remarks>
/// <param name="note">Notes how it ended. It is called once and must not fail.</param>
internal sealed class Sending(Action<Sending> note) : IAsyncDisposable
{
    private volatile Task? _task;

    /// <summary>The task that the send function has returned.</summary>
    internal Task Task
    {
        set => _task = value;
    }

    /// <summary>
    /// Whether that task has ended well (COUNT-6). The task itself says so, and not whoever waits for it: between its end and the next step of
    /// the wait, the program can end the batch.
    /// </summary>
    internal bool HasEndedWell => _task is { IsCompletedSuccessfully: true };

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        note(this);
        return ValueTask.CompletedTask;
    }
}
