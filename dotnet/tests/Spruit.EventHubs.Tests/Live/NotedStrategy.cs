using System.Collections.Concurrent;
using System.Globalization;
using Shouldly;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>The program's strategy for the hub. It does what a test says, and notes what it was asked and told.</summary>
internal sealed class NotedStrategy : IRetryStrategy
{
    /// <summary>The wait before each try. Null for no other one.</summary>
    public TimeSpan? Wait { get; set; } = TimeSpan.Zero;

    /// <summary>After so many failed tries of a request there is no other one.</summary>
    public long Most { get; set; } = long.MaxValue;

    public bool MayGo { get; set; } = true;

    public string? ThrowsIn { get; set; }

    /// <summary>Hears of each try just before it goes out. Null if nobody has to.</summary>
    public Action<RetryContext>? BeforeTry { get; set; }

    public Exception Mistake { get; set; } = new InvalidOperationException("the program's mistake");

    /// <summary>What it was asked and told, in order.</summary>
    public ConcurrentQueue<string> Heard { get; } = new();

    /// <summary>The number of the request, for each question.</summary>
    public ConcurrentQueue<long> Numbers { get; } = new();

    public TimeSpan? WaitBefore(RetryContext next)
    {
        next.Kind.ShouldBe(RequestKind.OpenReceiver);
        Heard.Enqueue(
            string.Create(CultureInfo.InvariantCulture, $"may I, {next.FailedTries} failed")
                + (next.LastFailure is { } why ? $": {why}" : "")
        );
        Numbers.Enqueue(next.RequestNumber);
        Throw("WaitBefore");
        return next.FailedTries < Most ? Wait : null;
    }

    public bool MaySend(RetryContext next)
    {
        BeforeTry?.Invoke(next);
        Throw("MaySend");
        return MayGo;
    }

    public void Ended(RetryContext what, TryResult result)
    {
        Heard.Enqueue($"{result}");
        Throw("Ended");
    }

    private void Throw(string where)
    {
        if (string.Equals(ThrowsIn, where, StringComparison.Ordinal))
        {
            throw Mistake;
        }
    }
}
