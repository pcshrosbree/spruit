namespace Spruit.EventHubs.Live;

/// <summary>The program's token and a limit, together.</summary>
internal sealed class LimitedTime : IDisposable
{
    private readonly CancellationTokenSource _limit;
    private readonly CancellationTokenSource _both;

    public LimitedTime(TimeSpan limit, TimeProvider clock, CancellationToken stop)
    {
        _limit = new CancellationTokenSource(limit, clock);
        _both = CancellationTokenSource.CreateLinkedTokenSource(stop, _limit.Token);
    }

    public CancellationToken Token => _both.Token;

    /// <summary>Cancels what still has the token, and disposes of both then.</summary>
    public void GiveUp()
    {
        HubSignIn.StopAndLetGo(_both);
        Dispose();
    }

    public void Dispose()
    {
        _both.Dispose();
        _limit.Dispose();
    }
}
