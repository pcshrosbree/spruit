using Spruit.EventHubs.Questions;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>Gives the answers that the test has put there, one after the other, and waits for the next one if there is none.</summary>
internal sealed class ScriptedQuestion : IHubQuestion
{
    private readonly Lock _gate = new();
    private readonly Queue<RangeReply> _replies = new();
    private TaskCompletionSource _change = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _asked;
    private int _answered;

    public int Asked => Volatile.Read(ref _asked);

    /// <summary>How many of the answers were taken.</summary>
    public int Answered => Volatile.Read(ref _answered);

    public RangeQuestion? Last { get; private set; }

    /// <summary>The token of the last question.</summary>
    public CancellationToken Stop { get; private set; }

    public void Answer(RangeReply reply)
    {
        TaskCompletionSource change;
        lock (_gate)
        {
            _replies.Enqueue(reply);
            (change, _change) = (_change, new(TaskCreationOptions.RunContinuationsAsynchronously));
        }
        change.SetResult();
    }

    public async Task<RangeReply> AskAsync(RangeQuestion question, CancellationToken stop)
    {
        (Last, Stop) = (question, stop);
        Interlocked.Increment(ref _asked);
        while (true)
        {
            Task change;
            lock (_gate)
            {
                if (_replies.TryDequeue(out RangeReply? reply))
                {
                    Interlocked.Increment(ref _answered);
                    return reply;
                }
                change = _change.Task;
            }
            await change.WaitAsync(stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (stop.IsCancellationRequested)
            {
                return new RangeReply(QuestionWay.Https, QuestionFailure.GivenUp);
            }
        }
    }
}

/// <summary>A hub that says that the partition never had an event. After a break, that confirms no place, so a silent receiver is a failed try.</summary>
internal sealed class NothingConfirmed : IHubQuestion
{
    public Task<RangeReply> AskAsync(RangeQuestion question, CancellationToken stop) =>
        Task.FromResult(new RangeReply(QuestionWay.Https, new RangeAnswer(Range: null)));
}

/// <summary>A hub that has never removed anything. So each jump in the numbers is a hole.</summary>
internal sealed class NothingGone : IHubQuestion
{
    private static readonly PartitionRange s_all = new(0, long.MaxValue, "100", DateTimeOffset.UnixEpoch);

    public Task<RangeReply> AskAsync(RangeQuestion question, CancellationToken stop) =>
        Task.FromResult(new RangeReply(QuestionWay.Https, new RangeAnswer(s_all)));
}
