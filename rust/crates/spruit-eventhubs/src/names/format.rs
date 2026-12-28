//! The format of the names that Capture gives the files of a hub.

use std::mem;

use super::machine::{BehindSecond, Ending, Machine, Others};

/// Capture's own.
pub(super) const DEFAULT: &str =
    "{Namespace}/{EventHub}/{PartitionId}/{Year}/{Month}/{Day}/{Hour}/{Minute}/{Second}";

/// Shared access signatures and connection strings need them (decision 0059).
const FORBIDDEN: [char; 4] = ['?', '&', ';', '%'];

/// A field of a name format.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum Field {
    Namespace,
    EventHub,
    PartitionId,
    Year,
    Month,
    Day,
    Hour,
    Minute,
    Second,
}

impl Field {
    pub(super) const ALL: [Self; 9] = [
        Self::Namespace,
        Self::EventHub,
        Self::PartitionId,
        Self::Year,
        Self::Month,
        Self::Day,
        Self::Hour,
        Self::Minute,
        Self::Second,
    ];

    /// The field as it stands in a format.
    pub(super) fn text(self) -> &'static str {
        match self {
            Self::Namespace => "{Namespace}",
            Self::EventHub => "{EventHub}",
            Self::PartitionId => "{PartitionId}",
            Self::Year => "{Year}",
            Self::Month => "{Month}",
            Self::Day => "{Day}",
            Self::Hour => "{Hour}",
            Self::Minute => "{Minute}",
            Self::Second => "{Second}",
        }
    }

    /// How many digits a field of the date and time has.
    pub(super) fn digits(self) -> usize {
        if self == Self::Year { 4 } else { 2 }
    }
}

/// A part of a format.
#[derive(Debug, PartialEq, Eq)]
pub(super) enum Part {
    Field(Field),
    /// Text that stands in every name.
    Text(String),
}

/// Why a name format is refused. No text repeats the format.
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
pub(super) enum FormatFault {
    #[error("the name format has one of the characters `?`, `&`, `;` and `%`")]
    ForbiddenCharacter,
    #[error("the name format has a control character, such as a line break")]
    ControlCharacter,
    #[error("the name format has a brace outside its fields")]
    StrayBrace,
    #[error("the name format does not have all nine fields")]
    MissingField,
    #[error("the name format has a field more than once")]
    RepeatedField,
    /// An address with such a name means another file.
    #[error("a part of the name format before a slash is only `.` or `..`")]
    DotsAlone,
    #[error(
        "by the name format, a file of this hub could have the name of a file of another partition or hub"
    )]
    SharedName,
}

/// The format for one hub (ITEM-23). It is one by which no other source of the namespace can have a file with the name of one of
/// this hub's.
#[derive(Debug)]
pub(super) struct NameFormat {
    parts: Vec<Part>,
    namespace: String,
    hub: String,
}

impl NameFormat {
    /// The format for this hub, from Azure's own text for it. The names of the namespace and the hub are not checked here.
    pub(super) fn new(format: &str, namespace: &str, hub: &str) -> Result<Self, FormatFault> {
        if format.contains(char::is_control) {
            return Err(FormatFault::ControlCharacter);
        }
        let parts = parts_of(format);
        check(&parts)?;
        if has_dots_alone(format) {
            return Err(FormatFault::DotsAlone);
        }
        let made = Self {
            parts,
            namespace: namespace.to_owned(),
            hub: hub.to_owned(),
        };
        if made.can_share_names() {
            return Err(FormatFault::SharedName);
        }
        Ok(made)
    }

    pub(super) fn parts(&self) -> &[Part] {
        &self.parts
    }

    pub(super) fn namespace(&self) -> &str {
        &self.namespace
    }

    pub(super) fn hub(&self) -> &str {
        &self.hub
    }

    /// The last field, or `None` if text comes last.
    pub(super) fn last(&self) -> Option<Field> {
        match self.parts.last() {
            Some(Part::Field(field)) => Some(*field),
            Some(Part::Text(_)) | None => None,
        }
    }

    /// Whether a file of this hub can have the name of one of another source. The number of a further file of one second stands
    /// before `.avro`. In case it stands behind the second in a format in which nobody has seen one, two more kinds of name count. If
    /// the format ends with the second, both places are the same, and these find nothing new.
    fn can_share_names(&self) -> bool {
        let names = |hub, behind, ending| Machine::new(self, hub, None, behind, ending);
        let mine = names(Some(&self.hub), BehindSecond::Nothing, Ending::Number);
        let any = names(None, BehindSecond::Nothing, Ending::Number);
        if mine.can_share(&any, false, Others::All) {
            return true;
        }
        let mine_alone = names(Some(&self.hub), BehindSecond::Nothing, Ending::Nothing);
        let any_behind = names(None, BehindSecond::Number, Ending::Nothing);
        // A name without a number is never one of the same source with a number, which is longer.
        mine_alone.can_share(&any_behind, true, Others::All)
            || mine.can_share(&any_behind, false, Others::OfOtherHubs)
    }
}

fn parts_of(format: &str) -> Vec<Part> {
    let (mut parts, mut text, mut rest) = (Vec::new(), String::new(), format);
    while let Some(first) = rest.chars().next() {
        let found = Field::ALL.into_iter().find_map(|field| {
            let behind = rest.strip_prefix(field.text())?;
            Some((field, behind))
        });
        if let Some((field, behind)) = found {
            if !text.is_empty() {
                parts.push(Part::Text(mem::take(&mut text)));
            }
            parts.push(Part::Field(field));
            rest = behind;
        } else {
            text.push(first);
            rest = rest.strip_prefix(first).unwrap_or_default();
        }
    }
    if !text.is_empty() {
        parts.push(Part::Text(text));
    }
    parts
}

/// Whether a part before a slash is only one or two dots. Behind the last slash they do no harm, since `.avro` follows.
fn has_dots_alone(format: &str) -> bool {
    format
        .rsplit('/')
        .skip(1)
        .any(|part| matches!(part, "." | ".."))
}

fn check(parts: &[Part]) -> Result<(), FormatFault> {
    let has = |characters: &[char]| {
        parts
            .iter()
            .any(|part| matches!(part, Part::Text(text) if text.contains(characters)))
    };
    let count = |field| {
        parts
            .iter()
            .filter(|part| **part == Part::Field(field))
            .count()
    };
    if has(&FORBIDDEN) {
        Err(FormatFault::ForbiddenCharacter)
    } else if has(&['{', '}']) {
        Err(FormatFault::StrayBrace)
    } else if Field::ALL.into_iter().any(|field| count(field) == 0) {
        Err(FormatFault::MissingField)
    } else if Field::ALL.into_iter().any(|field| count(field) > 1) {
        Err(FormatFault::RepeatedField)
    } else {
        Ok(())
    }
}
