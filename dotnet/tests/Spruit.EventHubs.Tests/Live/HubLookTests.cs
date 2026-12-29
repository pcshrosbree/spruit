using System.Runtime.CompilerServices;
using Shouldly;
using Spruit.EventHubs.Live;
using Xunit;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>
/// The look at the end of a task that nobody waits for any more. It runs on a thread where an exception would end the program, also one for a lack of memory. A
/// test can't bring that about there, so it measures that the look takes none.
/// </summary>
[Collection(MeasuringTests.Name)]
public sealed class HubLookTests
{
    private static Task EndedAsync(string how)
    {
        if (how is "failed twice")
        {
            TaskCompletionSource twice = new();
            twice.SetException([new IOException(how), new IOException(how)]);
            return twice.Task;
        }
        if (how is "done")
        {
            TaskCompletionSource done = new();
            done.SetResult();
            return done.Task;
        }
        return how switch
        {
            "failed" => Task.FromException(new IOException(how)),
            "failed, with a result" => Task.FromException<Stream>(new IOException(how)),
            _ => Task.FromCanceled<Stream>(new CancellationToken(canceled: true)),
        };
    }

    /// <summary>What a look takes at a task that nobody has looked at before. Each task is looked at once: only the first look has something to note.</summary>
    private static long Taken<T>(Func<T> ended, Action<T> look)
        where T : Task
    {
        const int Rounds = 100;
        T[] all = new T[Allocations.Groups * Rounds];
        for (int i = 0; i < all.Length; i++)
        {
            all[i] = ended();
        }
        int next = 0;
        long taken = Allocations.InRounds(Rounds, () => look(all[next++]));
        next.ShouldBe(all.Length);
        return taken;
    }

    /// <summary>The hub's part gives it tasks with a result and without one, and .NET treats the two differently.</summary>
    [Theory]
    [InlineData("failed")]
    [InlineData("failed, with a result")]
    [InlineData("failed twice")]
    [InlineData("cancelled, with a result")]
    [InlineData("done")]
    public void LookAt_TaskThatHasEnded_ThrowsNothingAndTakesNoMemory(string how) =>
        Taken(() => EndedAsync(how), HubConnection.LookAt).ShouldBe(0);

    [Theory]
    [InlineData("failed, with a result")]
    [InlineData("cancelled, with a result")]
    public void CloseWhatCame_NoStreamHasCome_TakesNoMemory(string how) =>
        Taken(() => (Task<Stream>)EndedAsync(how), HubStream.CloseWhatCame).ShouldBe(0);

    /// <summary>.NET counts the failure as seen, so it doesn't tell the program of it once the task is collected.</summary>
    [Theory]
    [InlineData("a task")]
    [InlineData("a task with a result")]
    [InlineData("a stream that nobody waits for")]
    public async Task Observe_FailsWhenNobodyWaits_TheProgramIsNotTold(string what)
    {
        // No other test leaves a failure with this text.
        string message = $"it failed when nobody waited any more: {what}";

        bool isTold = await UnseenFailures.IsToldAsync(message, async () =>
        {
            await IsGoneAsync(FailLate(what, message));
            // The control comes only now. So .NET would have told of the other one before it.
            UnseenFailures.FailAfter(Task.CompletedTask);
        });

        isTold.ShouldBeFalse();
    }

    /// <summary>Collects until the task is gone. .NET has told of its failure by then, if it does so at all.</summary>
    private static async Task IsGoneAsync(WeakReference task)
    {
        long began = TimeProvider.System.GetTimestamp();
        while (task.IsAlive)
        {
            TimeProvider.System.GetElapsedTime(began).ShouldBeLessThan(TimeSpan.FromMinutes(2));
            await Task.Yield();
            GC.Collect();
        }
        // .NET tells of it from there.
        GC.WaitForPendingFinalizers();
    }

    /// <summary>Fails a task that nobody waits for. This is a method of its own, so that nothing holds the task afterwards.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference FailLate(string what, string message)
    {
        if (what is "a task")
        {
            TaskCompletionSource plain = new(TaskCreationOptions.RunContinuationsAsynchronously);
            HubConnection.Observe(plain.Task);
            plain.SetException(new IOException(message));
            return new WeakReference(plain.Task);
        }
        TaskCompletionSource<Stream> source = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (what is "a task with a result")
        {
            HubConnection.Observe(source.Task);
        }
        else
        {
            HubStream.CloseOnceThere(source.Task);
        }
        source.SetException(new IOException(message));
        return new WeakReference(source.Task);
    }
}
