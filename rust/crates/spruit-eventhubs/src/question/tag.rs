//! What stands between the brackets of an opening tag, and of a declaration.
//!
//! `quick-xml` finds where a tag ends, and looks at little of what is in it. An answer has to be well-formed, so Spruit takes
//! the tag apart itself.

use super::NotValid;
use super::names;

/// An attribute as it is written.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) struct Attribute<'t> {
    pub(super) name: &'t str,
    /// Without its quotes. A reference in it is not resolved yet.
    pub(super) value: &'t str,
}

/// The tag's name, which is not checked, and its attributes.
pub(super) fn split(tag: &str) -> Result<(&str, Vec<Attribute<'_>>), NotValid> {
    let end = tag.find(names::is_space).unwrap_or(tag.len());
    let (name, mut rest) = tag.split_at_checked(end).ok_or(NotValid::NotXml)?;
    let mut attributes = Vec::new();
    loop {
        let next = rest.trim_start_matches(names::is_space);
        if next.is_empty() {
            return Ok((name, attributes));
        }
        // Before each attribute there is a space.
        if next.len() == rest.len() {
            return Err(NotValid::NotXml);
        }
        let (attribute, behind) = first(next).ok_or(NotValid::NotXml)?;
        attributes.push(attribute);
        rest = behind;
    }
}

/// The attribute at the beginning of the text, and what stands behind it.
fn first(text: &str) -> Option<(Attribute<'_>, &str)> {
    let (name, rest) = text.split_once('=')?;
    let rest = rest.trim_start_matches(names::is_space);
    let quote = rest.chars().next().filter(|c| matches!(c, '"' | '\''))?;
    let (value, behind) = rest.strip_prefix(quote)?.split_once(quote)?;
    let name = name.trim_end_matches(names::is_space);
    (!value.contains('<')).then_some((Attribute { name, value }, behind))
}

impl Attribute<'_> {
    /// The value with every reference resolved, and with a space for each line end or tab that is written as itself.
    pub(super) fn text(&self) -> Result<String, NotValid> {
        let mut text = String::with_capacity(self.value.len());
        let mut rest = self.value;
        while let Some((before, behind)) = rest.split_once('&') {
            text.extend(before.chars().map(as_space));
            let (name, behind) = behind.split_once(';').ok_or(NotValid::NotXml)?;
            text.push(names::referred(name).ok_or(NotValid::NotXml)?);
            rest = behind;
        }
        text.extend(rest.chars().map(as_space));
        Ok(text)
    }
}

fn as_space(character: char) -> char {
    if names::is_space(character) {
        ' '
    } else {
        character
    }
}
