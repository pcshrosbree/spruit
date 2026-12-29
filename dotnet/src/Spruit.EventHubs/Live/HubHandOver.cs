using System.Runtime.ExceptionServices;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Live;

/// <summary>
/// One token that is being handed over on one connection: who is interested, what came of it, and how to stop it. It is the only note of all that. What is needed
/// to tell those who wait is made with it, before anything is reserved.
/// </summary>
/// <param name="seat">The connection.</param>
/// <param name="token">The token.</param>
internal sealed class HubHandOver(HubSeatState seat, HubToken token)
{
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private HubTokenResult _result;
    private Exception? _failure;

    /// <summary>The connection.</summary>
    public HubSeatState Seat => seat;

    /// <summary>The token.</summary>
    public HubToken Token => token;

    /// <summary>So many openings wait for it.</summary>
    public int Openings { get; set; }

    /// <summary>Until then, the renewal waits for it too. Null if it does not.</summary>
    public TimeSpan? BackgroundUntil { get; set; }

    /// <summary>Nobody is interested any more. Nobody joins it, and its call is to be given up.</summary>
    public bool IsGivenUp { get; set; }

    /// <summary>Ends the call when nobody waits for it any more. To tell it twice does no harm.</summary>
    public WorkStop Stop { get; } = new();

    /// <summary>That was done, or is being done now.</summary>
    public bool IsToldToStop { get; set; }

    /// <summary>
    /// Waits until <see cref="Take"/> says what came of it. Then another token can go out on the connection, unless the hub was closed.
    /// </summary>
    /// <param name="stop">Fires when the caller gives up.</param>
    /// <returns>False if the caller has given up first.</returns>
    public async Task<bool> IsOverAsync(CancellationToken stop)
    {
        try
        {
            await _ended.Task.WaitAsync(stop).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>The first call says what came of it. Only under the lock.</summary>
    /// <param name="result">What came.</param>
    /// <param name="failure">What has failed, if no rule foresees it.</param>
    public void Tell(HubTokenResult result, Exception? failure = null)
    {
        if (!_ended.Task.IsCompleted)
        {
            (_result, _failure) = (result, failure);
            Waiting.End(_ended);
        }
    }

    /// <summary>What came of it.</summary>
    public HubTokenResult Take()
    {
        if (_failure is { } failure)
        {
            ExceptionDispatchInfo.Throw(failure);
        }
        return _result;
    }
}

/// <summary>
/// The background's wish for a new token, from the moment at which it is decided until its fetch is over, or until it is clear that it needs none. There is one at
/// a time, and it stays until its own end, also if the renewal has stopped meanwhile.
/// </summary>
internal sealed class HubRenewal
{
    /// <summary>The fetch has brought a token that is of use to it.</summary>
    public bool HasBrought { get; set; }

    /// <summary>It has run out of memory itself, and the reads have been told. This stays, whoever opens a receiver after that.</summary>
    public bool HasRunOut { get; set; }

    /// <summary>All receivers went for a lack of memory, and none has come since. So it is no failed attempt if it brings nothing.</summary>
    public bool IsForNobody { get; set; }

    /// <summary>The renewal has stopped. So it leaves its fetch, or joins none. It does that too if nobody receives any more, and that is not noted here.</summary>
    public bool HasToLeave { get; set; }

    /// <summary>Takes the background out of the fetch.</summary>
    public WorkStop Stop { get; } = new();
}
