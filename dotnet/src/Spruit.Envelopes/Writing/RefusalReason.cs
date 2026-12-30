namespace Spruit.Envelopes.Writing;

/// <summary>Why a writer refuses an event (ENV-8). They stand in the order in which they count: the smallest that applies is the reason.</summary>
internal enum RefusalReason
{
    /// <summary>A field is empty that must not be, or a required one is missing.</summary>
    Empty,

    /// <summary>A text has a control character, a noncharacter or half of a surrogate pair.</summary>
    ForbiddenCharacter,

    /// <summary>A text has a character above U+FFFF.</summary>
    AboveTheBasicPlane,

    /// <summary>A reader would take the text for the trace of a value that Capture couldn't store.</summary>
    ReadsAsAnError,

    /// <summary>A value doesn't have the form that CloudEvents asks for.</summary>
    WrongFormat,

    /// <summary>The content type says that the event is in the structured mode of CloudEvents.</summary>
    OtherMode,

    /// <summary>An attribute or a property has a name that it can't have.</summary>
    NameNotAllowed,
}
