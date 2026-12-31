//! The commands that a hub sends (part 2, section 2.7, and part 5, section 5.3.3). Each has the fields that Spruit uses. A field that the
//! standard gives a default has that if the hub leaves it out, and one that has to be there is there.
//!
//! No type here with a text of the hub's has a `Debug`.

use super::super::cursor::Cursor;
use super::super::hub::Condition;
use super::super::items::Items;
use super::super::message_error::{MessageError, MessageFault};
use super::super::value::{Compound, Value};
use super::fields::{Fields, code_of, described_list};
use super::{SELECTOR_NAME, code};

/// A hub sets this property in an `open` that is followed at once by a `close` with the reason (part 2, section 2.4.1).
const FAILED: &str = "amqp:connection-establishment-failed";

/// The longest `delivery-tag`, in bytes (part 2, section 2.8.7).
const LONGEST_TAG: usize = 32;

/// The highest code for the outcome of a login (part 5, section 5.3.3.6).
const LAST_OUTCOME: u8 = 4;

/// A command behind the login.
pub(crate) enum Command<'b> {
    Open(Open),
    Begin(Begin),
    Attach(Attach<'b>),
    Flow(Flow),
    Transfer(Transfer<'b>),
    Disposition(Disposition),
    Detach(Detach),
    /// The end of a session, with the reason if there is one.
    End(Option<Condition>),
    /// The end of the connection, with the reason if there is one.
    Close(Option<Condition>),
}

/// A step of the login that the hub takes.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Login {
    /// The ways to log in that Spruit knows, if the hub has them.
    Ways { mssbcbs: bool, anonymous: bool },
    /// 0 is good, and 1 refuses who logs in. 2 to 4 are faults of the hub's: 3 stays, and 4 passes.
    Outcome(u8),
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct Open {
    pub(crate) max_frame_size: u32,
    /// The highest number of a channel.
    pub(crate) channel_max: u16,
    /// In milliseconds. The hub ends a connection that is silent for so long. `None` or 0 if it sets no limit.
    pub(crate) idle_time_out: Option<u32>,
    /// A `close` with the reason follows.
    pub(crate) has_failed: bool,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct Begin {
    /// Our channel, if this answers a `begin` of ours.
    pub(crate) remote_channel: Option<u16>,
    pub(crate) next_outgoing_id: u32,
    pub(crate) incoming_window: u32,
    pub(crate) outgoing_window: u32,
    pub(crate) handle_max: u32,
}

/// The end of a link at which somebody stands.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Role {
    Sender,
    Receiver,
}

impl Role {
    fn of(is_receiver: bool) -> Self {
        if is_receiver {
            Self::Receiver
        } else {
            Self::Sender
        }
    }
}

/// How the sender of a link settles.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum SenderSettles {
    Never,
    Always,
    AsItLikes,
}

/// How the receiver of a link settles.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum ReceiverSettles {
    First,
    Second,
}

pub(crate) struct Attach<'b> {
    pub(crate) name: &'b str,
    pub(crate) handle: u32,
    /// The hub's.
    pub(crate) role: Role,
    pub(crate) sender_settles: SenderSettles,
    pub(crate) receiver_settles: ReceiverSettles,
    /// Without one, the hub refuses a receiver. A `detach` with the reason follows.
    pub(crate) source: Option<Source<'b>>,
    /// Without one, the hub refuses a sender.
    pub(crate) target: Option<Target<'b>>,
    /// A sender says so: the count of deliveries with which it begins.
    pub(crate) initial_delivery_count: Option<u32>,
    /// `None` or 0 if there is no limit.
    pub(crate) max_message_size: Option<u64>,
}

pub(crate) struct Source<'b> {
    pub(crate) address: Option<&'b str>,
    /// The expression of the filter that Spruit asks for, if the hub confirms one of that kind.
    pub(crate) selector: Option<&'b str>,
    /// Whether the hub names another filter beside it.
    pub(crate) has_other_filters: bool,
}

pub(crate) struct Target<'b> {
    pub(crate) address: Option<&'b str>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct Flow {
    /// The number of the next `transfer` that the hub expects. `None` if it hasn't seen our `begin`.
    pub(crate) next_incoming_id: Option<u32>,
    pub(crate) incoming_window: u32,
    pub(crate) next_outgoing_id: u32,
    pub(crate) outgoing_window: u32,
    /// `None` if it is about the session alone.
    pub(crate) link: Option<LinkFlow>,
    /// The hub wants a `flow` from us at once.
    pub(crate) echo: bool,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct LinkFlow {
    pub(crate) handle: u32,
    /// `None` if the hub, as a receiver, hasn't seen our `attach`.
    pub(crate) delivery_count: Option<u32>,
    /// `None` stands for 0.
    pub(crate) credit: Option<u32>,
    /// A sender has to use its credit up at once, or give it back.
    pub(crate) drain: bool,
}

pub(crate) struct Transfer<'b> {
    pub(crate) handle: u32,
    /// Every first piece of a message has it. A later one can leave it out, like the two below it.
    pub(crate) delivery_id: Option<u32>,
    pub(crate) delivery_tag: Option<&'b [u8]>,
    pub(crate) message_format: Option<u32>,
    /// `None` if this piece doesn't say so. Then it is as the pieces before it have it, or else `false`.
    pub(crate) settled: Option<bool>,
    /// Another piece of the message follows.
    pub(crate) more: bool,
    /// It continues a delivery of another link.
    pub(crate) resume: bool,
    /// The message is taken back.
    pub(crate) is_aborted: bool,
    /// The piece itself.
    pub(crate) payload: &'b [u8],
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct Disposition {
    /// The hub's.
    pub(crate) role: Role,
    pub(crate) first: u32,
    pub(crate) last: u32,
    pub(crate) is_settled: bool,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct Detach {
    pub(crate) handle: u32,
    /// The link is gone for good, and not only for now.
    pub(crate) is_closed: bool,
    pub(crate) condition: Option<Condition>,
}

impl<'b> Command<'b> {
    /// Reads the contents of a frame, which must not be empty.
    pub(crate) fn read(contents: &'b [u8]) -> Result<Self, MessageError> {
        let mut cursor = Cursor::new(contents, 0);
        let (found, mut fields) = described_list(&mut cursor)?;
        let command = match found {
            code::OPEN => Self::Open(open(&mut fields)?),
            code::BEGIN => Self::Begin(begin(&mut fields)?),
            code::ATTACH => Self::Attach(attach(&mut fields)?),
            code::FLOW => Self::Flow(flow(&mut fields)?),
            code::TRANSFER => {
                let payload = contents.get(cursor.position()..).unwrap_or_default();
                let transfer = transfer(&mut fields, payload)?;
                fields.end()?;
                return Ok(Self::Transfer(transfer));
            }
            code::DISPOSITION => Self::Disposition(disposition(&mut fields)?),
            code::DETACH => Self::Detach(detach(&mut fields)?),
            code::END => Self::End(error(&mut fields)?),
            code::CLOSE => Self::Close(error(&mut fields)?),
            _ => return Err(MessageFault::UnknownCommand.at(0)),
        };
        fields.end()?;
        nothing_behind(&cursor)?;
        Ok(command)
    }
}

impl Login {
    /// Reads the contents of a frame of the login.
    pub(crate) fn read(contents: &[u8]) -> Result<Self, MessageError> {
        let mut cursor = Cursor::new(contents, 0);
        let (found, mut fields) = described_list(&mut cursor)?;
        let step = match found {
            code::SASL_MECHANISMS => {
                let (mut mssbcbs, mut anonymous) = (false, false);
                fields.symbols(|way| {
                    mssbcbs |= way == super::write::MSSBCBS;
                    anonymous |= way == super::write::ANONYMOUS;
                })?;
                Self::Ways { mssbcbs, anonymous }
            }
            code::SASL_OUTCOME => {
                let code = fields.ubyte()?;
                let code = code.ok_or_else(|| fields.missing())?;
                if code > LAST_OUTCOME {
                    return Err(MessageFault::InvalidValue.at(0));
                }
                Self::Outcome(code)
            }
            _ => return Err(MessageFault::UnknownCommand.at(0)),
        };
        fields.end()?;
        nothing_behind(&cursor)?;
        Ok(step)
    }
}

/// Only a `transfer` has bytes behind it.
fn nothing_behind(cursor: &Cursor<'_>) -> Result<(), MessageError> {
    if cursor.at_end() {
        Ok(())
    } else {
        Err(MessageFault::BytesLeftOver.at(cursor.position()))
    }
}

fn open(fields: &mut Fields<'_>) -> Result<Open, MessageError> {
    // The name of the container has to be there, and nobody needs it.
    if fields.string()?.is_none() {
        return Err(fields.missing());
    }
    // The host.
    fields.skip(1)?;
    let max_frame_size = fields.uint()?.unwrap_or(u32::MAX);
    let channel_max = fields.ushort()?.unwrap_or(u16::MAX);
    let idle_time_out = fields.uint()?;
    // Two lists of languages, and two of abilities.
    fields.skip(4)?;
    let mut has_failed = false;
    if let Some(properties) = fields.map()? {
        let mut entries = Items::new(properties);
        while let Some((key, value)) = entries.next_entry()? {
            has_failed |= key == Value::Symbol(FAILED) && value == Value::Boolean(true);
        }
    }
    Ok(Open {
        max_frame_size,
        channel_max,
        idle_time_out,
        has_failed,
    })
}

fn begin(fields: &mut Fields<'_>) -> Result<Begin, MessageError> {
    Ok(Begin {
        remote_channel: fields.ushort()?,
        next_outgoing_id: needed_uint(fields)?,
        incoming_window: needed_uint(fields)?,
        outgoing_window: needed_uint(fields)?,
        handle_max: fields.uint()?.unwrap_or(u32::MAX),
    })
}

fn attach<'b>(fields: &mut Fields<'b>) -> Result<Attach<'b>, MessageError> {
    let name = fields.string()?;
    let name = name.ok_or_else(|| fields.missing())?;
    let handle = needed_uint(fields)?;
    let role = needed_role(fields)?;
    let sender_settles = match fields.ubyte()? {
        Some(0) => SenderSettles::Never,
        Some(1) => SenderSettles::Always,
        None | Some(2) => SenderSettles::AsItLikes,
        Some(_) => return Err(MessageFault::InvalidValue.at(0)),
    };
    let receiver_settles = match fields.ubyte()? {
        None | Some(0) => ReceiverSettles::First,
        Some(1) => ReceiverSettles::Second,
        Some(_) => return Err(MessageFault::InvalidValue.at(0)),
    };
    let source = fields.list(code::SOURCE)?.map(source).transpose()?;
    let target = fields.list(code::TARGET)?.map(target).transpose()?;
    // What is not settled, and whether that list is whole.
    fields.skip(2)?;
    Ok(Attach {
        name,
        handle,
        role,
        sender_settles,
        receiver_settles,
        source,
        target,
        initial_delivery_count: fields.uint()?,
        max_message_size: fields.ulong()?,
    })
}

fn source(mut fields: Fields<'_>) -> Result<Source<'_>, MessageError> {
    let address = fields.string()?;
    // How long it lives, whether it was made for this link, and how messages are shared out.
    fields.skip(6)?;
    let mut source = Source {
        address,
        selector: None,
        has_other_filters: false,
    };
    if let Some(filters) = fields.map()? {
        read_filters(filters, &mut source)?;
    }
    fields.end()?;
    Ok(source)
}

fn target(mut fields: Fields<'_>) -> Result<Target<'_>, MessageError> {
    let address = fields.string()?;
    fields.end()?;
    Ok(Target { address })
}

/// Goes through the hub's map of filters. An entry that is null is none.
fn read_filters<'b>(filters: Compound<'b>, source: &mut Source<'b>) -> Result<(), MessageError> {
    let mut cursor = Cursor::new(filters.bytes, filters.position);
    let mut left = filters.count;
    while let Some(rest) = left.checked_sub(2) {
        left = rest;
        let name = cursor.read()?;
        let mut inside = cursor.clone();
        if cursor.read()? == Value::Null {
            continue;
        }
        let is_ours = name == Value::Symbol(SELECTOR_NAME)
            && source.selector.is_none()
            && inside.take_descriptor()
            && code_of(inside.read()?) == Some(code::SELECTOR);
        let expression = is_ours.then(|| inside.read()).transpose()?;
        if let Some(Value::String(expression)) = expression {
            source.selector = Some(expression);
        } else {
            source.has_other_filters = true;
        }
    }
    nothing_behind(&cursor)
}

fn flow(fields: &mut Fields<'_>) -> Result<Flow, MessageError> {
    let next_incoming_id = fields.uint()?;
    let incoming_window = needed_uint(fields)?;
    let next_outgoing_id = needed_uint(fields)?;
    let outgoing_window = needed_uint(fields)?;
    let handle = fields.uint()?;
    let delivery_count = fields.uint()?;
    let credit = fields.uint()?;
    // How many messages wait at the hub.
    fields.skip(1)?;
    let drain = fields.boolean()?.unwrap_or_default();
    Ok(Flow {
        next_incoming_id,
        incoming_window,
        next_outgoing_id,
        outgoing_window,
        link: handle.map(|handle| LinkFlow {
            handle,
            delivery_count,
            credit,
            drain,
        }),
        echo: fields.boolean()?.unwrap_or_default(),
    })
}

fn transfer<'b>(fields: &mut Fields<'b>, payload: &'b [u8]) -> Result<Transfer<'b>, MessageError> {
    let handle = needed_uint(fields)?;
    let delivery_id = fields.uint()?;
    let delivery_tag = fields.binary()?;
    if delivery_tag.is_some_and(|tag| tag.len() > LONGEST_TAG) {
        return Err(MessageFault::InvalidValue.at(0));
    }
    let message_format = fields.uint()?;
    let settled = fields.boolean()?;
    let more = fields.boolean()?.unwrap_or_default();
    // How the receiver settles this one, and its state at the hub.
    fields.skip(2)?;
    Ok(Transfer {
        handle,
        delivery_id,
        delivery_tag,
        message_format,
        settled,
        more,
        resume: fields.boolean()?.unwrap_or_default(),
        is_aborted: fields.boolean()?.unwrap_or_default(),
        payload,
    })
}

fn disposition(fields: &mut Fields<'_>) -> Result<Disposition, MessageError> {
    let role = needed_role(fields)?;
    let first = needed_uint(fields)?;
    Ok(Disposition {
        role,
        first,
        last: fields.uint()?.unwrap_or(first),
        is_settled: fields.boolean()?.unwrap_or_default(),
    })
}

fn detach(fields: &mut Fields<'_>) -> Result<Detach, MessageError> {
    Ok(Detach {
        handle: needed_uint(fields)?,
        is_closed: fields.boolean()?.unwrap_or_default(),
        condition: error(fields)?,
    })
}

/// The condition of the error that the next field is. The hub's text beside it is passed over.
fn error(fields: &mut Fields<'_>) -> Result<Option<Condition>, MessageError> {
    let Some(mut error) = fields.list(code::ERROR)? else {
        return Ok(None);
    };
    let name = error.symbol()?.ok_or_else(|| error.missing())?;
    error.end()?;
    Ok(Some(Condition::named(name)))
}

fn needed_uint(fields: &mut Fields<'_>) -> Result<u32, MessageError> {
    let number = fields.uint()?;
    number.ok_or_else(|| fields.missing())
}

fn needed_role(fields: &mut Fields<'_>) -> Result<Role, MessageError> {
    let is_receiver = fields.boolean()?;
    is_receiver.map(Role::of).ok_or_else(|| fields.missing())
}
