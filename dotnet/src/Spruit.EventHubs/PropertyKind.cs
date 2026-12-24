using System.Diagnostics.CodeAnalysis;

namespace Spruit.EventHubs;

/// <summary>The type of a property's value. Every value that a program gets has one of these five.</summary>
[SuppressMessage(
    "Naming",
    "CA1720:Identifier contains type name",
    Justification = "The names of the specification (EVENT-8), and what the values are in every language."
)]
public enum PropertyKind
{
    /// <summary>Null: the key is there, and has no value. A default <see cref="PropertyValue"/> is one too.</summary>
    Null,

    /// <summary>A signed 64-bit integer.</summary>
    Long,

    /// <summary>A 64-bit floating-point number.</summary>
    Double,

    /// <summary>Text.</summary>
    String,

    /// <summary>Bytes.</summary>
    Bytes,
}
