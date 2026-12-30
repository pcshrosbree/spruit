using System.Runtime.InteropServices;
using Spruit.EventHubs.Events;

namespace Spruit.EventHubs.Reading;

/// <summary>Events may be missing (ITEM-16).</summary>
/// <param name="Reason">Which check has failed.</param>
/// <param name="LastKnown">The last event before the break. Null if nothing before it is known.</param>
/// <param name="NextFound">
/// The first event after the break. Null if none is known, or if its time cannot be used; the error for it then follows.
/// For <see cref="GapReason.PositionUnproven"/> in the hub, null says nothing about later events: they may follow at once.
/// Always null for <see cref="GapReason.EventUnreadable"/>.
/// </param>
/// <param name="Requested">For <see cref="GapReason.StartUnavailable"/>, the number at which the read was to start.</param>
/// <param name="UnreadableEvent">For <see cref="GapReason.EventUnreadable"/>, the event that the item stands for.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct Gap(
    GapReason Reason,
    EventPosition? LastKnown,
    EventPosition? NextFound,
    long? Requested = null,
    EventPosition? UnreadableEvent = null
);
