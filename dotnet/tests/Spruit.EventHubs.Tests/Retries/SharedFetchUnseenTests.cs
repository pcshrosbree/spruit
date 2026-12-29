using System.Runtime.CompilerServices;
using Shouldly;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tests.Storage;
using Xunit;

namespace Spruit.EventHubs.Tests.Retries;

/// <summary>.NET tells the whole process of an exception that nobody has looked at. So no other test runs beside this one.</summary>
[Collection(WholeProcessTests.Name)]
public sealed class SharedFetchUnseenTests
{
    private const string Late = "the strategy's, after the fetch has failed";
    private static readonly TimeSpan s_longEnough = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The fetch fails by itself, and the strategy still hears of the end of its wait. If it throws then, all have heard the first failure, which counts
    /// (decision 0093, point 21). Nobody is left for the second one, and the process must not hear of it either.
    /// </summary>
    [Fact]
    public async Task JoinAsync_EndedThrowsAfterTheFetchHasFailed_OnlyTheFirstFailureIsTold() =>
        (await UnseenFailures.IsToldAsync(Late, FailTwiceAsync)).ShouldBeFalse();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task FailTwiceAsync()
    {
        InvalidOperationException first = new("the fetch's own");
        TaskCompletionSource hasThrown = new(TaskCreationOptions.RunContinuationsAsynchronously);
        NoWait strategy = new()
        {
            InEnded = () =>
            {
                hasThrown.SetResult();
                throw new InvalidOperationException(Late);
            },
        };
        SharedFetch<string> fetch = new(
            RequestKind.GetToken,
            new Broken(first),
            strategy,
            new StorageMemory(),
            TimeProvider.System
        );

        Exception heard = await Should.ThrowAsync<InvalidOperationException>(() =>
            fetch
                .JoinAsync(() => FetchNeed.ForGood, () => null, TestContext.Current.CancellationToken)
                .WaitAsync(s_longEnough, TestContext.Current.CancellationToken)
        );

        heard.ShouldBeSameAs(first);
        await hasThrown.Task.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);
        UnseenFailures.FailAfter(hasThrown.Task);
    }

    /// <summary>Its try breaks the rule that each failure is a value.</summary>
    private sealed class Broken(Exception failure) : ISharedWork<string>
    {
        public TimeSpan? OptionalFor => null;

        public Task<TryAnswer<string>> SendAsync(CancellationToken stop) => throw failure;

        public void Came(string answer, bool isUsed, FetchedFor whom) { }

        public void FailedToRenew() { }

        public void Over(Exception? exception, FetchedFor whom) { }
    }
}
