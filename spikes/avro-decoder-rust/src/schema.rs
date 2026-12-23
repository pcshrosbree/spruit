//! The writer schemas the specialised decoder handles, and how a file's schema is matched to one.

use apache_avro::Schema;

use crate::error::DecodeError;

/// The Parsing Canonical Form of the schema Microsoft documents for Capture
/// (`docs/design/platform-facts.md`, "Avro record schema"): both property maps' value unions are
/// `["long","double","string","bytes"]`.
pub const DOCUMENTED_CANONICAL: &str = concat!(
    r#"{"name":"Microsoft.ServiceBus.Messaging.EventData","type":"record","fields":["#,
    r#"{"name":"SequenceNumber","type":"long"},"#,
    r#"{"name":"Offset","type":"string"},"#,
    r#"{"name":"EnqueuedTimeUtc","type":"string"},"#,
    r#"{"name":"SystemProperties","type":{"type":"map","values":["long","double","string","bytes"]}},"#,
    r#"{"name":"Properties","type":{"type":"map","values":["long","double","string","bytes"]}},"#,
    r#"{"name":"Body","type":["null","bytes"]}]}"#,
);

/// The Parsing Canonical Form of the schema seen in every real Capture file checked so far
/// (decision 0019): as documented, except that the `Properties` union has a fifth member, `null`,
/// after `bytes`.
pub const OBSERVED_CANONICAL: &str = concat!(
    r#"{"name":"Microsoft.ServiceBus.Messaging.EventData","type":"record","fields":["#,
    r#"{"name":"SequenceNumber","type":"long"},"#,
    r#"{"name":"Offset","type":"string"},"#,
    r#"{"name":"EnqueuedTimeUtc","type":"string"},"#,
    r#"{"name":"SystemProperties","type":{"type":"map","values":["long","double","string","bytes"]}},"#,
    r#"{"name":"Properties","type":{"type":"map","values":["long","double","string","bytes","null"]}},"#,
    r#"{"name":"Body","type":["null","bytes"]}]}"#,
);

/// The observed schema's text, exactly as every real Capture file checked so far has it. A file with
/// this text needs no parsing.
const OBSERVED_TEXT: &str = concat!(
    r#"{"type":"record","name":"EventData","namespace":"Microsoft.ServiceBus.Messaging","fields":["#,
    r#"{"name":"SequenceNumber","type":"long"},"#,
    r#"{"name":"Offset","type":"string"},"#,
    r#"{"name":"EnqueuedTimeUtc","type":"string"},"#,
    r#"{"name":"SystemProperties","type":{"type":"map","values":["long","double","string","bytes"]}},"#,
    r#"{"name":"Properties","type":{"type":"map","values":["long","double","string","bytes","null"]}},"#,
    r#"{"name":"Body","type":["null","bytes"]}]}"#,
);

/// The type of one branch of a property map's value union.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ValueKind {
    /// `long`
    Long,
    /// `double`
    Double,
    /// `string`
    String,
    /// `bytes`
    Bytes,
    /// `null`
    Null,
}

const FOUR_BRANCHES: &[ValueKind] = &[
    ValueKind::Long,
    ValueKind::Double,
    ValueKind::String,
    ValueKind::Bytes,
];
const FIVE_BRANCHES: &[ValueKind] = &[
    ValueKind::Long,
    ValueKind::Double,
    ValueKind::String,
    ValueKind::Bytes,
    ValueKind::Null,
];

/// Which expected schema a file was written with.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SchemaForm {
    /// The documented schema.
    Documented,
    /// The observed schema, with `null` in the `Properties` union.
    Observed,
}

impl SchemaForm {
    /// The branches of the `SystemProperties` value union, in union order.
    #[must_use]
    pub fn system_properties_union(self) -> &'static [ValueKind] {
        FOUR_BRANCHES
    }

    /// The branches of the `Properties` value union, in union order.
    #[must_use]
    pub fn properties_union(self) -> &'static [ValueKind] {
        match self {
            Self::Documented => FOUR_BRANCHES,
            Self::Observed => FIVE_BRANCHES,
        }
    }

    /// Matches a writer schema, as found in a file header, to an expected form. `Ok(None)` means
    /// the schema is valid Avro but not one the specialised decoder handles.
    ///
    /// The exact text of a known schema matches at once. Any other text is parsed and matched on
    /// Parsing Canonical Form, which ignores whitespace, attribute order, `doc`,
    /// `aliases` and defaults, and keeps names, field order and types.
    ///
    /// # Errors
    ///
    /// [`DecodeError::InvalidSchema`] if the text is not a valid Avro schema.
    pub fn match_writer_schema(json: &str) -> Result<Option<Self>, DecodeError> {
        if let Some(form) = Self::of_known_text(json) {
            return Ok(Some(form));
        }
        Ok(Self::of(&parse_schema(json)?))
    }

    /// The form of a schema whose exact text is known, so that it need not be parsed.
    fn of_known_text(json: &str) -> Option<Self> {
        (json == OBSERVED_TEXT).then_some(Self::Observed)
    }

    /// The expected form a parsed schema has, if any.
    pub(crate) fn of(schema: &Schema) -> Option<Self> {
        let canonical = schema.canonical_form();
        if canonical == DOCUMENTED_CANONICAL {
            Some(Self::Documented)
        } else if canonical == OBSERVED_CANONICAL {
            Some(Self::Observed)
        } else {
            None
        }
    }
}

/// Parses a writer schema found in a file header.
pub(crate) fn parse_schema(json: &str) -> Result<Schema, DecodeError> {
    // guard: invalid-schema
    Schema::parse_str(json).map_err(|error| DecodeError::InvalidSchema {
        message: error.to_string(),
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    use crate::header::Header;
    use crate::limits::Limits;

    /// The known text gives the form that parsing it gives.
    #[test]
    fn the_known_text_is_the_observed_schema() {
        let parsed = parse_schema(OBSERVED_TEXT).unwrap();
        assert_eq!(
            SchemaForm::of(&parsed),
            SchemaForm::of_known_text(OBSERVED_TEXT)
        );
    }

    /// `two-blocks`, a generated file, has the schema text of the real files checked. If the known text
    /// changed, such files would be parsed again: slower, and with the same result.
    #[test]
    fn a_file_in_the_known_form_has_the_known_text() {
        let file = include_bytes!("../../../testdata/capture/valid/two-blocks.avro");
        let header = Header::read(file, &Limits::default()).unwrap();
        assert_eq!(
            SchemaForm::of_known_text(header.schema_json),
            Some(SchemaForm::Observed)
        );
    }

    #[test]
    fn a_text_that_differs_by_one_space_is_not_known() {
        assert_eq!(
            SchemaForm::of_known_text(&format!("{OBSERVED_TEXT} ")),
            None
        );
    }
}
