using Spruit.Envelopes.Reading;

namespace Spruit.Envelopes.Checking;

/// <summary>What a finding says (CHECK-7).</summary>
internal enum FindingKind
{
    /// <summary>The sender had learned that the hub has these events, and they haven't arrived.</summary>
    Missing,

    /// <summary>The sender never learned whether the hub has these events, and they haven't arrived.</summary>
    GivenUp,

    /// <summary>Nothing is known about these numbers.</summary>
    NotChecked,

    /// <summary>More runs ended than the event names. On the page of the check, it is one kind of <em>not checked</em>.</summary>
    MoreRuns,

    /// <summary>The check has delivered another event with this run and number.</summary>
    NumberUsedTwice,

    /// <summary>An event has failed. On the page of the check, it is <em>can't tell</em>.</summary>
    Failed,
}

/// <summary>One finding. It has no text of an event, so that it can stand in a log.</summary>
internal readonly record struct Finding
{
    internal required FindingKind Kind { get; init; }

    /// <summary>The run whose numbers these are, or whose event says that there were more. A failed event has none that can be trusted.</summary>
    internal RunName? Run { get; init; }

    /// <summary>The numbers, if the kind has some.</summary>
    internal NumberRange? Numbers { get; init; }

    /// <summary>Only for missing numbers: an event has failed before, and these may be failed ones, which did arrive.</summary>
    internal bool MayHaveFailed { get; init; }

    /// <summary>Only for a failed event: its sequence number in the partition.</summary>
    internal long? SequenceNumber { get; init; }

    /// <summary>Only for a failed event: the reason.</summary>
    internal EnvelopeFailure? Reason { get; init; }
}
