using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Live;

/// <summary>What a jump in the numbers of a live read means.</summary>
internal enum Jump
{
    /// <summary>Nobody can tell yet. The hub has to be asked.</summary>
    Unknown,

    /// <summary>The hub still holds the event before the jump, so it has removed nothing behind that one. No earlier answer says otherwise.</summary>
    Hole,

    /// <summary>
    /// The hub does not hold the event before the jump any more, so events behind that one can have gone too. Or an earlier answer has named an event in the jump.
    /// </summary>
    Lost,

    /// <summary>The hub has given no answer that helps.</summary>
    Unproven,
}

/// <summary>
/// Finds out whether the hub has removed events under a live read, or whether the numbers just have a hole there (decision 0163). For one caller at a time.
/// </summary>
internal sealed class JumpCheck
{
    /// <summary>So long after a question without an answer that helps, no other one goes out.</summary>
    public static readonly TimeSpan Rest = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _clock;
    private readonly RepeatedQuestion _repeated;
    private readonly LastingQuestion _question;

    /// <summary>What the hub has said since the delivery in hand came. Null if nothing.</summary>
    public PartitionRange? Said { get; private set; }

    /// <summary>The hub was asked since then, and no answer helped.</summary>
    private bool _isUnproven;

    /// <summary>When that last was so, on the clock's own count. A jump that brings no question does not change it.</summary>
    private long? _unprovenAt;

    /// <param name="access">Has what asks the hub, and the clock.</param>
    /// <param name="question">Which partition is asked about.</param>
    /// <param name="answerTime">So long the hub is asked at one jump, all tries together.</param>
    /// <param name="hears">Hears each answer at once, also one that is too old for the jump.</param>
    public JumpCheck(HubAccess access, RangeQuestion question, TimeSpan answerTime, Action<PartitionRange?> hears)
    {
        _clock = access.Clock;
        _repeated = new RepeatedQuestion(access.Question, access.Clock) { Hears = hears };
        _question = new LastingQuestion(_repeated, question, answerTime, access.Clock);
    }

    /// <summary>Why the read can't go on: what the program's own strategy threw, or a lack of memory. Null otherwise.</summary>
    public LiveFailure? Failure { get; private set; }

    /// <summary>What all answers have shown that the reader has remembered.</summary>
    public ShownNumbers Shown => _repeated.Shown;

    /// <summary>Another delivery is in hand. What the hub said before it came can't clear a jump in it, but it can still show a loss.</summary>
    public void Begin()
    {
        Hear(Said);
        (Said, _isUnproven) = (null, false);
    }

    /// <summary>Remembers what an answer has shown that came before the delivery in hand, or for the start of the read.</summary>
    /// <param name="range">The answer, also one to the question at a silent link. Null if it named no event.</param>
    public void Hear(PartitionRange? range) => _repeated.Shown = _repeated.Shown.With(range);

    /// <summary>The same for what several answers have shown, also those that were too old for their question. What counts for the start of a read alone stays out (decision 0188).</summary>
    public void Hear(ShownNumbers shown) => _repeated.Shown = _repeated.Shown.With(shown with { FromStart = null });

    /// <summary>A look at the hub has refuted the last answer, so only what was known before it counts (decision 0191, point 4).</summary>
    /// <param name="before">What <see cref="Shown"/> was then.</param>
    public void TakeBack(ShownNumbers before) => _repeated.Shown = before;

    /// <summary>What is known of a jump in this delivery without another question.</summary>
    /// <param name="last">The number of the last event before it.</param>
    /// <param name="hasNamedBetween">The hub has named an event in the jump. It was there, and didn't come.</param>
    public Jump Judge(long last, bool hasNamedBetween) =>
        Said is { } said ? (hasNamedBetween || HasLost(said, last) ? Jump.Lost : Jump.Hole)
        : _isUnproven || (_unprovenAt is { } then && _clock.GetElapsedTime(then) < Rest) ? Jump.Unproven
        : Jump.Unknown;

    /// <summary>Whether an event behind the last one has gone. The hub's oldest number says it. If that lags, an earlier answer can still show it: it named a greater one.</summary>
    private bool HasLost(PartitionRange said, long last) => Math.Max(said.OldestNumber, _repeated.Shown.Oldest) > last;

    /// <summary>Asks the hub, or goes on to wait for the question that is under way. After it, <see cref="Judge"/> knows, or there is a <see cref="Failure"/>.</summary>
    /// <param name="reach">The highest number in hand. An answer that doesn't reach it can be older than the events in hand.</param>
    /// <param name="stop">Fires when the caller waits no longer.</param>
    /// <returns>False if the caller gave the wait up.</returns>
    /// <exception cref="OutOfMemoryException">There was not enough memory. The caller has to close this then.</exception>
    public async ValueTask<bool> AskAsync(long reach, CancellationToken stop)
    {
        _repeated.Reach = reach;
        if (await _question.AskAsync(stop).ConfigureAwait(false) is not { } reply)
        {
            return false;
        }
        if (reply.Answer is { } answer)
        {
            Said = answer.Range;
        }
        else if (reply.Failure is QuestionFailure.NoMemory || reply.Token?.Reason is RequestEndReason.StrategyThrew)
        {
            Failure = LiveFailure.Of(reply);
        }
        else
        {
            _isUnproven = true;
            _unprovenAt = _clock.GetTimestamp();
        }
        return true;
    }

    /// <summary>Ends a question that is under way. To do it twice does no harm.</summary>
    public void Close() => _question.Close();
}
