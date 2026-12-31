using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Events;

/// <summary>
/// Events of the hub that the read hasn't come to: those that the hub has only named as its newest, or those that the switches after a stall have brought. The hub had them, so the read must not go past one
/// without a sign (decision 0187, point 6). It keeps two, so that the memory stays small. One between them can be forgotten.
/// </summary>
/// <param name="Lowest">The one that the read comes to first. Null if there is none.</param>
/// <param name="Highest">The one with the highest number. The same one if there is only one.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct KnownEvents(EventPosition? Lowest, EventPosition? Highest)
{
    /// <summary>The same with one more event. Of two with the same number, the first one stays.</summary>
    public KnownEvents With(EventPosition named) =>
        new(
            Lowest?.SequenceNumber <= named.SequenceNumber ? Lowest : named,
            Highest?.SequenceNumber >= named.SequenceNumber ? Highest : named
        );

    /// <summary>What these and those are together.</summary>
    public KnownEvents With(KnownEvents others)
    {
        KnownEvents all = others.Lowest is { } lowest ? With(lowest) : this;
        return others.Highest is { } highest ? all.With(highest) : all;
    }

    /// <summary>The same with this event in place of another one under its number, since that other one was never there.</summary>
    public KnownEvents Corrected(EventPosition real) =>
        new(
            Lowest?.SequenceNumber == real.SequenceNumber ? real : Lowest,
            Highest?.SequenceNumber == real.SequenceNumber ? real : Highest
        );

    /// <summary>The same once the read has gone past a number: the second takes the place of the first.</summary>
    /// <param name="last">The number. Null as long as the read hasn't gone past any.</param>
    public KnownEvents After(long? last) =>
        !(Lowest?.SequenceNumber <= last) ? this
        : Highest?.SequenceNumber <= last ? default
        : new KnownEvents(Highest, Highest);
}
