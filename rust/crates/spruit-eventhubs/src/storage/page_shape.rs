//! Whether an answer is a page of a listing, as storage writes one.
//!
//! The library takes any XML, and leaves out what it does not find. A page of another kind, such as a proxy's own, would then be a
//! listing without files, and a read would pass over events without a word. So Spruit looks at the page itself (decision 0120).

use std::str;

use quick_xml::Reader;
use quick_xml::events::attributes::Attribute;
use quick_xml::events::{BytesDecl, BytesRef, BytesStart, Event};

use super::Unusable;

/// What could be a file, or the way to the next page. In a wrong place, it would be passed over without a word.
const NEVER_PASSED_OVER: [&[u8]; 3] = [b"Blobs", b"Blob", b"NextMarker"];

/// Whether the page is a listing. It has passed the check of its bounds before, so it is not nested deeply.
pub(super) fn check(page: &[u8]) -> Result<(), Unusable> {
    // Storage writes UTF-8. With a Cargo feature that another dependency can turn on, the reader would take other encodings too. It does
    // not look at the characters. Storage writes a name with others in percent form, and says so with an attribute.
    if !str::from_utf8(page).is_ok_and(|page| page.chars().all(is_xml_character)) {
        return Err(Unusable::Unexpected);
    }
    let mut reader = Reader::from_reader(page);
    let mut shape = Shape::default();
    loop {
        match reader.read_event() {
            Ok(Event::Eof) => return shape.ends(),
            Ok(event) => shape.add(&event)?,
            Err(_) => return Err(Unusable::Unexpected),
        }
    }
}

/// An element that is open, with what has already stood in it.
#[derive(Debug)]
enum Open {
    Listing {
        blobs: bool,
        next: bool,
    },
    Blobs,
    Entry {
        name: bool,
        properties: bool,
    },
    Properties {
        length: bool,
        etag: bool,
        tier: bool,
    },
    /// One whose text Spruit uses.
    Value,
    /// One that Spruit does not use, or one inside of it.
    Unused,
}

#[derive(Debug, Default)]
struct Shape {
    /// From the outermost element on.
    open: Vec<Open>,
    /// Something has come, if only the declaration.
    has_begun: bool,
    /// The outermost element has come.
    has_listing: bool,
}

impl Shape {
    fn add(&mut self, event: &Event<'_>) -> Result<(), Unusable> {
        let is_first = !self.has_begun;
        self.has_begun = true;
        match event {
            Event::Start(tag) => self.opens(tag),
            Event::Empty(tag) => {
                self.opens(tag)?;
                self.closes()
            }
            Event::End(_) => self.closes(),
            Event::GeneralRef(reference) if !is_xml_reference(reference) => {
                Err(Unusable::Unexpected)
            }
            Event::Text(text) if text.iter().all(u8::is_ascii_whitespace) => Ok(()),
            Event::Text(_) | Event::GeneralRef(_) | Event::CData(_) => self.has_text(),
            Event::Decl(declaration) => check_declaration(declaration, is_first),
            Event::DocType(_) => Err(Unusable::Unexpected),
            Event::Comment(_) | Event::PI(_) | Event::Eof => Ok(()),
        }
    }

    fn opens(&mut self, tag: &BytesStart<'_>) -> Result<(), Unusable> {
        let name = tag.name();
        let name: &[u8] = name.as_ref();
        // A listing has no namespaces. To resolve many of them takes long.
        if name.contains(&b':') || !tag.attributes().with_checks(false).all(is_plain) {
            return Err(Unusable::Unexpected);
        }
        let next = match (self.open.last_mut(), name) {
            (None, b"EnumerationResults") => {
                once(&mut self.has_listing)?;
                Open::Listing {
                    blobs: false,
                    next: false,
                }
            }
            (Some(Open::Listing { blobs, .. }), b"Blobs") => {
                once(blobs)?;
                Open::Blobs
            }
            (Some(Open::Listing { next, .. }), b"NextMarker") => {
                once(next)?;
                Open::Value
            }
            (Some(Open::Blobs), b"Blob") => Open::Entry {
                name: false,
                properties: false,
            },
            (Some(Open::Entry { name, .. }), b"Name") => {
                once(name)?;
                Open::Value
            }
            (Some(Open::Entry { properties, .. }), b"Properties") => {
                once(properties)?;
                Open::Properties {
                    length: false,
                    etag: false,
                    tier: false,
                }
            }
            (Some(Open::Properties { length, .. }), b"Content-Length") => {
                once(length)?;
                Open::Value
            }
            (Some(Open::Properties { etag, .. }), b"Etag") => {
                once(etag)?;
                Open::Value
            }
            (Some(Open::Properties { tier, .. }), b"AccessTier") => {
                once(tier)?;
                Open::Value
            }
            // Storage may add elements that Spruit does not know. One that it knows does no harm here either: no file is missed by it.
            (
                Some(
                    Open::Listing { .. }
                    | Open::Entry { .. }
                    | Open::Properties { .. }
                    | Open::Unused,
                ),
                other,
            ) if !NEVER_PASSED_OVER.contains(&other) => Open::Unused,
            _ => return Err(Unusable::Unexpected),
        };
        self.open.push(next);
        Ok(())
    }

    fn closes(&mut self) -> Result<(), Unusable> {
        let is_whole = match self.open.pop() {
            Some(Open::Listing { blobs, .. }) => blobs,
            Some(Open::Entry { name, properties }) => name && properties,
            Some(Open::Blobs | Open::Properties { .. } | Open::Value | Open::Unused) => true,
            None => false,
        };
        is_whole.then_some(()).ok_or(Unusable::Unexpected)
    }

    /// A text stands here. The library would pass over one between the elements.
    fn has_text(&self) -> Result<(), Unusable> {
        match self.open.last() {
            Some(Open::Value | Open::Unused) => Ok(()),
            Some(
                Open::Listing { .. } | Open::Blobs | Open::Entry { .. } | Open::Properties { .. },
            )
            | None => Err(Unusable::Unexpected),
        }
    }

    fn ends(&self) -> Result<(), Unusable> {
        (self.has_listing && self.open.is_empty())
            .then_some(())
            .ok_or(Unusable::Unexpected)
    }
}

/// A reference by a name, such as `&lt;`, writes no number.
fn is_xml_reference(reference: &BytesRef<'_>) -> bool {
    reference
        .resolve_char_ref()
        .is_ok_and(|character| character.is_none_or(is_xml_character))
}

/// The same for all references in the value of an attribute, which the reader does not take apart.
fn has_xml_references(value: &[u8]) -> bool {
    str::from_utf8(value).is_ok_and(|value| {
        value
            .split('&')
            .skip(1)
            .filter_map(|rest| rest.split_once(';'))
            .all(|(name, _)| is_xml_reference(&BytesRef::new(name)))
    })
}

/// Whether XML 1.0 allows the character.
fn is_xml_character(character: char) -> bool {
    matches!(character, '\t' | '\n' | '\r' | ' '..='\u{fffd}' | '\u{10000}'..)
}

/// Marks what has come, if it has not come before.
fn once(has_come: &mut bool) -> Result<(), Unusable> {
    if *has_come {
        return Err(Unusable::Unexpected);
    }
    *has_come = true;
    Ok(())
}

/// Whether the attribute can be read, has no prefix, declares no namespace and holds only what XML allows.
fn is_plain<E>(attribute: Result<Attribute<'_>, E>) -> bool {
    attribute.is_ok_and(|attribute| {
        let name: &[u8] = attribute.key.as_ref();
        name != b"xmlns" && !name.contains(&b':') && has_xml_references(&attribute.value)
    })
}

/// A declaration stands at the beginning, names XML 1.0 (decision 0122), and names UTF-8 or no encoding.
fn check_declaration(declaration: &BytesDecl<'_>, is_first: bool) -> Result<(), Unusable> {
    let is_utf_8 = match declaration.encoding() {
        None => true,
        Some(encoding) => encoding.is_ok_and(|encoding| encoding.eq_ignore_ascii_case(b"utf-8")),
    };
    let is_xml_1_0 = declaration
        .version()
        .is_ok_and(|version| version.as_ref() == b"1.0");
    (is_first && is_xml_1_0 && is_utf_8)
        .then_some(())
        .ok_or(Unusable::Unexpected)
}
