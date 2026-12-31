//! What the reader needs of a hub: a receiver for one partition, and its messages.
//!
//! Neither side here tries anything again. Each says what happened, and the reader above decides what follows.
//!
//! To give something up is to drop its future, and to close a receiver is to drop it. Both are over at once: they wait for nobody and
//! start nothing, since a program can drop them where no runtime is running any more.

use std::collections::VecDeque;
use std::fmt;
use std::num::NonZeroUsize;
use std::sync::Arc;

use crate::Timestamp;

/// So many bytes a message may have, with all its sections (decision 0123, point 9).
pub(crate) const MOST_BYTES_OF_A_MESSAGE: usize = 2 << 20;

/// One partition of a hub, as one consumer group sees it.
///
/// It is a trait for two reasons. Tests put a hub in memory in its place. And it is where faults can enter (decision 0118): a layer has
/// another partition inside. It can wait before it passes an opening on, refuse it, or pass it on and lose the reply, which is to drop the
/// receiver that comes back. `a_layer_can_stand_around_a_partition` shows it.
pub(crate) trait HubPartition {
    type Receiver: HubReceiver;

    /// Opens a receiver that begins at `place`. It has asked for no message yet.
    ///
    /// The future has all that it needs, so that a reader can keep it while the program waits for nothing.
    fn open(
        &self,
        place: Place,
    ) -> impl Future<Output = Result<Self::Receiver, Ending>> + Send + 'static;
}

/// An open receiver.
pub(crate) trait HubReceiver: Send {
    /// Puts at least one message behind those in `into`, or gives the ending. It waits for as long as there is neither.
    ///
    /// - The messages come in the hub's order, each once. Those that came before the ending go before it.
    /// - If the future is dropped while it waits, `into` is as it was, and nothing is lost: what has come by then is there for the next call.
    /// - After an ending, each call gives it again.
    /// - The hub may send only while there is [`Room`], and room is made only in this call. So whoever doesn't call holds the hub back.
    /// - What is in `into` doesn't count for that room. So work it off before the next call, or it grows with each.
    ///
    /// Holes in the numbers are not its matter.
    fn receive(
        &mut self,
        into: &mut VecDeque<Message>,
    ) -> impl Future<Output = Result<(), Ending>> + Send;
}

/// Where a receiver begins.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) enum Place {
    /// With the oldest event that the hub holds.
    Beginning,
    /// With the first event that has this sequence number or a greater one. The hub refuses one that is greater than the last that it has given.
    AtNumber(i64),
    /// With the event that has this offset. If the hub no longer holds it, with the next one that it holds, or it refuses the place.
    #[cfg_attr(
        all(test, not(feature = "storage")),
        expect(dead_code, reason = "a read of the hub alone starts at one")
    )]
    AtOffset(HubOffset),
    /// With the first event that has a later enqueued time. The hub can leave out one of exactly this time, so none of those is part of the place.
    #[cfg_attr(
        all(test, not(feature = "storage")),
        expect(
            dead_code,
            reason = "a start at a time asks the hub a question, and only this feature has one"
        )
    )]
    BehindTime(Timestamp),
}

/// An offset that may go to the hub. There it stands as text in the expression of a filter, so no other text can be made into one.
#[derive(Clone, PartialEq, Eq)]
pub(crate) struct HubOffset(Arc<str>);

impl HubOffset {
    /// `None` for a text that can't be an offset of an event, or that would mean something else in the filter: an apostrophe ends the text there, and the hub
    /// takes a word that begins with `@` for its newest event.
    #[cfg_attr(
        all(test, not(feature = "storage")),
        expect(dead_code, reason = "a read of the hub alone starts at one")
    )]
    pub(crate) fn of(text: &str) -> Option<Self> {
        let is_sound = !text.is_empty()
            && !text.starts_with('@')
            && !text.contains(|sign: char| sign == '\'' || sign.is_control());
        is_sound.then(|| Self(text.into()))
    }

    pub(crate) fn text(&self) -> &str {
        &self.0
    }
}

/// Without the text: the program can give any.
impl fmt::Debug for HubOffset {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "HubOffset({} bytes)", self.0.len())
    }
}

/// How much may wait in a receiver. What the hub has been allowed to send counts as well, since it can come at any time.
#[derive(Debug, Clone, Copy)]
pub(crate) struct Room {
    pub(crate) messages: NonZeroUsize,
    pub(crate) bytes: usize,
}

impl Room {
    /// So many messages may wait. Nobody knows how large a message is before it comes, so each counts as the largest one. There is always
    /// room for one, or the read would stand still.
    pub(crate) fn most_messages(self) -> usize {
        (self.bytes / MOST_BYTES_OF_A_MESSAGE)
            .min(self.messages.get())
            .max(1)
    }
}

/// A whole message as the hub sent it, all its sections one after another.
#[derive(Clone, PartialEq, Eq)]
pub(crate) struct Message(Vec<u8>);

impl Message {
    /// # Errors
    ///
    /// [`EndingKind::MessageTooLarge`] ends the receiver: there is no gap item for such a message (decision 0123, point 10).
    pub(crate) fn of(bytes: Vec<u8>) -> Result<Self, EndingKind> {
        if bytes.len() > MOST_BYTES_OF_A_MESSAGE {
            return Err(EndingKind::MessageTooLarge);
        }
        Ok(Self(bytes))
    }

    pub(crate) fn bytes(&self) -> &[u8] {
        &self.0
    }
}

/// Without the bytes: they are the program's data.
impl fmt::Debug for Message {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "Message({} bytes)", self.0.len())
    }
}

/// Why a receiver gives no more messages, or why none opened. It has no text of the hub's, nor of a library's.
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
#[error("{kind}, {step}{}", .condition.map(|name| format!(" ({name})")).unwrap_or_default())]
pub(crate) struct Ending {
    pub(crate) kind: EndingKind,
    /// How far it had got.
    pub(crate) step: Step,
    /// What the hub named as the reason, if it named one.
    pub(crate) condition: Option<Condition>,
    /// `None` if it never came to a connection.
    pub(crate) connection: Option<ConnectionNumber>,
}

/// Spruit's own number of a connection to a hub. None is used twice in a process.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct ConnectionNumber(pub(crate) u64);

#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
pub(crate) enum EndingKind {
    #[error("another reader has taken over the partition")]
    TakenOver,
    #[error("the hub refused the right to read")]
    RightRefused,
    #[error("the hub refused the token")]
    TokenRefused,
    #[error("the credential gave no token")]
    NoToken,
    #[error("the token ran out")]
    TokenRanOut,
    #[error("the hub refused the place at which the read was to begin")]
    PlaceRefused,
    /// The hub names how large a frame may be. Nothing has gone out to it at the offset.
    #[error("the offset at which the read was to begin did not fit into a request to the hub")]
    OffsetTooLong,
    /// The hub, the partition or the group. At [`Step::FindingTheName`], the name of the host.
    #[error("there is nothing under this name")]
    NotFound,
    #[error("too many readers have the partition open")]
    TooManyReaders,
    #[error("the hub is too busy")]
    TooBusy,
    /// The step says whether it couldn't be made or broke.
    #[error("the connection to the hub failed")]
    ConnectionFailed,
    #[error("memory ran out on the connection to the hub")]
    OutOfMemory,
    #[error("the hub closed the receiver without a reason")]
    ClosedWithoutReason,
    #[error("an answer of the hub broke the protocol or one of Spruit's limits")]
    BrokenAnswer,
    /// No message has come from it.
    #[error("the hub opened another receiver than Spruit had asked for: {0}")]
    AnotherLink(NotAsAsked),
    #[error(
        "a message was larger than {MOST_BYTES_OF_A_MESSAGE} bytes, the most that Spruit takes"
    )]
    MessageTooLarge,
    #[error("the hub ended the receiver")]
    Other,
    #[error("the time for an opening was over")]
    OpeningTookTooLong,
    #[error("there is no Tokio runtime here")]
    NoRuntime,
    /// It is no fault of the hub's, nor of the network's.
    #[error("a mistake of Spruit's own ended the receiver")]
    SpruitIsAtFault,
}

/// What is different at a receiver that the hub has opened. Without the check, events could be missing and nothing would show it.
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
pub(crate) enum NotAsAsked {
    #[error("it did not confirm the place at which the read was to begin")]
    Place,
    #[error("it named another filter too")]
    Filters,
    #[error("it named another partition")]
    Partition,
    #[error("it did not say where its count of the messages begins")]
    Count,
}

/// The steps on the way to a message, in their order.
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
pub(crate) enum Step {
    #[error("while Spruit looked up the name of the host")]
    FindingTheName,
    #[error("while Spruit connected over TCP")]
    Connecting,
    #[error("while Spruit set up TLS")]
    SecuringTheConnection,
    #[error("while Spruit signed in")]
    SigningIn,
    #[error("while Spruit opened the receiver")]
    OpeningTheReceiver,
    #[error("while the receiver was open")]
    Receiving,
}

/// The conditions of a hub that Spruit knows by name.
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
pub(crate) enum Condition {
    #[error("amqp:link:stolen")]
    LinkStolen,
    #[error("amqp:unauthorized-access")]
    UnauthorizedAccess,
    #[error("amqp:not-found")]
    NotFound,
    #[error("amqp:resource-limit-exceeded")]
    ResourceLimitExceeded,
    #[error("amqp:connection:forced")]
    ConnectionForced,
    #[error("amqp:link:detach-forced")]
    DetachForced,
    #[error("amqp:link:message-size-exceeded")]
    MessageSizeExceeded,
    #[error("amqp:internal-error")]
    InternalError,
    #[error("com.microsoft:server-busy")]
    ServerBusy,
    #[error("com.microsoft:timeout")]
    Timeout,
    #[error("com.microsoft:argument-error")]
    ArgumentError,
    #[error("com.microsoft:georeplication:invalid-offset")]
    InvalidOffset,
    #[error("com.microsoft:entity-updated")]
    EntityUpdated,
    /// Its text is dropped: anything can stand in it.
    #[error("a condition that Spruit doesn't know")]
    Unknown,
}

impl Condition {
    /// The condition with this name.
    pub(crate) fn named(name: &str) -> Self {
        match name {
            "amqp:link:stolen" => Self::LinkStolen,
            "amqp:unauthorized-access" => Self::UnauthorizedAccess,
            "amqp:not-found" => Self::NotFound,
            "amqp:resource-limit-exceeded" => Self::ResourceLimitExceeded,
            "amqp:connection:forced" => Self::ConnectionForced,
            "amqp:link:detach-forced" => Self::DetachForced,
            "amqp:link:message-size-exceeded" => Self::MessageSizeExceeded,
            "amqp:internal-error" => Self::InternalError,
            "com.microsoft:server-busy" => Self::ServerBusy,
            "com.microsoft:timeout" => Self::Timeout,
            "com.microsoft:argument-error" => Self::ArgumentError,
            "com.microsoft:georeplication:invalid-offset" => Self::InvalidOffset,
            "com.microsoft:entity-updated" => Self::EntityUpdated,
            _ => Self::Unknown,
        }
    }
}
