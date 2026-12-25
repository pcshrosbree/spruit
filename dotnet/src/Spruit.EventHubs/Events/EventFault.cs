namespace Spruit.EventHubs.Events;

/// <summary>What is wrong with an event that stops the read.</summary>
internal enum EventFault
{
    /// <summary>Its sequence number is not greater than that of the event before it, in the same file or in an earlier one.</summary>
    SequenceNumberNotRising,

    /// <summary>
    /// <c>x-opt-enqueued-time</c> is missing, repeated, not a <c>long</c>, or outside the years 1 to 9999 (EVENT-4).
    /// </summary>
    EnqueuedTimeUnusable,

    /// <summary><c>Offset</c> is empty (EVENT-5).</summary>
    OffsetUnusable,
}
