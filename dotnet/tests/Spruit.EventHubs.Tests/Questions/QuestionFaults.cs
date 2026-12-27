using Spruit.EventHubs.Questions;

#pragma warning disable VSTHRD003 // No thread that waits here has to do the work: the test does it.

namespace Spruit.EventHubs.Tests.Questions;

/// <summary>What the layer does with questions.</summary>
internal enum QuestionFault
{
    None,

    /// <summary>The question waits until the layer is told otherwise.</summary>
    Delay,

    /// <summary>Nobody is asked, and a failure is given.</summary>
    Refuse,

    /// <summary>The hub is asked, and the connection breaks before its answer is whole.</summary>
    CutOff,

    /// <summary>The hub is asked, and its answer never comes. The caller hears nothing until it gives up.</summary>
    LoseReply,
}

/// <summary>
/// Stands around any question to a hub and makes faults. It uses nothing but the interface, which shows that the interface lets faults in
/// without a change. It never makes up an answer and never changes one. A failure that is real is passed on as it is.
/// </summary>
/// <param name="inner">What it stands around.</param>
/// <param name="way">The way by which that one asks.</param>
internal sealed class QuestionFaults(IHubQuestion inner, QuestionWay way) : IHubQuestion
{
    /// <summary>
    /// What a refusal may be. Whatever says something about the hub's contents is not among them, such as "no such consumer group": a program
    /// would believe it (decision 0118, point 3).
    /// </summary>
    private static readonly QuestionFailure[] s_refusals =
    [
        QuestionFailure.NoConnection,
        QuestionFailure.Busy,
        QuestionFailure.RightRefused,
        QuestionFailure.InternalError,
    ];

    private readonly Lock _sync = new();
    private QuestionFault _fault;
    private QuestionFailure _refusal;
    private TaskCompletionSource _change = NewSource();

    /// <summary>What happens to questions from now on, those included that are held back.</summary>
    /// <param name="fault">The fault.</param>
    /// <param name="refusal">What a refused question gives.</param>
    /// <exception cref="ArgumentOutOfRangeException">No refusal may be that.</exception>
    public void Set(QuestionFault fault, QuestionFailure refusal = QuestionFailure.Busy)
    {
        if (!s_refusals.Contains(refusal))
        {
            throw new ArgumentOutOfRangeException(nameof(refusal), refusal, "No refusal may be that.");
        }
        TaskCompletionSource before;
        lock (_sync)
        {
            (_fault, _refusal) = (fault, refusal);
            (before, _change) = (_change, NewSource());
        }
        before.SetResult();
    }

    public async Task<RangeReply> AskAsync(RangeQuestion question, CancellationToken stop)
    {
        while (true)
        {
            QuestionFault fault;
            QuestionFailure refusal;
            Task change;
            lock (_sync)
            {
                (fault, refusal, change) = (_fault, _refusal, _change.Task);
            }
            // Only now: a caller that gave up before the fault was looked at hears nothing of the fault.
            if (stop.IsCancellationRequested)
            {
                return new RangeReply(way, QuestionFailure.GivenUp);
            }
            if (fault is QuestionFault.Refuse)
            {
                return new RangeReply(way, refusal);
            }
            if (fault is not QuestionFault.Delay)
            {
                return await AskNowAsync(question, fault, stop);
            }
            await WaitAsync(change, stop);
        }
    }

    private async Task<RangeReply> AskNowAsync(RangeQuestion question, QuestionFault fault, CancellationToken stop)
    {
        RangeReply reply = await inner.AskAsync(question, stop);
        if (fault is QuestionFault.None || reply.Failure is not null)
        {
            return reply;
        }
        if (fault is QuestionFault.CutOff)
        {
            return new RangeReply(way, QuestionFailure.BrokenOff, reply.Connection);
        }
        // Nothing but the caller ends this wait.
        await WaitAsync(NewSource().Task, stop);
        return new RangeReply(way, QuestionFailure.GivenUp, reply.Connection);
    }

    /// <summary>Waits until the task ends or the caller gives up.</summary>
    private static async Task WaitAsync(Task task, CancellationToken stop)
    {
        TaskCompletionSource stopped = NewSource();
        await using (stop.UnsafeRegister(_ => stopped.TrySetResult(), null))
        {
            await Task.WhenAny(task, stopped.Task);
        }
    }

    private static TaskCompletionSource NewSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
