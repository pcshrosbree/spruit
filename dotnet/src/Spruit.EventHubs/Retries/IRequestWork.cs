using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Retries;

/// <summary>What a try has brought.</summary>
/// <param name="Outcome">How it went.</param>
/// <param name="Answer">The answer, if there is one.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct TryAnswer<T>(TryOutcome Outcome, T? Answer = default);

/// <summary>What one kind of request does, apart from when.</summary>
/// <remarks>
/// The methods with a task come back with it at once, but for a call of the program's strategy that comes first. Neither task fails: each failure is a value. A preparation is always
/// waited for. A try isn't once its <c>stop</c> fires, nor is what <c>stop</c> calls: it comes to an end by itself, with whatever memory it still writes to.
/// </remarks>
internal interface IRequestWork<T>
{
    /// <summary>The token is there and good. True if this request needs none.</summary>
    public bool HasToken { get; }

    /// <summary>
    /// Gets room and a token, as far as they are missing. Each of its waits ends by itself at the request's limit and at a cancellation, and <see cref="NotPrepared"/> says
    /// which it was. Nobody else keeps the time for it: two that do could each find another one first. The wait for room in memory counts to the limit too (decision 0093,
    /// point 11). Only a call of the program's strategy that is under way is waited for, however long it takes (decision 0126, point 10).
    /// </summary>
    /// <param name="left">The time until the request's limit. Null if it has none.</param>
    /// <param name="stop">The program's own cancellation.</param>
    /// <returns>False if no room or no token came. <see cref="NotPrepared"/> says why, if it was not for want of a token.</returns>
    public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop);

    /// <summary>
    /// The same after a granted wait. A token that has not run out is enough then, also with little time left (decision 0107, point 6).
    /// </summary>
    /// <inheritdoc cref="PrepareAsync"/>
    public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop);

    /// <summary>
    /// Why the last preparation brought nothing, if it was not for want of a token: the limit, a wait for the token that would last beyond it, a cancellation, what the
    /// strategy threw, or a lack of memory. Null otherwise.
    /// </summary>
    public RequestEnd? NotPrepared { get; }

    /// <summary>Sends the request once.</summary>
    /// <param name="report">Is told what happens in the try.</param>
    /// <param name="stop">Fires when the try is given up.</param>
    public Task<TryAnswer<T>> SendAsync(ITryReport report, CancellationToken stop);

    /// <summary>
    /// The request has decided about the try that it sent last. This comes before all that follows from it: before the strategy hears of it, before another try and before
    /// the end. What the try still does then changes nothing. It never throws, and takes no time.
    /// </summary>
    /// <param name="counts">The outcome of the try counts. False if the try was given up.</param>
    public void TryIsOver(bool counts);
}

/// <summary>
/// What a try tells while it is under way. The first two are about the time in which nothing comes from storage (decision 0093, point 3). Whoever stands
/// around a request passes all of it on, or keeps it back.
/// </summary>
internal interface ITryReport
{
    /// <summary>Bytes of the answer have come, or the request goes out again after a sign-in. The time begins anew.</summary>
    public void BeginAnew();

    /// <summary>The credential is asked. Its time does not count.</summary>
    public void StandStill();

    /// <summary>
    /// So many bytes of what was asked for are in their place, counted from where this try began. They stay if the try fails or is given up. It is never told
    /// of the last one: only a good outcome says that all is there.
    /// </summary>
    /// <param name="bytes">All so far, and not only the new ones.</param>
    public void Holds(int bytes);
}
