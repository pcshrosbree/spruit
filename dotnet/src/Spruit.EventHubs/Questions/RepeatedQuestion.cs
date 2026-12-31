using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Questions;

/// <summary>
/// Asks until an answer counts, or until asking again can't help. At a jump in the numbers of a live read, an answer has to reach a number (decision 0163). At a silent link, each
/// one counts as it is (decision 0166). For one caller at a time.
/// </summary>
/// <param name="hub">Asks once.</param>
/// <param name="clock">The clock.</param>
internal sealed class RepeatedQuestion(IHubQuestion hub, TimeProvider clock) : IHubQuestion
{
    /// <summary>At least so long lies between the beginnings of two questions.</summary>
    public static readonly TimeSpan Between = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The number that the newest event of an answer has to reach. An answer with a lower one is older than the event with this number, so it says nothing of what was removed
    /// before that. The same goes for one that names less than an earlier answer did. Null if each answer counts: at a silent link, one that names less is what shows another
    /// history. To be set before the question begins.
    /// </summary>
    public long? Reach { get; set; }

    /// <summary>What earlier answers have shown. An answer that doesn't reach the number comes to them. Not to be used while a question is under way.</summary>
    public ShownNumbers Shown { get; set; }

    /// <summary>Hears each answer as soon as it is there, also one that doesn't count. Null if nobody wants that. To be set while no question is under way.</summary>
    public Action<PartitionRange?>? Hears { get; set; }

    /// <summary>The last answer that did not reach the number. Null if there was none. Not to be used while a question is under way.</summary>
    public RangeAnswer? Short { get; private set; }

    /// <inheritdoc/>
    /// <returns>An answer that reaches the number, or why there is none.</returns>
    public async Task<RangeReply> AskAsync(RangeQuestion question, CancellationToken stop)
    {
        QuestionFailure? last = null;
        try
        {
            while (true)
            {
                long began = clock.GetTimestamp();
                RangeReply reply = await hub.AskAsync(question, stop).ConfigureAwait(false);
                if (reply.Answer is { } heard)
                {
                    Hears?.Invoke(heard.Range);
                }
                if (reply.Answer is { } answer ? Counts(answer.Range) : !CanHelp(reply.Failure))
                {
                    return reply.Failure is QuestionFailure.GivenUp ? reply with { LastFailure = last } : reply;
                }
                last = reply.Failure ?? QuestionFailure.InvalidAnswer;
                Shown = Shown.With(reply.Answer?.Range);
                Short = reply.Answer ?? Short;
                RequestWait wait = new(clock, began, Between, countsSilence: false, stop);
                await using (wait.ConfigureAwait(false))
                {
                    if (await wait.SettledAsync().ConfigureAwait(false) is WaitEnd.Cancelled)
                    {
                        return new RangeReply(reply.Way, QuestionFailure.GivenUp) { LastFailure = last };
                    }
                }
            }
        }
        catch (OutOfMemoryException)
        {
            // Nobody may be waiting for the task any more, so it does not fail.
            return new RangeReply(QuestionWay.Https, QuestionFailure.NoMemory);
        }
    }

    private bool Counts(PartitionRange? range) =>
        Reach is not { } reach || range?.NewestNumber >= Math.Max(reach, Shown.Newest ?? reach);

    /// <summary>Whether another try can bring an answer after this failure.</summary>
    private static bool CanHelp(QuestionFailure? why) =>
        why
            is QuestionFailure.NoConnection
                or QuestionFailure.BrokenOff
                or QuestionFailure.Busy
                or QuestionFailure.InternalError
                or QuestionFailure.InvalidAnswer;
}
