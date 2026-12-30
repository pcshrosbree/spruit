using System.Runtime.CompilerServices;

namespace Spruit.Envelopes.Reading;

/// <summary>What an event has of one field.</summary>
/// <param name="state">Whether it is there, and is a text.</param>
/// <param name="value">The value, if it is a text.</param>
/// <param name="bytes">How many bytes the value has in UTF-8.</param>
/// <param name="isTwice">Whether it is there under more than one prefix. The rest is then that of the first one.</param>
internal readonly struct FoundField(FieldState state, FieldText value, long bytes, bool isTwice)
{
    internal FieldState State => state;

    internal FieldText Value => value;

    internal long Bytes => bytes;

    internal bool IsTwice => isTwice;

    internal bool IsThere => state is not FieldState.Absent;

    /// <summary>Whether it is there once, and is a text that is not empty.</summary>
    internal bool IsUsable => state is FieldState.Text && bytes > 0 && !isTwice;
}

/// <summary>One of each field, on the stack.</summary>
[InlineArray(FieldNames.Count)]
internal struct FoundFields
{
    private FoundField _first;
}
