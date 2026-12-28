//! A whole XML document, part by part, with its namespaces. It is well-formed, or it ends with an error.
//!
//! The document's length is bounded before it comes here, and nothing here calls itself, so it has no bound of its own on the depth.

use quick_xml::Reader;
use quick_xml::events::Event;

use super::NotValid;
use super::names;
use super::tag::{self, Attribute};

/// What `xml:` stands for, in every document.
const XML: &str = "http://www.w3.org/XML/1998/namespace";
/// What `xmlns:` stands for. No document can use it otherwise.
const XMLNS: &str = "http://www.w3.org/2000/xmlns/";

#[derive(Debug)]
pub(super) enum Part<'d> {
    Opens {
        /// Empty if the element is in none.
        namespace: &'d str,
        name: &'d str,
    },
    Closes,
    /// A piece of an element's text, with every reference resolved. A text can come in several pieces.
    Text(String),
}

/// What a prefix stands for, from an element on and in all that is in it.
#[derive(Debug)]
struct Binding {
    depth: usize,
    /// Empty for elements without a prefix.
    prefix: String,
    namespace: String,
}

#[derive(Debug)]
pub(super) struct Document<'t> {
    reader: Reader<&'t [u8]>,
    bindings: Vec<Binding>,
    depth: usize,
    /// The last tag closes itself, and that has not been said yet.
    is_to_close: bool,
    /// Something has come, if only the declaration.
    has_begun: bool,
    /// The outermost element has come.
    has_outermost: bool,
    /// The name of the last element that opened.
    name: String,
}

impl<'t> Document<'t> {
    /// The text has no byte order mark, and each of its line ends is one `\n`.
    pub(super) fn new(text: &'t str) -> Result<Self, NotValid> {
        // `quick-xml` would leave out a mark at the beginning, and looks at no character.
        if text.starts_with('\u{feff}') || !text.chars().all(names::is_character) {
            return Err(NotValid::NotXml);
        }
        let mut reader = Reader::from_str(text);
        reader.config_mut().check_comments = true;
        Ok(Self {
            reader,
            bindings: Vec::new(),
            depth: 0,
            is_to_close: false,
            has_begun: false,
            has_outermost: false,
            name: String::new(),
        })
    }

    /// The next part, or `None` at the end of a whole document. After an error there is nothing more to ask for.
    pub(super) fn next(&mut self) -> Result<Option<Part<'_>>, NotValid> {
        if self.is_to_close {
            self.is_to_close = false;
            self.closes();
            return Ok(Some(Part::Closes));
        }
        loop {
            let event = self.reader.read_event().map_err(|_| NotValid::NotXml)?;
            let is_first = !self.has_begun;
            self.has_begun = true;
            match event {
                Event::Start(tag) => return self.opens(text_of(&tag)?).map(Some),
                Event::Empty(tag) => {
                    self.is_to_close = true;
                    return self.opens(text_of(&tag)?).map(Some);
                }
                Event::End(_) => {
                    self.closes();
                    return Ok(Some(Part::Closes));
                }
                Event::Text(text) => {
                    let text = text_of(&text)?;
                    if self.depth > 0 && !text.contains("]]>") {
                        return Ok(Some(Part::Text(text.to_owned())));
                    }
                    // Around the outermost element there is only white space.
                    check(self.depth == 0 && text.chars().all(names::is_space))?;
                }
                Event::CData(text) => {
                    check(self.depth > 0)?;
                    return Ok(Some(Part::Text(text_of(&text)?.to_owned())));
                }
                Event::GeneralRef(name) => {
                    check(self.depth > 0)?;
                    let character = names::referred(text_of(&name)?).ok_or(NotValid::NotXml)?;
                    return Ok(Some(Part::Text(character.into())));
                }
                Event::Decl(declaration) => {
                    check(is_first && is_declaration(text_of(&declaration)?)?)?;
                }
                Event::PI(instruction) => check(is_instruction(text_of(&instruction)?))?,
                Event::Comment(_) => {}
                Event::DocType(_) => return Err(NotValid::NotXml),
                Event::Eof => {
                    return check(self.has_outermost && self.depth == 0).map(|()| None);
                }
            }
        }
    }

    fn opens(&mut self, tag: &str) -> Result<Part<'_>, NotValid> {
        check(self.depth > 0 || !self.has_outermost)?;
        self.has_outermost = true;
        self.depth = self.depth.saturating_add(1);
        let (name, attributes) = tag::split(tag)?;
        // A tag can use a prefix before the place where it says what it stands for.
        for attribute in &attributes {
            self.bind(attribute)?;
        }
        self.check_attributes(&attributes)?;
        let (prefix, local) = names::split(name).ok_or(NotValid::NotXml)?;
        check(prefix != "xmlns")?;
        local.clone_into(&mut self.name);
        let namespace = self.namespace_of(prefix)?;
        Ok(Part::Opens {
            namespace,
            name: &self.name,
        })
    }

    fn closes(&mut self) {
        let depth = self.depth;
        while self
            .bindings
            .pop_if(|binding| binding.depth == depth)
            .is_some()
        {}
        self.depth = depth.saturating_sub(1);
    }

    /// Takes the attribute up if it says what a prefix stands for.
    fn bind(&mut self, attribute: &Attribute<'_>) -> Result<(), NotValid> {
        let prefix = match names::split(attribute.name).ok_or(NotValid::NotXml)? {
            ("", "xmlns") => "",
            ("xmlns", prefix) => prefix,
            _ => return Ok(()),
        };
        let namespace = attribute.text()?;
        // Only a name without a prefix can be put back into no namespace.
        check(prefix.is_empty() || !namespace.is_empty())?;
        check(prefix != "xmlns" && namespace != XMLNS)?;
        check((prefix == "xml") == (namespace == XML))?;
        self.bindings.push(Binding {
            depth: self.depth,
            prefix: prefix.to_owned(),
            namespace,
        });
        Ok(())
    }

    /// Each value can be read, and no attribute is there twice, also not with two prefixes for one namespace.
    fn check_attributes(&self, attributes: &[Attribute<'_>]) -> Result<(), NotValid> {
        let mut all = Vec::with_capacity(attributes.len());
        for attribute in attributes {
            attribute.text()?;
            all.push(
                match names::split(attribute.name).ok_or(NotValid::NotXml)? {
                    // The namespace of an element's own name does not count for its attributes.
                    ("", local) => (local, ""),
                    (prefix, local) => (local, self.namespace_of(prefix)?),
                },
            );
        }
        // The names come first: they differ mostly, and many can share one long namespace.
        all.sort_unstable();
        check(all.array_windows().all(|[one, next]| one != next))
    }

    /// What the prefix stands for here. An error if nothing has said it.
    fn namespace_of(&self, prefix: &str) -> Result<&str, NotValid> {
        let bound = self.bindings.iter().rev().find(|one| one.prefix == prefix);
        match (bound, prefix) {
            (Some(binding), _) => Ok(&binding.namespace),
            (None, "") => Ok(""),
            (None, "xml") => Ok(XML),
            (None, "xmlns") => Ok(XMLNS),
            (None, _) => Err(NotValid::NotXml),
        }
    }
}

/// Whether the declaration names XML 1.0, and UTF-8 or no encoding (decision 0122 has the same for a listing).
fn is_declaration(declaration: &str) -> Result<bool, NotValid> {
    let (_, attributes) = tag::split(declaration)?;
    let mut rest = attributes
        .iter()
        .map(|one| (one.name, one.value))
        .peekable();
    let has_version = rest.next() == Some(("version", "1.0"));
    let _ =
        rest.next_if(|(name, value)| *name == "encoding" && value.eq_ignore_ascii_case("utf-8")); // It can be left out.
    let _ = rest.next_if(|one| matches!(one, ("standalone", "yes" | "no"))); // And so can this.
    Ok(has_version && rest.next().is_none())
}

/// Whether the instruction has a name of its own. `xml` in any case belongs to XML.
fn is_instruction(instruction: &str) -> bool {
    let name = instruction
        .split(names::is_space)
        .next()
        .unwrap_or_default();
    names::is_name(name) && !name.eq_ignore_ascii_case("xml")
}

fn text_of(bytes: &[u8]) -> Result<&str, NotValid> {
    str::from_utf8(bytes).map_err(|_| NotValid::NotXml)
}

fn check(is_so: bool) -> Result<(), NotValid> {
    is_so.then_some(()).ok_or(NotValid::NotXml)
}
