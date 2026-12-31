//! Why an event gets no number (ENV-8).

use std::error::Error;
use std::fmt::{self, Write};

/// How many bytes of a name a message has at most, after its characters are escaped.
const LONGEST_NAME: usize = 1_024;

/// What stands behind the name if a part of it is left out.
const CUT: &str = "...";

/// Why a writer refuses an event, and what the reason is about. The event's values are not in it.
///
/// Its message can go into a log: it has the name in quotes, with everything but printable ASCII escaped, and cuts a long one.
///
/// # Passing it on
///
/// It borrows [`name`](Self::name). A function that returns `Box<dyn Error>` promises an error that borrows nothing, or only what lives as
/// long as the program. So `?` doesn't compile there, unless the name lives that long. Make a text of the refusal first, or put what your
/// program needs into an error of its own. Or return `Box<dyn Error + 'e>`, which can borrow the name:
///
/// ```
/// use spruit_envelopes::{EnvelopeRefusal, RefusalReason};
/// use std::error::Error;
///
/// fn as_text(result: Result<(), EnvelopeRefusal<'_>>) -> Result<(), Box<dyn Error>> {
///     result.map_err(|refusal| refusal.to_string())?;
///     Ok(())
/// }
///
/// fn borrowed<'e>(result: Result<(), EnvelopeRefusal<'e>>) -> Result<(), Box<dyn Error + 'e>> {
///     result?;
///     Ok(())
/// }
///
/// let refusal = EnvelopeRefusal { reason: RefusalReason::Empty, name: "source" };
/// for error in [as_text(Err(refusal)), borrowed(Err(refusal))] {
///     assert_eq!(error.unwrap_err().to_string(), refusal.to_string());
/// }
/// ```
///
/// With `?` alone and `Box<dyn Error>`, this doesn't compile:
///
/// ```compile_fail
/// # use spruit_envelopes::EnvelopeRefusal;
/// # use std::error::Error;
/// fn pass_on(result: Result<(), EnvelopeRefusal<'_>>) -> Result<(), Box<dyn Error>> {
///     result?;
///     Ok(())
/// }
/// ```
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct EnvelopeRefusal<'e> {
    /// The first reason that applies.
    pub reason: RefusalReason,
    /// The field, such as `type`, the attribute, `contentType` for the message's content type, or the name of the program's property.
    ///
    /// An attribute that wrongly has the name of a field, or `contentType`, has the same name here as that one.
    ///
    /// The name of an attribute or a property is the program's own text as it came, and can hold any character. The message of this error has
    /// it escaped.
    pub name: &'e str,
}

/// The reasons, in the order in which they are looked for.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash)]
pub enum RefusalReason {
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

impl RefusalReason {
    /// What the message says behind the name.
    fn sentence(self) -> &'static str {
        match self {
            Self::Empty => "is empty or not given",
            Self::ForbiddenCharacter => {
                "has a text with a control character or a noncharacter of Unicode"
            }
            Self::AboveTheBasicPlane => {
                "has a text with a character above U+FFFF, which can stop Capture for the partition"
            }
            Self::ReadsAsAnError => {
                "has a text that a reader would take for a value that Capture couldn't keep"
            }
            Self::WrongFormat => "has a text that doesn't have the right form",
            Self::OtherMode => {
                "has a content type of CloudEvents' structured mode, which can't be used here"
            }
            Self::NameNotAllowed => {
                "is a name that the event can't have beside its fields, or is given twice"
            }
        }
    }
}

impl fmt::Display for EnvelopeRefusal<'_> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write_name(f, self.name)?;
        write!(f, " {}", self.reason.sentence())
    }
}

impl Error for EnvelopeRefusal<'_> {}

/// Writes a name in quotes, character by character, so that a long one takes no memory. An escape is written whole or not at all.
fn write_name(f: &mut fmt::Formatter<'_>, name: &str) -> fmt::Result {
    let mut room = LONGEST_NAME;
    let mut end = "";
    f.write_char('"')?;
    for character in name.chars() {
        // Its text is ASCII, so it has as many bytes as characters.
        let escaped = character.escape_default();
        let Some(rest) = room.checked_sub(escaped.len()) else {
            end = CUT;
            break;
        };
        room = rest;
        write!(f, "{escaped}")?;
    }
    f.write_char('"')?;
    f.write_str(end)
}

#[cfg(test)]
#[allow(
    clippy::unwrap_used,
    clippy::arithmetic_side_effects,
    reason = "a test reports failure by panicking"
)]
mod tests;
