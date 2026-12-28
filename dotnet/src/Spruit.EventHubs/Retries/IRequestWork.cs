using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Retries;

/// <summary>What a try has brought.</summary>
/// <param name="Outcome">How it went.</param>
/// <param name="Answer">The answer, if there is one.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct TryAnswer<T>(TryOutcome Outcome, T? Answer = default);

/// <summary>What one kind of request does, apart from when.</summary>
/// <remarks>
/// Both methods come back at once with a task, since no time counts before that. Neither task fails: each failure is a value. If <c>stop</c> fires, nobody waits for the task any more, nor for what <c>stop</c>
/// calls. The task comes to an end by itself, with whatever memory it still writes to.
/// </remarks>
internal interface IRequestWork<T>
{
    /// <summary>The token is there and good. True if this request needs none.</summary>
    public bool HasToken { get; }

    /// <summary>Gets room and a token, as far as they are missing.</summary>
    /// <param name="left">The time until the request's limit. Null if it has none.</param>
    /// <param name="stop">Fires when nobody waits for it any more.</param>
    /// <returns>False if no token came.</returns>
    public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop);

    /// <summary>
    /// The same after a granted wait. A token that has not run out is enough then, also with little time left (decision 0107, point 6).
    /// </summary>
    /// <inheritdoc cref="PrepareAsync"/>
    public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop);

    /// <summary>
    /// The preparation ends by itself at the request's limit and at a cancellation. Then nobody else keeps the time for it: two that do could each
    /// find another one first. It gets the program's own cancellation then. Work that waits for room in memory does not keep the time: that wait counts to
    /// the request's limit (decision 0093, point 11).
    /// </summary>
    public bool KeepsTime { get; }

    /// <summary>
    /// Why the last preparation brought nothing, if it was not for want of a token: the limit, a cancellation, or what the strategy threw. Null otherwise.
    /// </summary>
    public RequestEnd? NotPrepared { get; }

    /// <summary>Sends the request once.</summary>
    /// <param name="silence">Is told of each byte of the answer, and of a sign-in in the middle of the try.</param>
    /// <param name="stop">Fires when the try is given up.</param>
    public Task<TryAnswer<T>> SendAsync(ISilence silence, CancellationToken stop);
}

/// <summary>The time in which nothing comes from storage (decision 0093, point 3).</summary>
internal interface ISilence
{
    /// <summary>Bytes of the answer have come, or the request goes out again after a sign-in. The time begins anew.</summary>
    public void BeginAnew();

    /// <summary>The credential is asked. Its time does not count.</summary>
    public void StandStill();
}
