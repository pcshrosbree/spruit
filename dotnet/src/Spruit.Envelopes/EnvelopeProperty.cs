using System.Diagnostics.CodeAnalysis;
using Spruit.Envelopes.Reading;

namespace Spruit.Envelopes;

/// <summary>What an event says of one application property: it is absent, a text, bytes, or something else.</summary>
[SuppressMessage(
    "Performance",
    "CA1815:Override equals and operator equals on value types",
    Justification = "A program makes one and hands it over. Nobody compares two of them."
)]
public readonly struct EnvelopeProperty
{
    private EnvelopeProperty(FieldState state, FieldText value)
    {
        State = state;
        Value = value;
    }

    /// <summary>The event has no such property, or its value is null.</summary>
    public static EnvelopeProperty Absent => default;

    /// <summary>
    /// The event has the property, and its value is no text and no bytes. Give this too if the event had the property and has lost its value.
    /// </summary>
    public static EnvelopeProperty NotText => new(FieldState.NotText, default);

    internal FieldState State { get; }

    internal FieldText Value { get; }

    /// <summary>The event has the property, and its value is a text.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The property.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="text"/> is null. A null value is <see cref="Absent"/>.</exception>
    public static EnvelopeProperty FromText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new EnvelopeProperty(FieldState.Text, new FieldText(text));
    }

    /// <summary>
    /// The event has the property, and its value is bytes, as from a Kafka sender. They count as a text if they are valid UTF-8.
    /// </summary>
    /// <param name="bytes">
    /// The bytes. They are not copied, and are read again when the program asks for a field. So they have to stay valid and must not change as long as
    /// the program uses the <see cref="Envelope"/> or anything that it got from it.
    /// </param>
    /// <returns>The property.</returns>
    public static EnvelopeProperty FromBytes(ReadOnlyMemory<byte> bytes) => new(FieldState.Text, new FieldText(bytes));
}
