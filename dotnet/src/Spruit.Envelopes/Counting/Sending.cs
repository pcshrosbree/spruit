namespace Spruit.Envelopes.Counting;

/// <summary>One call of the send function. Whoever lets go of it notes how the call ended.</summary>
/// <remarks>
/// It is for <c>await using</c>, and not for a plain <c>finally</c>: if memory runs out while the wait for the send is set up, an async method
/// skips that one, and the object would stay blocked.
/// </remarks>
/// <param name="note">Notes how it ended. It is called once and must not fail.</param>
internal sealed class Sending(Action<Sending> note) : IAsyncDisposable
{
    /// <summary>The task that the send function has returned.</summary>
    private volatile Task? _task;

    /// <summary>
    /// Whether that task has ended well (COUNT-6). The task itself says so, and not whoever waits for it: between its end and the next step of
    /// the wait, the program can end the batch.
    /// </summary>
    internal bool HasEndedWell => _task is { IsCompletedSuccessfully: true };

    /// <summary>What was noted. The task can still end well after that, and then it doesn't count.</summary>
    internal bool WasConfirmed { get; set; }

    /// <summary>Calls the function, waits for its task, and lets go of this. What went wrong is given, and not thrown.</summary>
    /// <returns>What came out of the function or the wait. Null if the task ended well, or if there was no task.</returns>
    internal async Task<Exception?> EndAsync<TState>(
        TState state,
        Func<TState, CancellationToken, Task?> send,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await using (this.ConfigureAwait(false))
            {
                if (send(state, cancellationToken) is { } sent)
                {
                    // Before this step, nobody else can know that the function has returned. A batch that is ended until then is not known.
                    _task = sent;
                    await sent.ConfigureAwait(false);
                }
            }
            return null;
        }
#pragma warning disable CA1031 // The program's own function ends here. Its exception goes on inside of ours.
        catch (Exception thrown)
#pragma warning restore CA1031
        {
            return thrown;
        }
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        note(this);
        return ValueTask.CompletedTask;
    }
}
