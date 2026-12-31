using System.Diagnostics.CodeAnalysis;
using Spruit.Envelopes.Reading;

namespace Spruit.Envelopes;

/// <summary>The envelope of an event that carries a number, and whose check value fits its fields.</summary>
/// <remarks>The check value guards against damage. Anybody can make a right one, so it does not show who sent the event.</remarks>
[SuppressMessage(
    "Performance",
    "CA1815:Override equals and operator equals on value types",
    Justification = "Whether two events are the same depends on their contents too, which it does not have."
)]
public readonly struct NumberedEvent
{
    private readonly FieldText _partitionKey;
    private readonly bool _hasPartitionKey;

    internal NumberedEvent(CloudEventFields fields, RunName run, long number, bool isClosing, RunReport report)
    {
        Fields = fields;
        Run = run;
        Number = number;
        IsClosing = isClosing;
        Report = report;
    }

    internal NumberedEvent(
        CloudEventFields fields,
        RunName run,
        long number,
        bool isClosing,
        RunReport report,
        FieldText partitionKey
    )
        : this(fields, run, number, isClosing, report)
    {
        _partitionKey = partitionKey;
        _hasPartitionKey = true;
    }

    /// <summary>The event's type, source and id.</summary>
    public CloudEventFields Fields { get; }

    /// <summary>The run to which the number belongs. A new run counts from 1 again.</summary>
    public RunName Run { get; }

    /// <summary>The event's number within its run, from 1. It is not the hub's sequence number.</summary>
    public long Number { get; }

    /// <summary>
    /// The key that the sender gave the event, or null if there is none. It is not the hub's own partition key. Made anew at each call if the
    /// event has it as bytes.
    /// </summary>
    public string? PartitionKey => _hasPartitionKey ? _partitionKey.ToString() : null;

    /// <summary>Whether the event says that its run ends with it.</summary>
    public bool IsClosing { get; }

    /// <summary>What the check for missing and repeated events needs besides.</summary>
    internal RunReport Report { get; }
}
