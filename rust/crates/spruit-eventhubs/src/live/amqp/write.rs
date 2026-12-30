//! The frames that we write. How long one is gets worked out first, so no memory is taken for one that is too large, and its bytes stand in
//! one piece of memory from the start.

use super::frame::{FrameKind, HEADER_LENGTH};
use super::read::Role;
use super::{SELECTOR_NAME, code};

/// Where the contents of our frames begin, in words of four bytes.
const PLACE: u8 = 2;
/// The format of every message that has sections, as the standard has them.
const MESSAGE_FORMAT: u32 = 0;

/// Why a frame was not written.
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
pub(crate) enum NotWritten {
    #[error("the frame would be larger than the hub allows")]
    TooLarge,
    #[error("there is no memory for the frame")]
    OutOfMemory,
}

/// Takes values, and either counts their bytes or writes them down.
///
/// It has no `Debug`: a token can stand in it.
pub(crate) struct Values {
    /// `None` as long as it only counts.
    bytes: Option<Vec<u8>>,
    length: usize,
    /// How many there are, in the list or map that is being written.
    count: u32,
}

/// A frame with these contents, of `most` bytes at most. `contents` is called twice and has to give the same both times.
pub(crate) fn frame(
    kind: FrameKind,
    channel: u16,
    most: usize,
    contents: impl Fn(&mut Values),
) -> Result<Vec<u8>, NotWritten> {
    let size = length(&contents).saturating_add(HEADER_LENGTH);
    let size_there = u32::try_from(size)
        .ok()
        .filter(|_| size <= most)
        .ok_or(NotWritten::TooLarge)?;
    let mut bytes = Vec::new();
    bytes
        .try_reserve_exact(size)
        .map_err(|_| NotWritten::OutOfMemory)?;
    let mut values = Values {
        bytes: Some(bytes),
        length: 0,
        count: 0,
    };
    values.put(&size_there.to_be_bytes());
    values.put(&[PLACE, kind.code()]);
    values.put(&channel.to_be_bytes());
    contents(&mut values);
    Ok(values.bytes.unwrap_or_default())
}

/// How many bytes these contents have.
pub(crate) fn length(contents: impl Fn(&mut Values)) -> usize {
    let mut counted = Values::that_count();
    contents(&mut counted);
    counted.length
}

/// Our sign of life.
pub(crate) const SIGN_OF_LIFE: [u8; HEADER_LENGTH] = [0, 0, 0, 8, PLACE, 0, 0, 0];

impl Values {
    fn that_count() -> Self {
        Self {
            bytes: None,
            length: 0,
            count: 0,
        }
    }

    fn put(&mut self, bytes: &[u8]) {
        self.length = self.length.saturating_add(bytes.len());
        if let Some(written) = &mut self.bytes {
            written.extend_from_slice(bytes);
        }
    }

    fn value(&mut self, code: u8, bytes: &[u8]) {
        self.put(&[code]);
        self.put(bytes);
        self.count = self.count.saturating_add(1);
    }

    /// A value whose length stands before it.
    fn long_value(&mut self, code: u8, bytes: &[u8]) {
        self.value(code, &length_of(bytes.len()));
        self.put(bytes);
    }

    pub(crate) fn null(&mut self) {
        self.value(0x40, &[]);
    }

    /// A value, or null.
    pub(crate) fn optional<T>(&mut self, value: Option<T>, write: impl Fn(&mut Self, T)) {
        match value {
            Some(value) => write(self, value),
            None => self.null(),
        }
    }

    pub(crate) fn boolean(&mut self, value: bool) {
        self.value(if value { 0x41 } else { 0x42 }, &[]);
    }

    pub(crate) fn ubyte(&mut self, value: u8) {
        self.value(0x50, &[value]);
    }

    pub(crate) fn ushort(&mut self, value: u16) {
        self.value(0x60, &value.to_be_bytes());
    }

    pub(crate) fn uint(&mut self, value: u32) {
        self.value(0x70, &value.to_be_bytes());
    }

    pub(crate) fn ulong(&mut self, value: u64) {
        self.value(0x80, &value.to_be_bytes());
    }

    /// In milliseconds since 1970.
    pub(crate) fn timestamp(&mut self, value: i64) {
        self.value(0x83, &value.to_be_bytes());
    }

    pub(crate) fn binary(&mut self, value: &[u8]) {
        self.long_value(0xb0, value);
    }

    pub(crate) fn string(&mut self, value: &str) {
        self.long_value(0xb1, value.as_bytes());
    }

    /// `name` has to be ASCII, as the names of the standard are.
    pub(crate) fn symbol(&mut self, name: &'static str) {
        self.long_value(0xb3, name.as_bytes());
    }

    pub(crate) fn list(&mut self, items: impl Fn(&mut Self)) {
        self.compound(0xd0, items);
    }

    /// `entries` writes each key and, behind it, its value.
    pub(crate) fn map(&mut self, entries: impl Fn(&mut Self)) {
        self.compound(0xd1, entries);
    }

    /// A list or a map. Its size and its count stand before what is in it, so that is counted first.
    fn compound(&mut self, code: u8, items: impl Fn(&mut Self)) {
        let mut inside = Self::that_count();
        items(&mut inside);
        let count = inside.count.to_be_bytes();
        self.value(code, &length_of(inside.length.saturating_add(count.len())));
        self.put(&count);
        let outside = self.count;
        items(self);
        self.count = outside;
    }

    /// The one value that `value` writes, with a descriptor. Together they count as one.
    pub(crate) fn described(&mut self, code: u64, value: impl Fn(&mut Self)) {
        self.put(&[0x00, 0x80]);
        self.put(&code.to_be_bytes());
        value(self);
    }
}

/// A length that has no place in four bytes makes the frame too large in any case.
fn length_of(length: usize) -> [u8; 4] {
    u32::try_from(length).unwrap_or(u32::MAX).to_be_bytes()
}

/// The two ways to log in without saying who we are.
pub(crate) const MSSBCBS: &str = "MSSBCBS";
pub(crate) const ANONYMOUS: &str = "ANONYMOUS";

/// Chooses a way to log in. Nothing goes out with it: the token comes later, over a link.
pub(crate) fn sasl_init(to: &mut Values, way: &'static str) {
    to.described(code::SASL_INIT, |to| {
        to.list(|to| {
            to.symbol(way);
            to.null();
            to.null();
        });
    });
}

/// Our `open`. It says nothing of the computer or the program.
#[derive(Debug, Clone, Copy)]
pub(crate) struct OurOpen<'a> {
    /// Another one for each connection, without a meaning.
    pub(crate) container: &'a str,
    pub(crate) host: &'a str,
    pub(crate) max_frame_size: u32,
    pub(crate) channel_max: u16,
    /// In milliseconds.
    pub(crate) idle_time_out: u32,
}

impl OurOpen<'_> {
    pub(crate) fn write(&self, to: &mut Values) {
        to.described(code::OPEN, |to| {
            to.list(|to| {
                to.string(self.container);
                to.string(self.host);
                to.uint(self.max_frame_size);
                to.ushort(self.channel_max);
                to.uint(self.idle_time_out);
            });
        });
    }
}

/// Our `begin`, which never answers one of the hub's.
#[derive(Debug, Clone, Copy)]
pub(crate) struct OurBegin {
    pub(crate) next_outgoing_id: u32,
    pub(crate) incoming_window: u32,
    pub(crate) outgoing_window: u32,
    pub(crate) handle_max: u32,
}

impl OurBegin {
    pub(crate) fn write(&self, to: &mut Values) {
        to.described(code::BEGIN, |to| {
            to.list(|to| {
                to.null();
                to.uint(self.next_outgoing_id);
                to.uint(self.incoming_window);
                to.uint(self.outgoing_window);
                to.uint(self.handle_max);
            });
        });
    }
}

/// Our `attach`. The names in it can hold what a program chose, so it has no `Debug`.
#[derive(Clone, Copy)]
pub(crate) struct OurAttach<'a> {
    pub(crate) name: &'a str,
    pub(crate) handle: u32,
    pub(crate) role: Role,
    /// Whether the sender of this link settles each message as it sends it.
    pub(crate) is_sent_settled: bool,
    pub(crate) source: Option<&'a str>,
    /// The expression by which the hub chooses among the source's messages.
    pub(crate) selector: Option<&'a str>,
    pub(crate) target: Option<&'a str>,
    pub(crate) max_message_size: Option<u64>,
}

impl OurAttach<'_> {
    pub(crate) fn write(&self, to: &mut Values) {
        to.described(code::ATTACH, |to| {
            to.list(|to| {
                to.string(self.name);
                to.uint(self.handle);
                to.boolean(self.role == Role::Receiver);
                to.ubyte(u8::from(self.is_sent_settled));
                // The receiver settles first.
                to.ubyte(0);
                to.described(code::SOURCE, |to| self.write_source(to));
                to.described(code::TARGET, |to| {
                    to.list(|to| to.optional(self.target, Values::string));
                });
                to.null();
                to.null();
                // A sender has to say where its count begins.
                to.optional((self.role == Role::Sender).then_some(0), Values::uint);
                to.optional(self.max_message_size, Values::ulong);
            });
        });
    }

    fn write_source(&self, to: &mut Values) {
        to.list(|to| {
            to.optional(self.source, Values::string);
            if let Some(selector) = self.selector {
                for _ in 0..6 {
                    to.null();
                }
                to.map(|to| {
                    to.symbol(SELECTOR_NAME);
                    to.described(code::SELECTOR, |to| to.string(selector));
                });
            }
        });
    }
}

/// Our `flow`, about a session and one of its links.
#[derive(Debug, Clone, Copy)]
pub(crate) struct OurFlow {
    /// `None` until the hub's `begin` has come.
    pub(crate) next_incoming_id: Option<u32>,
    pub(crate) incoming_window: u32,
    pub(crate) next_outgoing_id: u32,
    pub(crate) outgoing_window: u32,
    pub(crate) link: Option<OurLinkFlow>,
}

#[derive(Debug, Clone, Copy)]
pub(crate) struct OurLinkFlow {
    pub(crate) handle: u32,
    pub(crate) delivery_count: u32,
    pub(crate) credit: u32,
    /// The answer of a sender that has given its credit back.
    pub(crate) drain: bool,
}

impl OurFlow {
    pub(crate) fn write(&self, to: &mut Values) {
        to.described(code::FLOW, |to| {
            to.list(|to| {
                to.optional(self.next_incoming_id, Values::uint);
                to.uint(self.incoming_window);
                to.uint(self.next_outgoing_id);
                to.uint(self.outgoing_window);
                if let Some(link) = self.link {
                    to.uint(link.handle);
                    to.uint(link.delivery_count);
                    to.uint(link.credit);
                    to.null();
                    to.boolean(link.drain);
                }
            });
        });
    }
}

/// A `transfer` with a whole message, settled. `message` writes its sections.
pub(crate) fn transfer(
    to: &mut Values,
    handle: u32,
    delivery_id: u32,
    message: impl Fn(&mut Values),
) {
    to.described(code::TRANSFER, |to| {
        to.list(|to| {
            to.uint(handle);
            to.uint(delivery_id);
            to.binary(&delivery_id.to_be_bytes());
            to.uint(MESSAGE_FORMAT);
            to.boolean(true);
        });
    });
    message(to);
}

/// The message that hands a token to the hub. It has no `Debug`.
#[derive(Clone, Copy)]
pub(crate) struct PutToken<'a> {
    /// The hub's answer names it.
    pub(crate) id: &'a str,
    pub(crate) answer_to: &'a str,
    /// The hub that the token is for.
    pub(crate) audience: &'a str,
    /// In milliseconds since 1970.
    pub(crate) runs_out: i64,
    pub(crate) token: &'a str,
}

impl PutToken<'_> {
    pub(crate) fn write(&self, to: &mut Values) {
        to.described(code::PROPERTIES, |to| {
            to.list(|to| {
                to.string(self.id);
                // Who sends it, to whom, and about what.
                for _ in 0..3 {
                    to.null();
                }
                to.string(self.answer_to);
            });
        });
        to.described(code::APPLICATION_PROPERTIES, |to| {
            to.map(|to| {
                to.string("operation");
                to.string("put-token");
                to.string("type");
                to.string("jwt");
                to.string("name");
                to.string(self.audience);
                to.string("expiration");
                to.timestamp(self.runs_out);
            });
        });
        to.described(code::VALUE, |to| to.string(self.token));
    }
}

/// Accepts and settles the hub's deliveries from `first` to `last`.
pub(crate) fn accept(to: &mut Values, first: u32, last: u32) {
    to.described(code::DISPOSITION, |to| {
        to.list(|to| {
            to.boolean(true);
            to.uint(first);
            to.uint(last);
            to.boolean(true);
            to.described(code::ACCEPTED, |to| to.list(|_| ()));
        });
    });
}

/// Ends a link for good, as an answer to the hub's `detach`.
pub(crate) fn detach(to: &mut Values, handle: u32) {
    to.described(code::DETACH, |to| {
        to.list(|to| {
            to.uint(handle);
            to.boolean(true);
        });
    });
}

/// Ends a session.
pub(crate) fn end(to: &mut Values) {
    to.described(code::END, |to| to.list(|_| ()));
}

/// Ends the connection.
pub(crate) fn close(to: &mut Values) {
    to.described(code::CLOSE, |to| to.list(|_| ()));
}
