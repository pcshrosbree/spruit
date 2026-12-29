namespace Spruit.Envelopes;

/// <summary>
/// Why the envelope of an event cannot be trusted. If several reasons apply, it is the first in this order. The event itself is untouched.
/// </summary>
public enum EnvelopeFailure
{
    /// <summary>A field is there under more than one prefix.</summary>
    TwoPrefixes,

    /// <summary>A field that every numbered event has is not there.</summary>
    MissingField,

    /// <summary>A field is there and is no text.</summary>
    NotText,

    /// <summary>The check value does not begin with <c>1-</c>, the only version of the format that this library knows.</summary>
    UnknownVersion,

    /// <summary>The check value does not fit the fields that it covers. One of them or the check value was changed on the way, or the sender works it out
    /// wrongly.</summary>
    WrongCheckValue,

    /// <summary>The check value fits, and a field does not have the form that the format asks for.</summary>
    WrongForm,
}
