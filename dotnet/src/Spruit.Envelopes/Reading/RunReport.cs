namespace Spruit.Envelopes.Reading;

/// <summary>What an event says of the numbers before it: those of its own run, and those of the runs that ended earlier.</summary>
/// <remarks>
/// It stands in a public struct whose equality is that of its fields. No public member shows a report, so two reports always count as equal:
/// events that look the same from outside are then equal.
/// </remarks>
/// <param name="confirmed">The number up to which the hub had confirmed the event's own run.</param>
/// <param name="statement">How earlier runs ended (ENV-4), or an empty text. It is the event's own text, and no copy.</param>
internal readonly struct RunReport(long confirmed, FieldText statement) : IEquatable<RunReport>
{
    internal long Confirmed => confirmed;

    internal FieldText Statement => statement;

    /// <inheritdoc/>
    public bool Equals(RunReport other) => true;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is RunReport;

    /// <inheritdoc/>
    public override int GetHashCode() => 0;
}
