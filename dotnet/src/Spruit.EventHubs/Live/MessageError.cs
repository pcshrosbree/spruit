namespace Spruit.EventHubs.Live;

/// <summary>Why a message cannot be read.</summary>
internal enum MessageError
{
    /// <summary>A value, or the message, ends too early, or a value says that it is longer than the bytes left.</summary>
    Truncated,

    /// <summary>A byte that should say what type follows names none that AMQP 1.0 has.</summary>
    UnknownType,

    /// <summary>A value is not one of its type: text that is not UTF-8, a symbol that is not ASCII, or a boolean that is neither.</summary>
    InvalidValue,

    /// <summary>A list or a map has no count, or one larger than its bytes, or a map has a key without a value.</summary>
    InvalidCount,

    /// <summary>Bytes are left after the last value of a list or a map.</summary>
    BytesLeftOver,

    /// <summary>A section has a value of a type that it cannot have.</summary>
    WrongType,

    /// <summary>What should be a section is none that AMQP 1.0 has.</summary>
    UnknownSection,

    /// <summary>A section comes a second time, or after one that it has to come before.</summary>
    SectionOutOfOrder,

    /// <summary>
    /// It has more application properties or annotations than the reader takes (EVENT-22). It can be wrong inside as well.
    /// </summary>
    TooManyEntries,
}
