using System.Diagnostics.CodeAnalysis;
using Spruit.Envelopes.Reading;

namespace Spruit.Envelopes;

/// <summary>The three fields with which CloudEvents says what an event is.</summary>
/// <remarks>
/// The sender chose them, so they prove nothing about who sent the event. The check value of a numbered event covers its source and its id,
/// and not its type. If the event has a field as a text, its property gives that same
/// text. If it has it as bytes, as from a Kafka sender, the property makes a new text each time it is asked.
/// </remarks>
[SuppressMessage(
    "Performance",
    "CA1815:Override equals and operator equals on value types",
    Justification = "Two events with the same three fields need not be the same event. A program compares the fields that it means."
)]
public readonly struct CloudEventFields
{
    private readonly FieldText _type;
    private readonly FieldText _source;
    private readonly FieldText _id;

    internal CloudEventFields(FieldText type, FieldText source, FieldText id)
    {
        _type = type;
        _source = source;
        _id = id;
    }

    /// <summary>What kind of event it is, such as <c>com.example.reading</c>. Made anew at each call if the event has it as bytes.</summary>
    public string Type => _type.ToString();

    /// <summary>What the event comes from, such as <c>/plant-7/line-2</c>. Made anew at each call if the event has it as bytes.</summary>
    public string Source => _source.ToString();

    /// <summary>The event's id. No two events of one source should share it. Made anew at each call if the event has it as bytes.</summary>
    public string Id => _id.ToString();
}
