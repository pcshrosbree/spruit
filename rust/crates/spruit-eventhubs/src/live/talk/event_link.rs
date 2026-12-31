//! The receiver of one partition: its session, its one link, and the messages that come over it.
//!
//! The hub sends a message only for credit of ours. We ask it to settle each as it sends it. The first time that this receiver met a real hub, the hub said
//! that it does so although it was asked for the other mode. A message that comes unsettled is as good, and we accept it once it is whole. Neither says anything of a loss,
//! since a hub keeps its events by age and not until somebody has accepted them. What can show one is a hole in the numbers of the messages or of the events,
//! and a count of the hub's that is ahead of ours.
//!
//! Whatever ends this link, or its session, ends the whole connection, since nothing else is wanted of it.

use std::collections::VecDeque;
use std::time::Duration;

use tokio::time::Instant;

use super::pieces::Pieces;
use super::session::Session;
use super::written::Written;
use super::{Fault, may_be};
use crate::live::amqp::read::{Attach, Command, Flow, Role, Transfer};
use crate::live::amqp::write::{self, OurAttach, OurLinkFlow};
use crate::live::hub::{
    Condition, EndingKind, MOST_BYTES_OF_A_MESSAGE, Message, NotAsAsked, Place,
};

/// The handle that we give our link.
const HANDLE: u32 = 0;
/// The highest credit with which the counts of both sides can still be told apart.
const MOST_CREDIT: u32 = u32::MAX >> 1;
/// A message that has begun goes on within that time, or the connection counts as broken.
const LONGEST_PAUSE: Duration = Duration::from_secs(120);

/// What the receiver asks the hub for.
#[derive(Clone)]
pub(crate) struct Wanted {
    /// The hub, the consumer group and the partition, as the hub writes them in one name.
    pub(crate) address: String,
    pub(crate) place: Place,
}

/// The hub's side of the link.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Attached {
    /// The hub hasn't taken a token yet, so nothing goes out.
    NotYet,
    /// Our `attach` is due as soon as the session is open.
    New,
    Asked,
    There {
        hubs_handle: u32,
    },
    /// The hub has none for us. A `detach` with the reason follows.
    Refused {
        hubs_handle: u32,
    },
}

/// See the module.
pub(super) struct EventLink {
    session: Session,
    /// Of the link, and of our end of it. Without a meaning.
    name: String,
    address: String,
    place: Place,
    /// The expression that begins at the place.
    selector: String,
    link: Attached,
    /// The hub's own count of its messages. It goes round.
    count: u32,
    /// How many messages have begun here.
    begun: u64,
    /// So many the hub may still send.
    credit: u32,
    flow_is_due: bool,
    pieces: Pieces,
    /// When the last byte of a message came that isn't whole.
    grew_at: Instant,
    /// The first and the last message that wait for our word. Settled ones can stand between them: the hub is through with those, so our word changes nothing there.
    to_accept: Option<(u32, u32)>,
    messages: VecDeque<Message>,
}

impl EventLink {
    pub(super) fn new(channel: u16, prefix: &str, wanted: Wanted, now: Instant) -> Self {
        let selector = match &wanted.place {
            Place::Beginning => "amqp.annotation.x-opt-offset > '-1'".to_owned(),
            Place::AtNumber(number) => {
                format!("amqp.annotation.x-opt-sequence-number >= '{number}'")
            }
            // Its type sees to it that the text ends where it should.
            Place::AtOffset(offset) => {
                format!("amqp.annotation.x-opt-offset >= '{}'", offset.text())
            }
            Place::BehindTime(time) => {
                let milliseconds = time.unix_milliseconds();
                format!("amqp.annotation.x-opt-enqueued-time > '{milliseconds}'")
            }
        };
        Self {
            session: Session::new(channel),
            name: format!("{prefix}-events"),
            address: wanted.address,
            place: wanted.place,
            selector,
            link: Attached::NotYet,
            count: 0,
            begun: 0,
            credit: 0,
            flow_is_due: false,
            pieces: Pieces::new(MOST_BYTES_OF_A_MESSAGE, EndingKind::MessageTooLarge),
            grew_at: now,
            to_accept: None,
            messages: VecDeque::new(),
        }
    }

    pub(super) fn session(&mut self) -> &mut Session {
        &mut self.session
    }

    /// The hub has taken a token.
    pub(super) fn begins(&mut self) {
        if self.link == Attached::NotYet {
            self.link = Attached::New;
        }
    }

    pub(super) fn has_begun(&self) -> bool {
        self.link != Attached::NotYet
    }

    pub(super) fn is_open(&self) -> bool {
        matches!(self.link, Attached::There { .. })
    }

    /// The hub may send until so many messages have come, counted from the first one on. A goal below an earlier one changes nothing.
    pub(super) fn wants(&mut self, goal: u64) {
        let more = u32::try_from(goal.saturating_sub(self.begun)).unwrap_or(u32::MAX);
        let credit = more.min(MOST_CREDIT);
        if credit > self.credit {
            self.credit = credit;
            self.flow_is_due = true;
        }
    }

    /// The next whole message.
    pub(super) fn takes_a_message(&mut self) -> Option<Message> {
        self.messages.pop_front()
    }

    /// When a message that has begun has to have gone on.
    pub(super) fn end_of_the_pause(&self) -> Option<Instant> {
        self.grew_at
            .checked_add(LONGEST_PAUSE)
            .filter(|_| !self.pieces.is_empty())
    }

    /// Whether this is about our link, and not about one that the hub never had.
    pub(super) fn is_link(&self, handle: u32) -> bool {
        matches!(self.link, Attached::There { hubs_handle } | Attached::Refused { hubs_handle } if hubs_handle == handle)
    }

    /// Why the hub has ended the link.
    pub(super) fn fault_of_the_link(&self, condition: Option<Condition>) -> Fault {
        let fault = Fault::ended(condition);
        // The beginning can't be refused, nor can a time. A number can, if it lies behind the last one that the hub has given, and an offset, if it is from
        // before the hub's second region.
        let is_refused = match self.place {
            Place::Beginning | Place::BehindTime(_) => false,
            Place::AtNumber(_) => condition == Some(Condition::ArgumentError),
            Place::AtOffset(_) => matches!(
                condition,
                Some(Condition::ArgumentError | Condition::InvalidOffset)
            ),
        };
        if is_refused && self.begun == 0 {
            return Fault {
                kind: EndingKind::PlaceRefused,
                ..fault
            };
        }
        fault
    }

    /// A command of the hub's for this session, other than its `end`.
    pub(super) fn hears(&mut self, command: &Command<'_>, now: Instant) -> Result<(), Fault> {
        match command {
            Command::Attach(attach) => self.hears_attach(attach),
            Command::Flow(flow) => self.hears_flow(flow),
            Command::Transfer(piece) => self.hears_piece(piece, now),
            Command::Detach(detach) if self.is_link(detach.handle) => {
                Err(self.fault_of_the_link(detach.condition))
            }
            // We wait for no word on a message. If the hub settles one that is still to be accepted, our word on it changes nothing.
            Command::Disposition(_) => Ok(()),
            Command::Detach(_)
            | Command::Open(_)
            | Command::Begin(_)
            | Command::End(_)
            | Command::Close(_) => Err(Fault::BROKEN_ANSWER),
        }
    }

    fn hears_attach(&mut self, attach: &Attach<'_>) -> Result<(), Fault> {
        let is_ours = attach.role == Role::Sender && attach.name == self.name;
        if !is_ours || self.link != Attached::Asked {
            return Err(Fault::BROKEN_ANSWER);
        }
        let hubs_handle = attach.handle;
        // This comes first, so that a refusal keeps its own reason.
        let Some(source) = &attach.source else {
            self.link = Attached::Refused { hubs_handle };
            return Ok(());
        };
        let is_not = |what| Err(Fault::of(EndingKind::AnotherLink(what)));
        // A hub that has left out our place would begin somewhere else without a word, and another filter could hold events back.
        if source.selector != Some(&self.selector) {
            return is_not(NotAsAsked::Place);
        }
        if source.has_other_filters {
            return is_not(NotAsAsked::Filters);
        }
        if !may_be(source.address, &self.address) {
            return is_not(NotAsAsked::Partition);
        }
        let Some(count) = attach.initial_delivery_count else {
            return is_not(NotAsAsked::Count);
        };
        self.count = count;
        self.link = Attached::There { hubs_handle };
        Ok(())
    }

    fn hears_flow(&mut self, flow: &Flow) -> Result<(), Fault> {
        self.session.hears_a_flow(flow);
        let Some(link) = flow.link else {
            return Ok(());
        };
        if !self.is_link(link.handle) {
            return Err(Fault::BROKEN_ANSWER);
        }
        // If the hub is ahead of us, it has sent messages that never came. The count goes round, so more than half of the way round is behind.
        let ahead = link
            .delivery_count
            .map_or(0, |count| count.wrapping_sub(self.count));
        if (1..=MOST_CREDIT).contains(&ahead) {
            return Err(Fault::BROKEN_ANSWER);
        }
        self.flow_is_due |= flow.echo;
        Ok(())
    }

    fn hears_piece(&mut self, piece: &Transfer<'_>, now: Instant) -> Result<(), Fault> {
        self.session.takes_a_frame()?;
        if !matches!(self.link, Attached::There { hubs_handle } if hubs_handle == piece.handle) {
            return Err(Fault::BROKEN_ANSWER);
        }
        let is_first = self.pieces.is_empty();
        if is_first {
            self.credit = self.credit.checked_sub(1).ok_or(Fault::BROKEN_ANSWER)?;
            self.count = self.count.wrapping_add(1);
            self.begun = self.begun.saturating_add(1);
        }
        if is_first || !piece.payload.is_empty() {
            self.grew_at = now;
        }
        let Some(message) = self.pieces.takes(piece, &mut self.session)? else {
            return Ok(());
        };
        if !message.is_settled {
            let first = self.to_accept.map_or(message.number, |(first, _)| first);
            self.to_accept = Some((first, message.number));
        }
        self.messages
            .push_back(Message::of(message.bytes).map_err(Fault::of)?);
        Ok(())
    }

    /// The next frame that is due.
    pub(super) fn next_frame(&mut self, most: usize) -> Result<Option<Written>, Fault> {
        if self.link == Attached::NotYet {
            return Ok(None);
        }
        if let Some((first, last)) = self.to_accept.take() {
            let frame = self
                .session
                .frame(most, |to| write::accept(to, first, last))?;
            return Ok(Some(frame));
        }
        // What this says of the link says it of the session too.
        if self.is_open() && std::mem::take(&mut self.flow_is_due) {
            let link = OurLinkFlow {
                handle: HANDLE,
                delivery_count: self.count,
                credit: self.credit,
                drain: false,
            };
            return self.session.flow(most, Some(link)).map(Some);
        }
        if let Some(frame) = self.session.next_frame(most)? {
            return Ok(Some(frame));
        }
        if self.link != Attached::New || !self.session.is_open() {
            return Ok(None);
        }
        self.link = Attached::Asked;
        let attach = OurAttach {
            name: &self.name,
            handle: HANDLE,
            role: Role::Receiver,
            is_sent_settled: true,
            source: Some(&self.address),
            selector: Some(&self.selector),
            target: Some(&self.name),
            max_message_size: u64::try_from(MOST_BYTES_OF_A_MESSAGE).ok(),
        };
        let frame = self.session.frame(most, |to| attach.write(to));
        // The hub is not to blame if it is the program's own text that is too long.
        let has_an_offset = matches!(self.place, Place::AtOffset(_));
        frame.map(Some).map_err(|fault| {
            if has_an_offset && fault == Fault::BROKEN_ANSWER {
                Fault::of(EndingKind::OffsetTooLong)
            } else {
                fault
            }
        })
    }
}
