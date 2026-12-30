namespace Spruit.Envelopes.Writing;

/// <summary>Where in its run an event stands.</summary>
internal readonly struct RunPlace
{
    /// <summary>The run's name as it stands in the event. A run keeps this text, so that no event needs a new one.</summary>
    internal required string Run { get; init; }

    /// <summary>The event's number, from 1.</summary>
    internal required long Number { get; init; }

    /// <summary>
    /// The number up to which the hub has confirmed the run, as it stands in the event (<see cref="EnvelopeWriter.Padded"/>). A batch keeps
    /// this text.
    /// </summary>
    internal required string Confirmed { get; init; }

    /// <summary>How earlier runs ended (ENV-4). Only the first event of a run can have it.</summary>
    internal string? Ended { get; init; }

    /// <summary>Whether the event closes its run. It then has the type <see cref="EnvelopeWriter.ClosingType"/>.</summary>
    internal bool IsClosing { get; init; }
}
