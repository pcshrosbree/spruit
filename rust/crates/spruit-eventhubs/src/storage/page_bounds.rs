//! The bounds of a page. Whoever answers in storage's place can send anything (decision 0111), so they are checked before anything is
//! made of it.

use quick_xml::Reader;
use quick_xml::events::{BytesStart, Event};

use super::Unusable;

/// Spruit asks for so many entries.
pub(super) const MOST_ENTRIES: usize = 1_000;
/// 8 KB for each entry. A name has at most 1,024 characters.
///
/// A sound page could pass it: storage percent-encodes a name with a character that XML cannot write, with up to 9 bytes for each. A
/// thousand such names of nearly full length are refused, and the read ends with an error. Capture writes none. .NET has the same bound.
pub(super) const MOST_BYTES: usize = 8_192_000;
/// Three times what so many entries have. Each tag is one, opening or closing, and so are each attribute and each text.
pub(super) const MOST_PARTS: usize = 300_000;
/// A listing needs about five.
pub(super) const MOST_DEPTH: usize = 16;
/// No opening tag of a listing comes near it. It counts what stands between the brackets, attributes too.
pub(super) const LONGEST_TAG: usize = 65_536;

/// Whether the page stays within the bounds. Whether it is a listing is looked at after that.
pub(super) fn check(page: &[u8]) -> Result<(), Unusable> {
    let mut reader = Reader::from_reader(page);
    let mut count = Count::default();
    loop {
        match reader.read_event() {
            Ok(Event::Eof) => return Ok(()),
            Ok(event) => count.add(&event)?,
            Err(_) => return Err(Unusable::Unexpected),
        }
    }
}

/// What has come so far.
#[derive(Debug, Default)]
struct Count {
    entries: usize,
    parts: usize,
    depth: usize,
    /// The last part was text.
    in_text: bool,
}

impl Count {
    fn add(&mut self, event: &Event<'_>) -> Result<(), Unusable> {
        // The reader cuts a text at each `&`. All its pieces are one part, or a name with many of them would be too large.
        let is_text = matches!(event, Event::Text(_) | Event::GeneralRef(_));
        if !(is_text && self.in_text) {
            add_to(&mut self.parts, 1, MOST_PARTS)?;
        }
        self.in_text = is_text;
        match event {
            Event::Start(tag) => {
                add_to(&mut self.depth, 1, MOST_DEPTH)?;
                self.add_tag(tag)
            }
            Event::Empty(tag) => {
                // It is open and closed at once.
                add_to(&mut self.depth, 1, MOST_DEPTH)?;
                self.depth = self.depth.saturating_sub(1);
                self.add_tag(tag)
            }
            Event::End(_) => {
                self.depth = self.depth.saturating_sub(1);
                Ok(())
            }
            Event::Text(_)
            | Event::GeneralRef(_)
            | Event::CData(_)
            | Event::Comment(_)
            | Event::Decl(_)
            | Event::PI(_)
            | Event::DocType(_)
            | Event::Eof => Ok(()),
        }
    }

    fn add_tag(&mut self, tag: &BytesStart<'_>) -> Result<(), Unusable> {
        if tag.len() > LONGEST_TAG {
            return Err(Unusable::TooLarge);
        }
        // Without the check for a name that comes twice: it compares each with all before it.
        let attributes = tag.attributes().with_checks(false).count();
        add_to(&mut self.parts, attributes, MOST_PARTS)?;
        // With any prefix.
        if tag.local_name().as_ref() == b"Blob" {
            add_to(&mut self.entries, 1, MOST_ENTRIES)?;
        }
        Ok(())
    }
}

/// Adds to a count that must not pass its bound.
fn add_to(count: &mut usize, more: usize, most: usize) -> Result<(), Unusable> {
    *count = count.saturating_add(more);
    if *count > most {
        return Err(Unusable::TooLarge);
    }
    Ok(())
}
