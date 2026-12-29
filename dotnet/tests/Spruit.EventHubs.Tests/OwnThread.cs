using Shouldly;
using Xunit;

namespace Spruit.EventHubs.Tests;

/// <summary>
/// For tests that spin, or block a thread until another one has done something. All tests share the threads of .NET's pool, and beyond a minimum it adds them slowly.
/// So a test that needs several of them at once can wait long for one more, and meanwhile keeps the others from all tests. The project file sets that minimum.
/// </summary>
internal static class OwnThread
{
    /// <summary>Of real time. What does not end fails the test, and does not hold it up for ever.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromMinutes(2);

    /// <summary>Runs this on a new thread, which is none of the pool's.</summary>
    public static Task<T> RunAsync<T>(Func<T> work) =>
        Task.Factory.StartNew(
            work,
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        );

    /// <summary>The same for work that gives nothing.</summary>
    public static Task RunAsync(Action work) =>
        Task.Factory.StartNew(
            work,
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        );
}

/// <summary>Something that a test lets block its thread, and lets go again. For a strategy, a credential or a callback that takes its time.</summary>
internal sealed class Blocked : IDisposable
{
    private const int LetGoFirst = 1;
    private const int GivenUpFirst = 2;

    private readonly ManualResetEventSlim _goesOn = new();
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Which of the two came first. Zero as long as it blocks.</summary>
    private int _end;

    /// <summary>Ends once a thread has come here.</summary>
#pragma warning disable VSTHRD003 // It needs no thread of whoever waits.
    public Task Reached => _reached.Task.WaitAsync(OwnThread.Limit, TestContext.Current.CancellationToken);
#pragma warning restore VSTHRD003

    /// <summary>Blocks this thread until <see cref="LetGo"/>. Whoever comes later goes on at once.</summary>
    public void Wait() => Wait(OwnThread.Limit);

    /// <summary>The same with a limit of its own.</summary>
    public void Wait(TimeSpan limit)
    {
        _reached.TrySetResult();
        if (!_goesOn.Wait(limit) && Interlocked.CompareExchange(ref _end, GivenUpFirst, 0) == 0)
        {
            throw new TimeoutException("the test has not let this go on");
        }
    }

    /// <summary>
    /// Lets it go on. If it has given up before that, the test hasn't shown what it was to show, and fails here: whoever is tested can have caught the exception.
    /// </summary>
    public void LetGo()
    {
        int before = Interlocked.CompareExchange(ref _end, LetGoFirst, 0);
        _goesOn.Set();
        before.ShouldNotBe(GivenUpFirst, "this has blocked its thread for longer than the limit");
    }

    /// <summary>For a test that has failed before it came to <see cref="LetGo"/>: nobody blocks a thread for it any more.</summary>
#pragma warning disable IDISP006, CA2213 // Somebody can still wait for it. Without a wait handle it holds nothing that would have to be given back.
    public void Dispose() => _goesOn.Set();
#pragma warning restore IDISP006, CA2213
}

public sealed class BlockedTests
{
    /// <summary>Whoever is tested catches what the strategy throws. The test hears of it all the same.</summary>
    [Fact]
    public void LetGo_ItHasGivenUpBefore_Fails()
    {
        using Blocked blocked = new();
        Should.Throw<TimeoutException>(() => blocked.Wait(TimeSpan.Zero));

        Should.Throw<ShouldAssertException>(blocked.LetGo);
    }

    [Fact]
    public async Task LetGo_ItStillBlocks_LetsItGoOn()
    {
        using Blocked blocked = new();
        Task blocks = OwnThread.RunAsync(blocked.Wait);
        await blocked.Reached;
        blocks.IsCompleted.ShouldBeFalse();

        blocked.LetGo();

        await blocks.WaitAsync(OwnThread.Limit, TestContext.Current.CancellationToken);
    }
}
