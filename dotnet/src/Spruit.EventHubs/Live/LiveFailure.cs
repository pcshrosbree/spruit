using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Live;

/// <summary>
/// After a break, the hub refuses the last event's place, or gives something in its place that age alone doesn't explain. So nobody can tell whether events are missing in between
/// (decision 0110).
/// </summary>
/// <param name="Expected">The event that had to come again, as the hub had given it.</param>
/// <param name="Found">What the hub gives instead. Null if it refuses the place.</param>
internal sealed record PlaceLost(Reference Expected, Reference? Found);

/// <summary>What the hub has said at a start at or after an offset, if it hasn't shown the event (ITEM-19).</summary>
internal enum OffsetAnswer
{
    /// <summary>It has given another event.</summary>
    AnotherEvent,

    /// <summary>It has given none in the time for that, and can still have the one.</summary>
    Nothing,

    /// <summary>It has refused the offset.</summary>
    Refused,

    /// <summary>It wasn't asked, since the text can't be put to it as an offset.</summary>
    NotAsked,
}

/// <summary>Which of several failures the program hears of: the lowest (decision 0200, point 1).</summary>
internal enum FailureRank
{
    /// <summary>It shows that the partition may have another history. A later read may never meet that again.</summary>
    Sign,

    /// <summary>The program's own strategy has thrown.</summary>
    Strategy,

    /// <summary>There was not enough memory.</summary>
    NoMemory,

    /// <summary>All else.</summary>
    Other,
}

/// <summary>
/// Why a live read ended. It has one of the reasons, in Spruit's own values. The only texts of the hub's are the offsets in <see cref="Mismatch"/> and
/// <see cref="PlaceLost"/>: whoever puts one into a message cuts and escapes it. <see cref="Tries"/> can hold an exception of the program's own strategy.
/// </summary>
internal sealed record LiveFailure
{
    private LiveFailure() { }

    /// <summary>The receiver did not open, or has ended. Null for the other reasons.</summary>
    public HubEnding? Ending { get; private init; }

    /// <summary>
    /// The start needs the hub's answer how far the partition goes, and there is none. <see cref="QuestionFailure.GivenUp"/> says that it did not come within the answer time.
    /// Null for the other reasons.
    /// </summary>
    public QuestionFailure? Question { get; private init; }

    /// <summary>With <see cref="QuestionFailure.GivenUp"/>: what had come of the last try before the time was over. Null if there was none, and for the other reasons.</summary>
    public QuestionFailure? LastQuestionFailure { get; private init; }

    /// <summary>
    /// How long and how often Spruit had tried, and why it stopped. <see cref="Ending"/> says what had failed last. With <see cref="Question"/>, and with an opening for whose token the strategy has thrown, it is
    /// about the token alone. Null for the other reasons.
    /// </summary>
    public RequestEnd? Tries { get; private init; }

    /// <summary>After a break, the hub gives something else than before. Null for the other reasons.</summary>
    public PlaceLost? PlaceLost { get; private init; }

    /// <summary>A message says no usable number, time or offset, or its number does not rise. Null for the other reasons.</summary>
    public LiveError? Error { get; private init; }

    /// <summary>The hub has another event under the number of the one after which, or at which, the read was to go on. Null for the other reasons.</summary>
    public Mismatch? Mismatch { get; private init; }

    /// <summary>
    /// The hub hasn't shown the event with the offset at which the read was to start. This is what it has said. If it has refused the offset, <see cref="Ending"/> has that too. Null for the other reasons.
    /// </summary>
    public OffsetAnswer? OffsetNotFound { get; private init; }

    /// <summary>If the offset was not found: the number of the hub's first event, if that has the offset and another number than the start's.</summary>
    public long? OtherNumber { get; private init; }

    /// <summary>The number of the last event that the read has given, or null if there is none.</summary>
    public long? LastSequenceNumber { get; init; }

    /// <summary>
    /// Its place among several. <see cref="Mismatch"/> is no sign here: the gap item in front of it says that already, and this error adds nothing. Nor is
    /// <see cref="PlaceLost"/> one if the hub has given another event in that place (decision 0200, point 2). What the strategy has thrown counts as a lack of memory if it holds
    /// one (decision 0130, point 13).
    /// </summary>
    public FailureRank Rank =>
        PlaceLost is { Found: null } || IsRefusedPlace || Error?.Fault is LiveFault.SequenceNumberNotRising
            ? FailureRank.Sign
        : Tries is { Reason: RequestEndReason.StrategyThrew, Exception: var thrown }
            ? thrown is not null && LackOfMemory.IsIn(thrown) ? FailureRank.NoMemory
                : FailureRank.Strategy
        : Question is QuestionFailure.NoMemory ? FailureRank.NoMemory
        : FailureRank.Other;

    /// <summary>The hub has refused the place at which a read was to begin, and the strategy has nothing to do with it. An offset that it refuses is no sign: a new read from there meets the same answer.</summary>
    private bool IsRefusedPlace =>
        Ending?.Kind is HubEndingKind.PlaceRefused && Tries is null && OffsetNotFound is null;

    public static LiveFailure Of(HubEnding ending) => new() { Ending = ending };

    /// <summary>There is no other try.</summary>
    /// <param name="ending">What had failed last. Null if nothing has: the strategy can give up before the first try.</param>
    /// <param name="tries">How the tries ended.</param>
    public static LiveFailure Of(HubEnding? ending, RequestEnd tries) => new() { Ending = ending, Tries = tries };

    /// <summary>The hub has given no answer to the question.</summary>
    /// <param name="why">Why.</param>
    /// <param name="token">How the fetch of the token ended, if that is the reason.</param>
    public static LiveFailure Of(QuestionFailure why, RequestEnd? token) => new() { Question = why, Tries = token };

    /// <summary>The same, from a reply without an answer.</summary>
    public static LiveFailure Of(RangeReply reply) =>
        Of(reply.Failure ?? QuestionFailure.Other, reply.Token) with
        {
            LastQuestionFailure = reply.LastFailure,
        };

    public static LiveFailure Of(PlaceLost place) => new() { PlaceLost = place };

    public static LiveFailure Of(LiveError error) => new() { Error = error };

    public static LiveFailure Of(Mismatch mismatch) => new() { Mismatch = mismatch };

    /// <summary>The event of a start at an offset wasn't found.</summary>
    /// <param name="hub">What the hub has said.</param>
    /// <param name="otherNumber">The number of the hub's first event, if that has the offset and another number than the start's.</param>
    public static LiveFailure NotFound(OffsetAnswer hub, long? otherNumber = null) =>
        new() { OffsetNotFound = hub, OtherNumber = otherNumber };

    /// <summary>
    /// The same failure, as the end of the look for an offset. If the hub has refused the place, it was asked for nothing else than that offset, and no event had come: so the offset wasn't found.
    /// What the program's own strategy has thrown as it heard of that stays the reason.
    /// </summary>
    public LiveFailure OfOffset() =>
        Ending?.Kind is HubEndingKind.PlaceRefused && Tries is null
            ? this with
            {
                OffsetNotFound = OffsetAnswer.Refused,
            }
            : this;
}
