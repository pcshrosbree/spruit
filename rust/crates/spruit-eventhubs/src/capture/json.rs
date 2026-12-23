//! A strict JSON reader for the text of a file's schema, which is untrusted.
//!
//! It accepts what RFC 8259 does, less what programs read in different ways: an object with the same member twice, half
//! of a surrogate pair, and deep nesting (CAP-14). General JSON libraries allow some of these, or refuse a number that
//! is too large for them, so two of them would not agree on which files can be read.
//!
//! The limit on the size of a metadata entry bounds the text, and with it the memory that a value takes: about 30 times the
//! text's size, for the worst text that was tried.

use std::borrow::Cow;

/// How deep objects and arrays may be nested, the outermost counted as 1. It bounds the recursion, and is the same in
/// every implementation, so it is not one of the limits that a user can raise.
pub(crate) const MAX_DEPTH: usize = 64;

/// A JSON value, with as much of it as the comparison of schemas looks at.
#[derive(Debug, PartialEq, Eq)]
pub(crate) enum Json<'t> {
    Text(Cow<'t, str>),
    Array(Vec<Self>),
    /// The members, sorted by name. No name is there twice.
    Object(Vec<(Cow<'t, str>, Self)>),
    /// A number, `true`, `false` or `null`.
    Other,
}

impl<'t> Json<'t> {
    /// Reads `text` as one JSON value.
    pub(crate) fn parse(text: &'t str) -> Result<Self, JsonError> {
        let mut parser = Parser { text, at: 0 };
        let value = parser.value(0)?;
        parser.skip_spaces();
        if parser.at < text.len() {
            return Err(JsonError::NotReadable);
        }
        Ok(value)
    }

    /// The object's member called `name`. `None` if there is none, or if this is no object.
    pub(crate) fn member(&self, name: &str) -> Option<&Self> {
        let Self::Object(members) = self else {
            return None;
        };
        let at = members
            .binary_search_by(|(member, _)| member.as_ref().cmp(name))
            .ok()?;
        members.get(at).map(|(_, value)| value)
    }

    pub(crate) fn as_text(&self) -> Option<&str> {
        if let Self::Text(text) = self {
            Some(text)
        } else {
            None
        }
    }
}

/// Why a text could not be read.
#[derive(Debug, PartialEq, Eq)]
pub(crate) enum JsonError {
    /// It is not JSON, or breaks another rule of CAP-14. What is wrong and where is not said: JSON libraries do not
    /// agree on that, and the text can hold anything.
    NotReadable,
    /// There is no memory for this many bytes more.
    Allocation(usize),
}

struct Parser<'t> {
    text: &'t str,
    /// The next byte to read. It is at the start of a character, except while the bytes of a string are passed over.
    at: usize,
}

impl<'t> Parser<'t> {
    fn peek(&self) -> Option<u8> {
        self.text.as_bytes().get(self.at).copied()
    }

    /// Passes over `count` bytes, which have been looked at.
    fn pass(&mut self, count: usize) {
        self.at = self.at.saturating_add(count);
    }

    /// Passes over `wanted` if it comes next, and says whether it did.
    fn take(&mut self, wanted: &str) -> bool {
        let there = self
            .text
            .get(self.at..)
            .is_some_and(|rest| rest.starts_with(wanted));
        if there {
            self.pass(wanted.len());
        }
        there
    }

    fn expect(&mut self, wanted: &str) -> Result<(), JsonError> {
        if self.take(wanted) {
            Ok(())
        } else {
            Err(JsonError::NotReadable)
        }
    }

    fn skip_spaces(&mut self) {
        while matches!(self.peek(), Some(b' ' | b'\t' | b'\n' | b'\r')) {
            self.pass(1);
        }
    }

    /// Reads a value inside `depth` objects and arrays, with the spaces before it.
    fn value(&mut self, depth: usize) -> Result<Json<'t>, JsonError> {
        self.skip_spaces();
        match self.peek().ok_or(JsonError::NotReadable)? {
            b'"' => Ok(Json::Text(self.string()?)),
            b'{' => self.object(deeper(depth)?),
            b'[' => self.array(deeper(depth)?),
            b't' => self.word("true"),
            b'f' => self.word("false"),
            b'n' => self.word("null"),
            _ => self.number(),
        }
    }

    fn word(&mut self, word: &str) -> Result<Json<'t>, JsonError> {
        self.expect(word)?;
        Ok(Json::Other)
    }

    fn object(&mut self, depth: usize) -> Result<Json<'t>, JsonError> {
        self.expect("{")?;
        let mut members = Vec::new();
        self.skip_spaces();
        if self.take("}") {
            return Ok(Json::Object(members));
        }
        loop {
            self.skip_spaces();
            let name = self.string()?;
            self.skip_spaces();
            self.expect(":")?;
            push(&mut members, (name, self.value(depth)?))?;
            self.skip_spaces();
            if self.take("}") {
                break;
            }
            self.expect(",")?;
        }
        // Sorted, a repeated name is next to itself. Comparing each name with all others would take too long for a
        // hostile text of many members.
        members.sort_unstable_by(|(one, _), (other, _)| one.cmp(other));
        let twice = members
            .iter()
            .zip(members.iter().skip(1))
            .any(|((one, _), (next, _))| one == next);
        if twice {
            return Err(JsonError::NotReadable);
        }
        Ok(Json::Object(members))
    }

    fn array(&mut self, depth: usize) -> Result<Json<'t>, JsonError> {
        self.expect("[")?;
        let mut items = Vec::new();
        self.skip_spaces();
        if self.take("]") {
            return Ok(Json::Array(items));
        }
        loop {
            push(&mut items, self.value(depth)?)?;
            self.skip_spaces();
            if self.take("]") {
                return Ok(Json::Array(items));
            }
            self.expect(",")?;
        }
    }

    /// Reads a string, borrowed from the text if it has no escapes.
    fn string(&mut self) -> Result<Cow<'t, str>, JsonError> {
        self.expect("\"")?;
        let plain = self.plain()?;
        if self.take("\"") {
            return Ok(Cow::Borrowed(plain));
        }
        let mut read = String::new();
        append(&mut read, plain)?;
        while !self.take("\"") {
            // A control character is not allowed, so it fails here too.
            self.expect("\\")?;
            let mut buffer = [0; char::MAX_LEN_UTF8];
            append(&mut read, self.escaped()?.encode_utf8(&mut buffer))?;
            append(&mut read, self.plain()?)?;
        }
        Ok(Cow::Owned(read))
    }

    /// Passes over the part of a string up to its end, an escape or a control character.
    fn plain(&mut self) -> Result<&'t str, JsonError> {
        let start = self.at;
        while !matches!(
            self.peek().ok_or(JsonError::NotReadable)?,
            b'"' | b'\\' | 0..=0x1f
        ) {
            self.pass(1);
        }
        // Both ends are at the start of a character: every byte that ends the loop is one of its own.
        self.text.get(start..self.at).ok_or(JsonError::NotReadable)
    }

    /// Reads what follows a backslash.
    fn escaped(&mut self) -> Result<char, JsonError> {
        let kind = self.peek().ok_or(JsonError::NotReadable)?;
        let character = match kind {
            b'"' | b'\\' | b'/' => char::from(kind),
            b'b' => '\u{8}',
            b'f' => '\u{c}',
            b'n' => '\n',
            b'r' => '\r',
            b't' => '\t',
            b'u' => {
                self.pass(1);
                return self.unicode();
            }
            _ => return Err(JsonError::NotReadable),
        };
        self.pass(1);
        Ok(character)
    }

    /// Reads what follows `\u`: four hexadecimal digits, and for a character beyond them the second half of its pair.
    fn unicode(&mut self) -> Result<char, JsonError> {
        let first = self.four_digits()?;
        let second = if (0xd800..0xdc00).contains(&first) {
            self.expect("\\u")?;
            Some(self.four_digits()?)
        } else {
            None
        };
        // It refuses a half without the other, and two that make no pair.
        char::decode_utf16(std::iter::once(first).chain(second))
            .next()
            .and_then(Result::ok)
            .ok_or(JsonError::NotReadable)
    }

    fn four_digits(&mut self) -> Result<u16, JsonError> {
        const DIGITS: usize = 4;
        let end = self.at.saturating_add(DIGITS);
        let digits = self.text.get(self.at..end).ok_or(JsonError::NotReadable)?;
        // The conversion below takes a sign as well.
        if !digits.bytes().all(|byte| byte.is_ascii_hexdigit()) {
            return Err(JsonError::NotReadable);
        }
        self.at = end;
        u16::from_str_radix(digits, 16).map_err(|_| JsonError::NotReadable)
    }

    /// Checks a number's form. Its value is not used, so any size is fine.
    fn number(&mut self) -> Result<Json<'t>, JsonError> {
        self.take("-");
        // No digit may follow a zero at the start. Whoever reads on then finds one where none can be.
        if !self.take("0") {
            self.digits()?;
        }
        if self.take(".") {
            self.digits()?;
        }
        if self.take("e") || self.take("E") {
            let _ = self.take("+") || self.take("-");
            self.digits()?;
        }
        Ok(Json::Other)
    }

    /// Passes over one digit or more.
    fn digits(&mut self) -> Result<(), JsonError> {
        let start = self.at;
        while self.peek().is_some_and(|byte| byte.is_ascii_digit()) {
            self.pass(1);
        }
        if self.at == start {
            return Err(JsonError::NotReadable);
        }
        Ok(())
    }
}

/// The depth inside one more object or array.
fn deeper(depth: usize) -> Result<usize, JsonError> {
    if depth >= MAX_DEPTH {
        return Err(JsonError::NotReadable);
    }
    Ok(depth.saturating_add(1))
}

/// Adds an item. The first gets a place of its own size: most lists of a hostile text can be made to have only one, and a
/// vector would otherwise start with room for four.
fn push<T>(items: &mut Vec<T>, item: T) -> Result<(), JsonError> {
    if items.is_empty() {
        items.try_reserve_exact(1)
    } else {
        items.try_reserve(1)
    }
    .map_err(|_| JsonError::Allocation(size_of::<T>()))?;
    items.push(item);
    Ok(())
}

fn append(text: &mut String, more: &str) -> Result<(), JsonError> {
    text.try_reserve(more.len())
        .map_err(|_| JsonError::Allocation(more.len()))?;
    text.push_str(more);
    Ok(())
}
