using Spruit.EventHubs.Questions;

namespace Spruit.EventHubs.Tests.Questions;

/// <summary>Stands in for a hub that is asked how far a partition goes. It gives what a test has put there, and nothing it made up itself.</summary>
/// <param name="way">The way by which it is asked.</param>
/// <param name="connection">The number of the connection, if it is asked over one.</param>
internal sealed class QuestionStandIn(QuestionWay way, long? connection = null) : IHubQuestion
{
    private readonly Lock _sync = new();
    private readonly Dictionary<string, RangeReply> _replies = new(StringComparer.Ordinal);
    private readonly List<RangeQuestion> _asked = [];

    /// <summary>Questions still come, and nobody answers them. The caller has to give up.</summary>
    public bool IsSilent { get; init; }

    /// <summary>The questions that have come, in their order.</summary>
    public IReadOnlyList<RangeQuestion> Asked
    {
        get
        {
            lock (_sync)
            {
                return [.. _asked];
            }
        }
    }

    /// <summary>From now on this partition has this answer.</summary>
    public void Set(string partition, RangeAnswer answer) => Set(partition, new RangeReply(way, answer, connection));

    /// <summary>From now on a question about this partition fails.</summary>
    public void Set(string partition, QuestionFailure failure) =>
        Set(partition, new RangeReply(way, failure, connection));

    /// <summary>A partition without an answer does not exist.</summary>
    public async Task<RangeReply> AskAsync(RangeQuestion question, CancellationToken stop)
    {
        if (stop.IsCancellationRequested)
        {
            return new RangeReply(way, QuestionFailure.GivenUp);
        }
        RangeReply? reply;
        lock (_sync)
        {
            _asked.Add(question);
            reply = _replies.GetValueOrDefault(question.Partition);
        }
        if (IsSilent)
        {
            TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using (stop.UnsafeRegister(_ => stopped.TrySetResult(), null))
            {
                await stopped.Task;
            }
            return new RangeReply(way, QuestionFailure.GivenUp, connection);
        }
        return reply ?? new RangeReply(way, QuestionFailure.NotFound, connection);
    }

    private void Set(string partition, RangeReply reply)
    {
        lock (_sync)
        {
            _replies[partition] = reply;
        }
    }
}
