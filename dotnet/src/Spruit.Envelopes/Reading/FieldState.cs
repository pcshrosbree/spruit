namespace Spruit.Envelopes.Reading;

/// <summary>What an event says of one field.</summary>
internal enum FieldState
{
    Absent,

    /// <summary>It is there. Bytes count here until somebody has looked whether they are valid UTF-8.</summary>
    Text,
    NotText,
}
