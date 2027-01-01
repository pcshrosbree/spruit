using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Live;

/// <summary>
/// The question to the hub when a live link brings nothing (decision 0166), and what the read has to know for it. The rules are in <see cref="SilenceSteps"/>. For one caller at a
/// time, who closes it.
/// </summary>
internal sealed class SilentLink
{
    /// <summary>Its own, so that it never meets the question at a jump in the numbers.</summary>
    private readonly LastingQuestion _question;

    /// <summary>A reply that ends the read, and came only after its question was given up. It is set from another thread.</summary>
    private volatile RangeReply? _late;

    private LiveFailure? _end;

    /// <summary>Remembers what an answer has shown, for a later jump.</summary>
    private readonly Action<PartitionRange?> _hear;

    /// <param name="access">Has what asks the hub, the clock, and how long a silence may last.</param>
    /// <param name="question">Which partition is asked about.</param>
    /// <param name="answerTime">So long the hub has for an answer, all tries together, and so long a new receiver has to bring something.</param>
    /// <param name="hear">Is told each answer that counts, once somebody takes it.</param>
    /// <param name="hearAtOnce">Is told each answer as soon as it is there, on any thread, also if nobody takes it any more.</param>
    public SilentLink(
        HubAccess access,
        RangeQuestion question,
        TimeSpan answerTime,
        Action<PartitionRange?> hear,
        Action<PartitionRange?> hearAtOnce
    )
    {
        // Without a number to reach, each answer counts as it is. At a jump, one that names less than an earlier one is none.
        _question = new LastingQuestion(
            new RepeatedQuestion(access.Question, access.Clock) { Hears = hearAtOnce },
            question,
            answerTime,
            access.Clock
        );
        _hear = hear;
        AnswerTime = answerTime;
        Steps = new SilenceSteps(access.Silence);
    }

    public TimeSpan AnswerTime { get; }

    public SilenceSteps Steps { get; }

    /// <summary>What the read goes on from as long as the hub has given no event in it. The caller sets it.</summary>
    public SilentPlace Start { get; set; }

    /// <summary>The offset of <see cref="SilentPlace.Newest"/>, for an error that names that event.</summary>
    public string NewestOffset { get; set; } = "";

    /// <summary>
    /// The silence counts. It doesn't before the read has begun: whoever only looks whether the hub has a place has a time of their own for that (decision 0067, point 2).
    /// </summary>
    public bool Counts { get; set; }

    /// <summary>
    /// The files have stalled, and the caller waits for what the hub has at the last event (decision 0187). The first silence of each receiver lasts one answer time then. Only a later event that the hub names says
    /// something: it has held one before, so any other answer is old, or is from another history. The caller sets it.
    /// </summary>
    public bool IsAtSwitch { get; set; }

    /// <summary>
    /// The hub has named the last event as its newest one, or one that a gap item stands for already. So nothing is missing behind that without a sign. It holds for the receiver that is open. The next event then needs no proof, and a jump
    /// before it is one like any other, unless the item covers it.
    /// </summary>
    public bool IsConfirmed { get; set; }

    /// <summary>Is told each time that the hub is about to be opened. Null if nobody wants to know.</summary>
    public Action? Opens { get; init; }

    /// <summary>Is told of each message that a look at <see cref="SilentPlace.Newest"/> has brought, if its receiver is let go. Null if nobody wants to know.</summary>
    public Action<LiveReading>? Shows { get; init; }

    /// <summary>Is told that such a look has brought <see cref="SilentPlace.Newest"/> itself. Null if nobody wants to know.</summary>
    public Action? BringsNewest { get; init; }

    /// <summary>Asks, or goes on to wait for the question that is under way.</summary>
    /// <param name="stop">Fires when the caller waits no longer. The question goes on.</param>
    /// <returns>Null if the caller gave the wait up.</returns>
    /// <exception cref="OutOfMemoryException">There was not enough memory. The caller has to close this then.</exception>
    public async ValueTask<RangeReply?> AskAsync(CancellationToken stop)
    {
        RangeReply? reply = await _question.AskAsync(stop).ConfigureAwait(false);
        if (reply?.Answer is { } answer)
        {
            _hear(answer.Range);
        }
        _end ??= EndOf(reply);
        return reply;
    }

    /// <summary>
    /// Why the read can't go on after a question: what the program's own strategy threw, or a lack of memory. Null as long as there was neither. It holds also if something else came at the
    /// same time, and if the question has been given up.
    /// </summary>
    public LiveFailure? End => _end ??= EndOf(_late);

    private static bool EndsTheRead(RangeReply reply) =>
        reply.Failure is QuestionFailure.NoMemory || reply.Token?.Reason is RequestEndReason.StrategyThrew;

    /// <summary>Why the read can't go on after this reply. Null if it can, or if there is none.</summary>
    public static LiveFailure? EndOf(RangeReply? reply) =>
        reply is not null && EndsTheRead(reply) ? LiveFailure.Of(reply) : null;

    /// <summary>
    /// Ends a question that is under way, since something else has come. It waits for nothing. A reply that is there already counts like any other. One that comes later counts only if it ends the read:
    /// see <see cref="End"/>.
    /// </summary>
    /// <exception cref="OutOfMemoryException">There was not enough memory. The caller has to close this then.</exception>
    public async ValueTask GiveUpAsync()
    {
        if (_question.IsUnderWay)
        {
            await AskAsync(new CancellationToken(canceled: true)).ConfigureAwait(false);
        }
        _question.LetGo(late =>
        {
            if (EndsTheRead(late))
            {
                _late = late;
            }
        });
    }

    /// <summary>Ends a question that is under way, and nobody hears of it. To do it twice does no harm, and the next one can begin.</summary>
    public void Close() => _question.Close();
}
