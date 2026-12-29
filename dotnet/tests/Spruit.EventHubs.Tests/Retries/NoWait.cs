using System.Threading.Channels;
using Shouldly;
using Spruit.EventHubs.Retries;
using Xunit;

namespace Spruit.EventHubs.Tests.Retries;

/// <summary>Grants no wait at all if nothing else is said, and notes the numbers of the requests.</summary>
internal sealed class NoWait : IRetryStrategy
{
    public HashSet<long> Numbers { get; } = [];

    public TimeSpan Wait { get; init; }

    public Action? InWaitBefore { get; init; }

    public Action? InMaySend { get; init; }

    public Action? InEnded { get; init; }

    public List<TryResult> Results { get; } = [];

    public int Asked { get; private set; }

    private readonly Channel<TryResult> _heard = Channel.CreateUnbounded<TryResult>();

    /// <summary>Comes back when it has heard of every try that it has let go so far.</summary>
    public async Task HasHeardOfAllAsync()
    {
        for (int one = 0; one < Asked; one++)
        {
            await _heard
                .Reader.ReadAsync(TestContext.Current.CancellationToken)
                .AsTask()
                .WaitAsync(TimeSpan.FromMinutes(2), TestContext.Current.CancellationToken);
        }
    }

    public bool MaySend(RetryContext next)
    {
        Asked++;
        InMaySend?.Invoke();
        return true;
    }

    public TimeSpan? WaitBefore(RetryContext next)
    {
        Numbers.Add(next.RequestNumber);
        InWaitBefore?.Invoke();
        return Wait;
    }

    public void Ended(RetryContext what, TryResult result)
    {
        Results.Add(result);
        _heard.Writer.TryWrite(result).ShouldBeTrue();
        InEnded?.Invoke();
    }
}
