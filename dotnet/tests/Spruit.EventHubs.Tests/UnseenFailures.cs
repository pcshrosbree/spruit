using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Shouldly;

namespace Spruit.EventHubs.Tests;

/// <summary>
/// Whether .NET tells the whole process of an exception that nobody has looked at. It does so once the task is collected. Only for tests beside which no other
/// one runs.
/// </summary>
internal static class UnseenFailures
{
    private const string Control = "nobody looks at this one";

    /// <summary>Does something, and then collects until the control was seen, and a while longer.</summary>
    /// <param name="message">The exception's.</param>
    /// <param name="cause">
    /// What may leave the exception behind. It has to call <see cref="FailAfter"/> at its end, and to be a method of its own that is not inlined, so that
    /// nothing holds its tasks afterwards.
    /// </param>
    /// <returns>Whether the process was told of an exception with this message.</returns>
    /// <exception cref="InvalidOperationException">The control was not seen, so this has seen nothing at all.</exception>
    public static async Task<bool> IsToldAsync(string message, Func<Task> cause)
    {
        ConcurrentQueue<string> told = new();
        void Note(object? sender, UnobservedTaskExceptionEventArgs what)
        {
            foreach (Exception exception in what.Exception.Flatten().InnerExceptions)
            {
                told.Enqueue(exception.Message);
            }
        }
        bool Has(string said) => told.Contains(said, StringComparer.Ordinal);
        TaskScheduler.UnobservedTaskException += Note;
        try
        {
            await cause();
            // Both can end a moment later, on other threads. So the look goes on for a while after the control was seen.
            int looksLeft = 20;
            for (int i = 0; i < 10_000 && looksLeft > 0; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                await Task.Yield();
                looksLeft -= Has(Control) ? 1 : 0;
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Note;
        }
        return Has(Control)
            ? Has(message)
            : throw new InvalidOperationException("The control was not seen, so this has seen nothing.");
    }

    /// <summary>Collects until the task is gone. .NET has told of its failure by then, if it does so at all.</summary>
    public static async Task IsGoneAsync(WeakReference task)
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

    /// <summary>The control: it fails right after this task and in the same way, and nobody looks at it.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void FailAfter(Task answer) =>
#pragma warning disable MA0134 // Nobody looks at it: that is what it is for.
        _ = Task.Run(
            async () =>
            {
                await answer.ContinueWith(
                    static _ => { },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default
                );
                throw new InvalidOperationException(Control);
            },
            CancellationToken.None
        );
#pragma warning restore MA0134
}
