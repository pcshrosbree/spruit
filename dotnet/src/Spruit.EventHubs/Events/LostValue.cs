using Spruit.EventHubs.Capture;

namespace Spruit.EventHubs.Events;

/// <summary>The three texts that Capture stores in place of a value (EVENT-9). They are compared exactly.</summary>
internal static class LostValue
{
    /// <summary>How the text ends that stands for a value without an Avro type. The space belongs to it.</summary>
    private const string NotConverted = " cannot be converted to an Avro type";

    /// <summary>What a time after the year 9999 becomes.</summary>
    private const string Latest = "9999-12-31T23:59:59.9999999";

    /// <summary>What a time before the year 1 becomes.</summary>
    private const string Earliest = "0001-01-01T00:00:00.0000000";

    /// <summary>What the reader gives for <see cref="Earliest"/> in an annotation or a field, as live does.</summary>
    private const string EarliestUtc = "0001-01-01T00:00:00.0000000Z";

    /// <summary>
    /// Whether this text says only that a value was lost, in a property, an annotation or a field. In a partition key it is
    /// text like any other (EVENT-17).
    /// </summary>
    public static bool IsIn(string text) => text is Latest || text.EndsWith(NotConverted, StringComparison.Ordinal);

    /// <summary>Whether an application property with this value is dropped.</summary>
    public static bool DropsProperty(in StoredProperty property) =>
        property.IsUnusable
        || (property.Kind is PropertyKind.String && (property.Text is Earliest || IsIn(property.Text)));

    /// <summary>The annotation or field, with the earliest time in the form that live gives: with a <c>Z</c> at its end.</summary>
    public static StoredProperty Replaced(in StoredProperty property) =>
        property.Kind is PropertyKind.String && property.Text is Earliest
            ? StoredProperty.OfText(property.Key, EarliestUtc)
            : property;
}
