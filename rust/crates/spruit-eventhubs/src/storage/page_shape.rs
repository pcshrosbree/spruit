//! Whether an answer is a page of a listing, as storage writes one.
//!
//! The library takes any XML, and leaves out what it does not find. A page of another kind, such as a proxy's own, would then be a
//! listing without files, and a read would pass over events without a word. So Spruit looks at the page itself (decision 0111).

use std::str;

use quick_xml::Reader;
use quick_xml::events::attributes::Attribute;
use quick_xml::events::{BytesDecl, BytesStart, Event};

use super::NoPage;

/// The elements that Spruit uses. Each has one place where it may stand.
const USED: [&[u8]; 9] = [
    b"EnumerationResults",
    b"Blobs",
    b"NextMarker",
    b"Blob",
    b"Name",
    b"Properties",
    b"Content-Length",
    b"Etag",
    b"AccessTier",
];

/// Whether the page is a listing. It has passed the check of its bounds before, so it is not nested deeply.
pub(super) fn check(page: &[u8]) -> Result<(), NoPage> {
    // Storage writes UTF-8. With a Cargo feature that another dependency can turn on, the reader would take other encodings too.
    if str::from_utf8(page).is_err() {
        return Err(NoPage::NotAListing);
    }
    let mut reader = Reader::from_reader(page);
    let mut shape = Shape::default();
    loop {
        match reader.read_event() {
            Ok(Event::Eof) => return shape.ends(),
            Ok(event) => shape.add(&event)?,
            Err(_) => return Err(NoPage::NotAListing),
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
    fn add(&mut self, event: &Event<'_>) -> Result<(), NoPage> {
        let is_first = !self.has_begun;
        self.has_begun = true;
        match event {
            Event::Start(tag) => self.opens(tag),
            Event::Empty(tag) => {
                self.opens(tag)?;
                self.closes()
            }
            Event::End(_) => self.closes(),
            Event::Text(text) if text.iter().all(u8::is_ascii_whitespace) => Ok(()),
            Event::Text(_) | Event::GeneralRef(_) | Event::CData(_) => self.has_text(),
            Event::Decl(declaration) => says_utf_8(declaration, is_first),
            Event::DocType(_) => Err(NoPage::NotAListing),
            Event::Comment(_) | Event::PI(_) | Event::Eof => Ok(()),
        }
    }

    fn opens(&mut self, tag: &BytesStart<'_>) -> Result<(), NoPage> {
        let name = tag.name();
        let name: &[u8] = name.as_ref();
        // A listing has no namespaces. To resolve many of them takes long.
        if name.contains(&b':') || !tag.attributes().with_checks(false).all(is_plain) {
            return Err(NoPage::NotAListing);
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
            (Some(Open::Unused), _) => Open::Unused,
            // Storage may add elements that Spruit does not know.
            (Some(Open::Listing { .. } | Open::Entry { .. } | Open::Properties { .. }), other)
                if !USED.contains(&other) =>
            {
                Open::Unused
            }
            _ => return Err(NoPage::NotAListing),
        };
        self.open.push(next);
        Ok(())
    }

    fn closes(&mut self) -> Result<(), NoPage> {
        let is_whole = match self.open.pop() {
            Some(Open::Listing { blobs, .. }) => blobs,
            Some(Open::Entry { name, properties }) => name && properties,
            Some(Open::Blobs | Open::Properties { .. } | Open::Value | Open::Unused) => true,
            None => false,
        };
        is_whole.then_some(()).ok_or(NoPage::NotAListing)
    }

    /// A text stands here. The library would pass over one between the elements.
    fn has_text(&self) -> Result<(), NoPage> {
        match self.open.last() {
            Some(Open::Value | Open::Unused) => Ok(()),
            Some(
                Open::Listing { .. } | Open::Blobs | Open::Entry { .. } | Open::Properties { .. },
            )
            | None => Err(NoPage::NotAListing),
        }
    }

    fn ends(&self) -> Result<(), NoPage> {
        (self.has_listing && self.open.is_empty())
            .then_some(())
            .ok_or(NoPage::NotAListing)
    }
}

/// Marks what has come, if it has not come before.
fn once(has_come: &mut bool) -> Result<(), NoPage> {
    if *has_come {
        return Err(NoPage::NotAListing);
    }
    *has_come = true;
    Ok(())
}

/// Whether the attribute can be read, has no prefix and declares no namespace.
fn is_plain<E>(attribute: Result<Attribute<'_>, E>) -> bool {
    attribute.is_ok_and(|attribute| {
        let name: &[u8] = attribute.key.as_ref();
        name != b"xmlns" && !name.contains(&b':')
    })
}

/// A declaration stands at the beginning, and names UTF-8 or no encoding.
fn says_utf_8(declaration: &BytesDecl<'_>, is_first: bool) -> Result<(), NoPage> {
    let is_utf_8 = match declaration.encoding() {
        None => true,
        Some(encoding) => encoding.is_ok_and(|encoding| encoding.eq_ignore_ascii_case(b"utf-8")),
    };
    (is_first && is_utf_8)
        .then_some(())
        .ok_or(NoPage::NotAListing)
}
