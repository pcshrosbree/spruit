//! Why an event gets no number (ENV-8).

/// Why a writer refuses an event, and what the reason is about. The event's values are not in it.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct EnvelopeRefusal<'e> {
    /// The first reason that applies.
    pub(crate) reason: RefusalReason,
    /// The field, such as `type`, the attribute, `contentType` for the message's content type, or the name of the program's property.
    ///
    /// An attribute that wrongly has the name of a field, or `contentType`, has the same name here as that one.
    ///
    /// The name of an attribute or a property is the program's own text as it came, and can hold any character. Escape it before you
    /// print it, for example with [`str::escape_debug`].
    pub(crate) name: &'e str,
}

/// The reasons, in the order in which they are looked for.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash)]
pub(crate) enum RefusalReason {
    /// The type or the source isn't given, or one of the program's fields is empty.
    Empty,
    /// A text has a control character or a noncharacter of Unicode.
    ForbiddenCharacter,
    /// A text has a character above U+FFFF, which can stop Capture for the partition.
    AboveTheBasicPlane,
    /// A reader would take the text for a value that Capture couldn't keep, and drop or change it.
    ReadsAsAnError,
    /// `source`, `dataschema`, `time`, `subject` or the content type doesn't have its form.
    WrongFormat,
    /// The content type, or the property `content-type`, is that of CloudEvents' structured mode.
    OtherMode,
    /// An attribute can't have this name, or a property of the program's own begins with a prefix of CloudEvents.
    NameNotAllowed,
}
