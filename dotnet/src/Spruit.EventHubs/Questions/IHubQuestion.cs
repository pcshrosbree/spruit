using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Questions;

/// <summary>Which partition is asked about.</summary>
/// <param name="Namespace">The host name of the namespace, from the program's own settings: the token goes there.</param>
/// <param name="Hub">The event hub.</param>
/// <param name="ConsumerGroup">The consumer group. The reader does not join it (decision 0077, point 8).</param>
/// <param name="Partition">The partition's id.</param>
internal sealed record RangeQuestion(string Namespace, string Hub, string ConsumerGroup, string Partition);

/// <summary>How far a partition goes, as the hub says. The hub can have removed all of these events, and says nothing about that.</summary>
/// <param name="OldestNumber">The sequence number of the oldest event.</param>
/// <param name="NewestNumber">The sequence number of the newest event, which is not smaller.</param>
/// <param name="NewestOffset">
/// The newest event's offset, never empty. On a hub with a second region it can differ from the one that a receiver gets (decision 0098).
/// </param>
/// <param name="NewestTime">When the hub took the newest event, in whole milliseconds.</param>
internal sealed record PartitionRange(
    long OldestNumber,
    long NewestNumber,
    string NewestOffset,
    DateTimeOffset NewestTime
);

/// <summary>What the reader's rules get to see of an answer. It does not say which way it came (decision 0077, point 9).</summary>
/// <param name="Range">How far the partition goes, or null if it never had an event.</param>
internal sealed record RangeAnswer(PartitionRange? Range);

/// <summary>The two ways to ask a hub.</summary>
internal enum QuestionWay
{
    /// <summary>With a request over HTTPS.</summary>
    Https,

    /// <summary>Over an AMQP connection.</summary>
    Amqp,
}

/// <summary>Why there is no answer. Decision 0077, point 4, says for which of these the other way is tried.</summary>
internal enum QuestionFailure
{
    /// <summary>The caller's token fired first.</summary>
    GivenUp,

    /// <summary>The credential gave no token.</summary>
    NoToken,

    /// <summary>No connection could be made.</summary>
    NoConnection,

    /// <summary>The connection broke before the answer was whole.</summary>
    BrokenOff,

    /// <summary>The hub does not know the request, or its version.</summary>
    RequestUnknown,

    /// <summary>Something does not exist, and the hub does not say what.</summary>
    NotFound,

    /// <summary>The hub says that there is no such consumer group.</summary>
    NoSuchConsumerGroup,

    /// <summary>The hub refuses the right to ask, or the token.</summary>
    RightRefused,

    /// <summary>The hub is too busy.</summary>
    Busy,

    /// <summary>The hub reports a fault of its own.</summary>
    InternalError,

    /// <summary>What came is no valid answer to this question.</summary>
    InvalidAnswer,

    /// <summary>There was not enough memory. That says nothing of the hub, and ends a read (decision 0107, point 8), so the other way is not tried.</summary>
    NoMemory,

    /// <summary>Something else.</summary>
    Other,
}

/// <summary>What came of one question by one way: an answer, or why there is none.</summary>
internal sealed record RangeReply
{
    /// <summary>The hub has answered.</summary>
    /// <param name="way">The way by which the question went.</param>
    /// <param name="answer">The answer.</param>
    /// <param name="connection">The number of the AMQP connection, if it went over one.</param>
    public RangeReply(QuestionWay way, RangeAnswer answer, long? connection = null)
    {
        Way = way;
        Answer = answer;
        Connection = connection;
    }

    /// <summary>There is no answer.</summary>
    /// <param name="way">The way by which the question went.</param>
    /// <param name="failure">Why.</param>
    /// <param name="connection">The number of the AMQP connection, if it had got as far as one.</param>
    public RangeReply(QuestionWay way, QuestionFailure failure, long? connection = null)
    {
        Way = way;
        Failure = failure;
        Connection = connection;
    }

    /// <summary>
    /// How the fetch of the token ended, if that is why there is no answer. It can hold an exception of the program's own strategy, which then ends the read (decision
    /// 0093, point 21).
    /// </summary>
    public RequestEnd? Token { get; init; }

    /// <summary>The way by which the question went.</summary>
    public QuestionWay Way { get; }

    /// <summary>The answer, or null.</summary>
    public RangeAnswer? Answer { get; }

    /// <summary>Why there is no answer, or null.</summary>
    public QuestionFailure? Failure { get; }

    /// <summary>
    /// With <see cref="QuestionFailure.GivenUp"/>: what came of the last try that was over before the time was. An answer that was too old counts as
    /// <see cref="QuestionFailure.InvalidAnswer"/>. Null if there was none.
    /// </summary>
    public QuestionFailure? LastFailure { get; init; }

    /// <summary>
    /// The number of the AMQP connection, as a receiver has it. Null if the question went over HTTPS, or did not get as far as a connection.
    /// </summary>
    public long? Connection { get; }
}

/// <summary>
/// Asks a hub how far a partition goes, by one of the two ways. This is the one place through which such questions go, so that a test can put
/// something else there, or something around it that delays, refuses, cuts off or loses an answer (decision 0118).
/// </summary>
/// <remarks>It asks once. Whether the other way is tried, and how long all of it may take, is for the caller to say.</remarks>
internal interface IHubQuestion
{
    /// <summary>Asks once. The task does not fail: each failure is a value.</summary>
    /// <param name="question">The partition.</param>
    /// <param name="stop">
    /// Fires when the caller gives up. The task then ends soon, with <see cref="QuestionFailure.GivenUp"/>. An answer that is there already
    /// is given. Nothing else limits the time, so whoever asks has to let it fire after the answer time.
    /// </param>
    public Task<RangeReply> AskAsync(RangeQuestion question, CancellationToken stop);
}
