//! A hub in memory that speaks AMQP over a stream of bytes. What it holds and what happens to it is the matter of a [`StandIn`]. This only puts
//! that into frames, by hand, and answers what a receiver asks.
//!
//! It is as strict as a hub may be: a row of frames that no hub would take fails the test.

use std::collections::VecDeque;
use std::fmt::Write as _;
use std::pin::Pin;
use std::sync::{Arc, Mutex, MutexGuard, PoisonError};
use std::time::Duration;

use azure_core::credentials::{AccessToken, TokenCredential, TokenRequestOptions};
use azure_core::time::OffsetDateTime;
use tokio::io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt, DuplexStream, duplex};
use tokio::task::yield_now;
use tokio::time::{Instant, MissedTickBehavior, interval};

use super::bytes::{NULL, TRUE, binary, map, string, symbol};
use super::frames::{
    answer, boolean, command, described, error, frame, int, open, outcome, uint, ushort, ways,
};
use super::stand_in::{StandIn, StandInReceiver};
use crate::Timestamp;
use crate::live::amqp::frame::{AMQP_HEADER, FrameKind, SASL_HEADER, first_frame};
use crate::live::amqp::read::{Attach, Command, Flow, Role, Transfer};
use crate::live::hub::HubOffset;
use crate::live::hub::{
    Condition, ConnectionNumber, Ending, EndingKind, HubPartition, HubReceiver,
    MOST_BYTES_OF_A_MESSAGE, Message, Place, Room, Step,
};
use crate::live::hub_names::HubNames;
use crate::live::hub_question::{HubQuestion, NoRange};
use crate::live::hub_receiver::{Dial, RealPartition};
use crate::live::hub_tokens::HubTokens;
use crate::live::items::Items;
use crate::live::progress::Progress;
use crate::live::sections::{Body, Sections};
use crate::live::talk::LARGEST_FRAME;
use crate::live::value::Value;
use crate::question::PartitionRange;

/// The hub ends a connection on which it hears nothing for so long. Its `open` says so.
const ITS_PATIENCE: Duration = Duration::from_secs(120);
/// The names that every test here uses.
pub(crate) const NAMESPACE: &str = "contoso.example";
const ADDRESS: &str = "readings/ConsumerGroups/$Default/Partitions/3";
/// The hub's own numbers for its links. A receiver of ours allows none above 1. Each is another one than ours.
const QUESTIONS: u32 = 1;
const ANSWERS: u32 = 0;
const EVENTS: u32 = 1;

/// See the module. A clone is the same hub.
#[derive(Clone)]
pub(crate) struct SpeakingHub {
    pub(crate) stand_in: StandIn,
    manner: Arc<Mutex<Manner>>,
    seen: Arc<Mutex<Seen>>,
}

/// How it behaves. A test can change it at any time.
#[derive(Debug, Clone)]
pub(crate) struct Manner {
    /// So many bytes are on their way at most, for each side.
    pub(crate) on_the_way: usize,
    /// So many bytes of a message each frame has.
    pub(crate) piece: usize,
    /// The status with which it answers each token in turn. The last one stays. 0 is no answer at all.
    pub(crate) statuses: VecDeque<i32>,
    pub(crate) answers_a_close: bool,
    /// It reads nothing any more, and goes on sending.
    pub(crate) is_deaf: bool,
    /// This comes right behind its next answer to a token, in the same bytes.
    pub(crate) behind_an_answer: Vec<u8>,
    /// This comes right behind the next piece of a message, in the same bytes.
    pub(crate) behind_a_message: Vec<u8>,
    /// This comes right behind the opening of the receiver, in the same bytes.
    pub(crate) behind_the_opening: Vec<u8>,
    /// It gives no sign of life any more.
    pub(crate) is_silent: bool,
    /// It has no link for tokens, for want of a right.
    pub(crate) refuses_token_links: bool,
    /// It ends the session for tokens right behind each answer, so the next token needs new links.
    pub(crate) ends_token_sessions: bool,
    /// It settles each event as it sends it, whatever a receiver asks for. If not, it waits for our word on each, whatever is asked for.
    pub(crate) settles_events: bool,
}

/// What it has seen.
#[derive(Debug, Default)]
pub(crate) struct Seen {
    pub(crate) connections: u64,
    /// So many are still there.
    pub(crate) are_there: usize,
    /// Each token, as the text that came, with when it says that it runs out, in seconds since 1970.
    pub(crate) tokens: Vec<(String, i64)>,
    pub(crate) containers: Vec<String>,
    /// So many receivers have said goodbye.
    pub(crate) closes: usize,
    /// So many messages were accepted.
    pub(crate) accepted: u32,
    /// So many messages it was allowed to send altogether, on the last link, by each `flow`.
    pub(crate) allowed: Vec<u32>,
    pub(crate) signs_of_life: usize,
}

impl SpeakingHub {
    pub(crate) fn new(stand_in: StandIn) -> Self {
        Self {
            stand_in,
            manner: Arc::new(Mutex::new(Manner {
                on_the_way: 1 << 16,
                piece: 1_000,
                statuses: VecDeque::from([200]),
                answers_a_close: true,
                is_deaf: false,
                behind_an_answer: Vec::new(),
                behind_a_message: Vec::new(),
                behind_the_opening: Vec::new(),
                is_silent: false,
                refuses_token_links: false,
                ends_token_sessions: false,
                settles_events: true,
            })),
            seen: Arc::default(),
        }
    }

    pub(crate) fn manner(&self) -> MutexGuard<'_, Manner> {
        self.manner.lock().unwrap_or_else(PoisonError::into_inner)
    }

    pub(crate) fn seen(&self) -> MutexGuard<'_, Seen> {
        self.seen.lock().unwrap_or_else(PoisonError::into_inner)
    }

    /// The hub's side of a connection, until its end.
    pub(crate) fn talks_over<B>(&self, bytes: B) -> impl Future<Output = ()> + Send + use<B>
    where
        B: AsyncRead + AsyncWrite + Unpin + Send + 'static,
    {
        {
            let mut seen = self.seen();
            seen.connections += 1;
            seen.are_there += 1;
        }
        Conversation::new(self.clone(), bytes).goes_on()
    }

    /// A partition of this hub, with a receiver that has room for so many messages.
    pub(crate) fn partition(&self, tokens: HubTokens, room: Room) -> RealPartition<Self> {
        let names = HubNames::of(NAMESPACE, None, "readings", "$Default", "3").unwrap();
        RealPartition::new(self.clone(), names, tokens, room)
    }
}

impl Dial for SpeakingHub {
    type Bytes = DuplexStream;

    async fn dial(&self, progress: &Progress) -> Result<DuplexStream, Ending> {
        let (ours, theirs) = duplex(self.manner().on_the_way);
        let talks = self.talks_over(theirs);
        let number = self.seen().connections;
        progress.is_at(Step::Connecting);
        progress.has_connected(ConnectionNumber(number));
        tokio::spawn(talks);
        Ok(ours)
    }
}

/// One side of a stream that reads whole frames and headers.
pub(crate) struct Peer<B> {
    bytes: B,
    came: Vec<u8>,
}

impl<B: AsyncRead + AsyncWrite + Unpin> Peer<B> {
    pub(crate) fn new(bytes: B) -> Self {
        Self {
            bytes,
            came: Vec::new(),
        }
    }

    /// The next header or frame, or `None` at the end. If this is dropped, nothing is lost.
    pub(crate) async fn next(&mut self) -> Option<Vec<u8>> {
        loop {
            let is_header = self.came.starts_with(b"AMQP") && self.came.len() >= 8;
            let length = if is_header {
                Some(8)
            } else if self.came.starts_with(b"A") {
                None
            } else {
                first_frame(&self.came, LARGEST_FRAME)
                    .unwrap_or_else(|_| panic!("no frame"))
                    .map(|(_, length)| length)
            };
            if let Some(length) = length {
                let rest = self.came[length..].to_vec();
                self.came.truncate(length);
                return Some(std::mem::replace(&mut self.came, rest));
            }
            let mut more = [0; 4_096];
            let count = self.bytes.read(&mut more).await.unwrap_or(0);
            if count == 0 {
                return None;
            }
            self.came.extend_from_slice(&more[..count]);
        }
    }

    /// Whether the other side is there still.
    pub(crate) async fn says(&mut self, bytes: &[u8]) -> bool {
        self.bytes.write_all(bytes).await.is_ok() && self.bytes.flush().await.is_ok()
    }
}

/// A session of the receiver's, with the hub's own channel and numbers.
struct Session {
    channel: u16,
    /// The number of the hub's next frame, and of its next message.
    next: u32,
    next_message: u32,
    /// The number that the next frame of the receiver's has.
    next_of_the_other: u32,
    /// The hub may send frames with the numbers before this one.
    may_go_to: u32,
    /// The hub has said its `end`.
    has_ended: bool,
}

type Opening = Pin<Box<dyn Future<Output = Result<StandInReceiver, Ending>> + Send>>;

/// The link for the events.
struct Link {
    opening: Option<Opening>,
    receiver: Option<StandInReceiver>,
    name: String,
    selector: String,
    /// So many messages have gone out, and may go out, since the link began. The hub's count begins just before it goes round.
    sent: u32,
    allowed: u32,
}

const FIRST_COUNT: u32 = u32::MAX;

/// The hub's side of one connection.
struct Conversation<B> {
    hub: SpeakingHub,
    peer: Peer<B>,
    tokens: Option<Session>,
    events: Option<Session>,
    link: Option<Link>,
    /// The frames of a message that are still to go.
    to_go: VecDeque<Vec<u8>>,
    answers: u32,
    heard_at: Instant,
    /// It has said its `open`. From then on, it gives signs of life.
    is_open: bool,
}

/// Whether the conversation goes on.
type GoesOn = bool;

impl<B> Drop for Conversation<B> {
    fn drop(&mut self) {
        self.hub.seen().are_there -= 1;
    }
}

/// What happens next.
enum Next {
    Heard(Option<Vec<u8>>),
    Opened(Result<StandInReceiver, Ending>),
    Got(Result<(), Ending>),
    HasRoom,
    TimeForASign,
}

impl<B: AsyncRead + AsyncWrite + Unpin + Send> Conversation<B> {
    fn new(hub: SpeakingHub, bytes: B) -> Self {
        Self {
            hub,
            peer: Peer::new(bytes),
            tokens: None,
            events: None,
            link: None,
            to_go: VecDeque::new(),
            answers: 0,
            heard_at: Instant::now(),
            is_open: false,
        }
    }

    async fn goes_on(mut self) {
        let mut signs = interval(Duration::from_secs(30));
        signs.set_missed_tick_behavior(MissedTickBehavior::Skip);
        let mut messages = VecDeque::new();
        let mut goes_on = true;
        while goes_on {
            let has_room = self
                .events
                .as_ref()
                .is_some_and(|session| session.next != session.may_go_to);
            let link = self.link.as_mut();
            let (opening, receiver) = link.map_or((None, None), |link| {
                let has_credit = link.sent != link.allowed;
                (
                    link.opening.as_mut(),
                    link.receiver.as_mut().filter(|_| has_credit),
                )
            });
            let is_sending = !self.to_go.is_empty();
            let Manner {
                is_deaf, is_silent, ..
            } = self.hub.manner().clone();
            let next = tokio::select! {
                biased;
                frame = self.peer.next(), if !is_deaf => Next::Heard(frame),
                () = std::future::ready(()), if is_sending && has_room => Next::HasRoom,
                opened = async { opening.unwrap().await }, if opening.is_some() => Next::Opened(opened),
                got = async { receiver.unwrap().receive(&mut messages).await }, if receiver.is_some() && !is_sending => Next::Got(got),
                _ = signs.tick(), if !is_silent => Next::TimeForASign,
            };
            goes_on = match next {
                Next::Heard(None) => false,
                Next::Heard(Some(bytes)) => {
                    self.heard_at = Instant::now();
                    self.hears(&bytes).await
                }
                Next::HasRoom => {
                    let bytes = self.to_go.pop_front().unwrap();
                    let session = self.events.as_mut().unwrap();
                    session.next = session.next.wrapping_add(1);
                    let behind = std::mem::take(&mut self.hub.manner().behind_a_message);
                    self.peer.says(&[bytes, behind].concat()).await
                }
                Next::Opened(opened) => self.has_opened(opened).await,
                Next::Got(Ok(())) => {
                    let message: Message = messages.pop_front().unwrap();
                    assert!(messages.is_empty(), "the hub has asked for one");
                    self.sends(message.bytes());
                    true
                }
                Next::Got(Err(ending)) => self.link_ends(ending).await,
                Next::TimeForASign => {
                    // A receiver has to keep its connection alive, whatever the program does.
                    let is_heard = self.heard_at.elapsed() < ITS_PATIENCE;
                    assert!(is_heard || is_deaf, "it was silent");
                    !self.is_open || self.peer.says(&frame(0, 0, &[])).await
                }
            };
        }
    }

    async fn hears(&mut self, bytes: &[u8]) -> GoesOn {
        if bytes == SASL_HEADER {
            let answer = [SASL_HEADER.to_vec(), ways(&["EXTERNAL", "MSSBCBS"])].concat();
            return self.peer.says(&answer).await;
        }
        if bytes == AMQP_HEADER {
            return self.peer.says(&AMQP_HEADER).await;
        }
        let (heard, _) = first_frame(bytes, LARGEST_FRAME)
            .ok()
            .flatten()
            .expect("no frame");
        if heard.kind == FrameKind::Sasl {
            return self.peer.says(&outcome(0)).await;
        }
        if heard.contents.is_empty() {
            self.hub.seen().signs_of_life += 1;
            return true;
        }
        let channel = heard.channel;
        let command = Command::read(heard.contents).unwrap_or_else(|_| panic!("no command"));
        self.hears_a_command(channel, &command, heard.contents)
            .await
    }

    async fn hears_a_command(
        &mut self,
        channel: u16,
        heard: &Command<'_>,
        contents: &[u8],
    ) -> GoesOn {
        match heard {
            Command::Open(_) => {
                let name = container_of(contents);
                self.hub.seen().containers.push(name);
                self.is_open = true;
                self.peer.says(&open()).await
            }
            Command::Begin(begin) => {
                let session = Session {
                    channel: 1 - channel,
                    next: u32::MAX,
                    next_message: u32::MAX,
                    next_of_the_other: begin.next_outgoing_id,
                    may_go_to: u32::MAX.wrapping_add(begin.incoming_window),
                    has_ended: false,
                };
                let answer = command(
                    session.channel,
                    0x11,
                    &[
                        &ushort(channel),
                        &uint(session.next),
                        &uint(100),
                        &uint(5_000),
                        &uint(255),
                    ],
                );
                *self.session(channel) = Some(session);
                self.peer.says(&answer).await
            }
            Command::Attach(attach) if channel == 0 => self.hears_a_token_link(attach).await,
            Command::Attach(attach) => {
                self.hears_the_link(attach);
                true
            }
            Command::Flow(flow) => {
                self.hears_a_flow(channel, flow);
                true
            }
            Command::Transfer(piece) => {
                assert_eq!(channel, 0);
                self.hears_a_token(piece).await
            }
            Command::Disposition(said) => {
                assert_eq!(channel, 1);
                assert!(said.is_settled && said.role == Role::Receiver);
                self.hub.seen().accepted += said.last.wrapping_sub(said.first) + 1;
                true
            }
            Command::Detach(_) => panic!("a receiver ends its connection as a whole"),
            Command::End(_) => {
                let session = self.session(channel).take().unwrap();
                if session.has_ended {
                    return true;
                }
                self.peer
                    .says(&command(session.channel, 0x17, &[NULL]))
                    .await
            }
            Command::Close(reason) => {
                assert_eq!(*reason, None);
                self.hub.seen().closes += 1;
                // Before the answer, so that nothing is open any more once the other side hears it.
                self.link = None;
                if !self.hub.manner().answers_a_close {
                    std::future::pending::<()>().await;
                }
                self.peer.says(&command(0, 0x18, &[NULL])).await;
                false
            }
        }
    }

    /// Channel 0 of the receiver is for the tokens, and 1 for the events.
    fn session(&mut self, channel: u16) -> &mut Option<Session> {
        match channel {
            0 => &mut self.tokens,
            1 => &mut self.events,
            _ => panic!("a receiver needs two channels"),
        }
    }

    async fn hears_a_token_link(&mut self, attach: &Attach<'_>) -> GoesOn {
        let session = self.tokens.as_mut().unwrap();
        let channel = session.channel;
        if session.has_ended {
            return true;
        }
        if self.hub.manner().refuses_token_links {
            session.has_ended = true;
            let end = command(channel, 0x17, &[&error("amqp:unauthorized-access")]);
            return self.peer.says(&end).await;
        }
        let node = |code| described(code, &[&string("$cbs")]);
        // The receiver of our questions has the role `true`, and the sender of the answers a count.
        let (handle, is_receiver, source, target, count) = match attach.role {
            Role::Sender => (QUESTIONS, true, NULL.to_vec(), node(0x29), NULL.to_vec()),
            Role::Receiver => (ANSWERS, false, node(0x28), NULL.to_vec(), uint(0)),
        };
        let link = command(
            channel,
            0x12,
            &[
                &string(attach.name),
                &uint(handle),
                &boolean(is_receiver),
                NULL,
                NULL,
                &source,
                &target,
                NULL,
                NULL,
                &count,
            ],
        );
        if !self.peer.says(&link).await {
            return false;
        }
        if !is_receiver {
            return true;
        }
        let session = self.tokens.as_ref().unwrap();
        let credit = command(
            channel,
            0x13,
            &[
                &uint(session.next_of_the_other),
                &uint(100),
                &uint(session.next),
                &uint(5_000),
                &uint(handle),
                &uint(0),
                &uint(10),
            ],
        );
        self.peer.says(&credit).await
    }

    async fn hears_a_token(&mut self, piece: &Transfer<'_>) -> GoesOn {
        let sections = Sections::split(piece.payload).unwrap();
        let mut fields = Items::new(sections.properties.unwrap());
        let Some(Value::String(question)) = fields.next().unwrap() else {
            panic!("a question without a name");
        };
        let mut entries = Items::new(sections.application_properties.unwrap());
        let mut runs_out = 0;
        while let Some((key, value)) = entries.next_entry().unwrap() {
            if key == Value::String("name") {
                assert!(value == Value::String("amqp://contoso.example/readings"));
            }
            if let Value::Timestamp(time) = value {
                runs_out = time / 1_000;
            }
        }
        let Body::Encoded(body) = sections.body else {
            panic!("the body is no value");
        };
        // Behind the code of a short text and its length.
        let text = String::from_utf8_lossy(body);
        let token = text.rsplit(|c: char| c.is_control()).next().unwrap();
        self.hub.seen().tokens.push((token.to_owned(), runs_out));
        let status = {
            let statuses = &mut self.hub.manner().statuses;
            let status = statuses.pop_front().unwrap();
            if statuses.is_empty() {
                statuses.push_back(status);
            }
            status
        };
        let session = self.tokens.as_mut().unwrap();
        session.next_of_the_other = session.next_of_the_other.wrapping_add(1);
        if status == 0 {
            return true;
        }
        let (channel, number) = (session.channel, session.next_message);
        session.next_message = number.wrapping_add(1);
        session.next = session.next.wrapping_add(1);
        self.answers += 1;
        let answer = transfer(
            channel,
            ANSWERS,
            number,
            true,
            false,
            &answer(question, &int(status)),
        );
        let mut behind = std::mem::take(&mut self.hub.manner().behind_an_answer);
        if self.hub.manner().ends_token_sessions {
            let session = self.tokens.as_mut().unwrap();
            session.has_ended = true;
            behind.extend(command(session.channel, 0x17, &[NULL]));
        }
        self.peer.says(&[answer, behind].concat()).await
    }

    fn hears_the_link(&mut self, attach: &Attach<'_>) {
        assert_eq!(attach.role, Role::Receiver);
        assert!(!self.hub.seen().tokens.is_empty(), "no token before");
        let source = attach.source.as_ref().unwrap();
        assert_eq!(source.address, Some(ADDRESS));
        let selector = source.selector.unwrap();
        let place = match selector.rsplit_once(' ').unwrap() {
            ("amqp.annotation.x-opt-offset >", "'-1'") => Place::Beginning,
            ("amqp.annotation.x-opt-sequence-number >=", number) => {
                Place::AtNumber(number.trim_matches('\'').parse().unwrap())
            }
            ("amqp.annotation.x-opt-offset >=", offset) => {
                Place::AtOffset(HubOffset::of(offset.trim_matches('\'')).unwrap())
            }
            ("amqp.annotation.x-opt-enqueued-time >", time) => {
                let milliseconds = time.trim_matches('\'').parse().unwrap();
                Place::BehindTime(Timestamp::new(milliseconds))
            }
            other => panic!("{other:?}"),
        };
        assert!(self.link.is_none(), "one link is enough");
        self.link = Some(Link {
            opening: Some(Box::pin(self.hub.stand_in.open(place))),
            receiver: None,
            name: attach.name.to_owned(),
            selector: selector.to_owned(),
            sent: 0,
            allowed: 0,
        });
        self.hub.seen().allowed.clear();
    }

    async fn has_opened(&mut self, opened: Result<StandInReceiver, Ending>) -> GoesOn {
        let channel = self.events.as_ref().unwrap().channel;
        let link = self.link.as_mut().unwrap();
        link.opening = None;
        let kind = symbol("apache.org:selector-filter:string");
        let filter = [&[0x00][..], &kind, &string(&link.selector)].concat();
        let source = described(
            0x28,
            &[
                &string(ADDRESS),
                NULL,
                NULL,
                NULL,
                NULL,
                NULL,
                NULL,
                &map(&[&kind, &filter]),
            ],
        );
        let attach = command(
            channel,
            0x12,
            &[
                &string(&link.name),
                &uint(EVENTS),
                &boolean(false),
                &[0x50, u8::from(self.hub.manner().settles_events)],
                NULL,
                if opened.is_ok() { &source } else { NULL },
                NULL,
                NULL,
                NULL,
                &uint(FIRST_COUNT),
            ],
        );
        let behind = std::mem::take(&mut self.hub.manner().behind_the_opening);
        if !self.peer.says(&[attach, behind].concat()).await {
            return false;
        }
        match opened {
            Ok(receiver) => {
                link.receiver = Some(receiver);
                true
            }
            Err(ending) => self.link_ends(ending).await,
        }
    }

    fn hears_a_flow(&mut self, channel: u16, flow: &Flow) {
        let session = self.session(channel).as_mut().unwrap();
        session.may_go_to = flow
            .next_incoming_id
            .unwrap()
            .wrapping_add(flow.incoming_window);
        let Some(of_the_link) = flow.link.filter(|_| channel == 1) else {
            return;
        };
        let link = self.link.as_mut().unwrap();
        link.allowed = of_the_link
            .delivery_count
            .unwrap()
            .wrapping_sub(FIRST_COUNT)
            .wrapping_add(of_the_link.credit.unwrap());
        self.hub.seen().allowed.push(link.allowed);
    }

    /// Cuts a message into frames. They go as the receiver has room for them.
    fn sends(&mut self, message: &[u8]) {
        let session = self.events.as_mut().unwrap();
        let number = session.next_message;
        session.next_message = number.wrapping_add(1);
        self.link.as_mut().unwrap().sent += 1;
        let (size, is_settled) = {
            let manner = self.hub.manner();
            (manner.piece, manner.settles_events)
        };
        let mut rest = message;
        while !rest.is_empty() {
            let size = size.min(rest.len());
            let (piece, others) = (&rest[..size], &rest[size..]);
            rest = others;
            let more = !rest.is_empty();
            self.to_go.push_back(transfer(
                session.channel,
                EVENTS,
                number,
                is_settled,
                more,
                piece,
            ));
        }
    }

    async fn link_ends(&mut self, ending: Ending) -> GoesOn {
        let condition = match (ending.kind, ending.condition) {
            // The network is gone, without a word of the hub's.
            (EndingKind::ConnectionFailed, _) => return false,
            (EndingKind::MessageTooLarge, None) => {
                self.sends(&vec![7; MOST_BYTES_OF_A_MESSAGE + 1]);
                self.link.as_mut().unwrap().receiver = None;
                return true;
            }
            (_, None) => NULL.to_vec(),
            (_, Some(Condition::Unknown)) => error("made-up:condition"),
            (_, Some(condition)) => error(&condition.to_string()),
        };
        self.link.as_mut().unwrap().receiver = None;
        let channel = self.events.as_ref().unwrap().channel;
        let detach = command(channel, 0x16, &[&uint(EVENTS), TRUE, &condition]);
        self.peer.says(&detach).await
    }
}

/// A piece of the message with this number.
pub(crate) fn transfer(
    channel: u16,
    handle: u32,
    number: u32,
    is_settled: bool,
    more: bool,
    payload: &[u8],
) -> Vec<u8> {
    let contents = described(
        0x14,
        &[
            &uint(handle),
            &uint(number),
            &binary(&number.to_be_bytes()),
            &uint(0),
            &boolean(is_settled),
            &boolean(more),
        ],
    );
    frame(0, channel, &[contents, payload.to_vec()].concat())
}

/// The first text in an `open`.
fn container_of(contents: &[u8]) -> String {
    // Its length has four bytes.
    let start = contents.iter().position(|byte| *byte == 0xb1).unwrap();
    let length = usize::from(contents[start + 4]);
    String::from_utf8(contents[start + 5..][..length].to_vec()).unwrap()
}

/// The real receiver's messages, with the stand-in's own answers about its partition.
pub(crate) struct WithAnswers<P> {
    pub(crate) partition: P,
    pub(crate) answers: StandIn,
}

impl<P: HubPartition> HubPartition for WithAnswers<P> {
    type Receiver = P::Receiver;

    fn open(
        &self,
        place: Place,
    ) -> impl Future<Output = Result<P::Receiver, Ending>> + Send + 'static {
        self.partition.open(place)
    }
}

impl<P> HubQuestion for WithAnswers<P> {
    fn asks(&self) -> impl Future<Output = Result<PartitionRange, NoRange>> + Send + 'static {
        self.answers.asks()
    }
}

/// Lets every task do all that it can without the clock.
pub(crate) async fn settles() {
    for _ in 0..3_000 {
        yield_now().await;
    }
}

/// The outcome, if it comes without the clock.
pub(crate) async fn looks<F: Future>(future: Pin<&mut F>) -> Option<F::Output> {
    tokio::select! {
        biased;
        outcome = future => Some(outcome),
        () = settles() => None,
    }
}

/// The clock goes on in small steps, and after each, all tasks do what they can.
pub(crate) async fn passes(time: Duration) {
    const STEP: Duration = Duration::from_secs(5);
    let end = Instant::now() + time;
    settles().await;
    while Instant::now() < end {
        tokio::time::advance(STEP.min(end - Instant::now())).await;
        for _ in 0..200 {
            yield_now().await;
        }
    }
    settles().await;
}

/// The time since 1970 at which the clock of the tests begins.
pub(crate) const START: u64 = 1_800_000_000;

std::thread_local! {
    static BEGAN: std::cell::Cell<Option<Instant>> = const { std::cell::Cell::new(None) };
}

/// A clock that knows dates and goes with the runtime's. The first look at it in a test sets it to [`START`].
pub(crate) fn date() -> Duration {
    let began = BEGAN.get().unwrap_or_else(|| {
        let now = Instant::now();
        BEGAN.set(Some(now));
        now
    });
    Duration::from_secs(START) + began.elapsed()
}

/// What the credential does as it is asked.
#[derive(Debug, Clone, Copy)]
pub(crate) enum Way {
    /// It gives a token that is good for so many seconds, or has run out so long ago. Its text has its number.
    GivesFor(i64),
    /// The same after a time.
    GivesAfter(Duration, i64),
    Fails,
    IsSilent,
}

/// A credential that does one thing after the other, and the last one again and again. Its tokens are `made-up-token-1`, and so on.
#[derive(Debug)]
pub(crate) struct Credential {
    ways: Mutex<VecDeque<Way>>,
    calls: Mutex<Vec<(String, Duration)>>,
}

impl Credential {
    pub(crate) fn doing(ways: &[Way]) -> Arc<Self> {
        Arc::new(Self {
            ways: Mutex::new(ways.iter().copied().collect()),
            calls: Mutex::default(),
        })
    }

    /// The scopes of each call, and so many seconds after the start it came.
    pub(crate) fn calls(&self) -> Vec<(String, u64)> {
        let calls = self.calls.lock().unwrap();
        calls
            .iter()
            .map(|(scopes, at)| (scopes.clone(), at.as_secs() - START))
            .collect()
    }
}

impl TokenCredential for Credential {
    fn get_token<'this, 'scopes, 'scope, 'options, 'answer>(
        &'this self,
        scopes: &'scopes [&'scope str],
        _options: Option<TokenRequestOptions<'options>>,
    ) -> Pin<Box<dyn Future<Output = azure_core::Result<AccessToken>> + Send + 'answer>>
    where
        Self: 'answer,
        'this: 'answer,
        'scopes: 'answer,
        'scope: 'answer,
        'options: 'answer,
    {
        let mut calls = self.calls.lock().unwrap();
        calls.push((scopes.concat(), date()));
        let mut text = "made-up-token-".to_owned();
        write!(text, "{}", calls.len()).unwrap();
        let mut ways = self.ways.lock().unwrap();
        let way = ways.pop_front().unwrap();
        if ways.is_empty() {
            ways.push_back(way);
        }
        Box::pin(async move {
            let seconds = match way {
                Way::GivesFor(seconds) => seconds,
                Way::GivesAfter(time, seconds) => {
                    tokio::time::sleep(time).await;
                    seconds
                }
                Way::Fails => {
                    let kind = azure_core::error::ErrorKind::Credential;
                    return Err(azure_core::Error::with_message(kind, text));
                }
                Way::IsSilent => std::future::pending().await,
            };
            let until = i64::try_from(date().as_secs()).unwrap() + seconds;
            let until = OffsetDateTime::from_unix_timestamp(until).unwrap();
            Ok(AccessToken::new(text, until))
        })
    }
}

/// It gives one token again and again.
#[derive(Debug)]
pub(crate) struct Same;

impl TokenCredential for Same {
    fn get_token<'this, 'scopes, 'scope, 'options, 'answer>(
        &'this self,
        _: &'scopes [&'scope str],
        _: Option<TokenRequestOptions<'options>>,
    ) -> Pin<Box<dyn Future<Output = azure_core::Result<AccessToken>> + Send + 'answer>>
    where
        Self: 'answer,
        'this: 'answer,
        'scopes: 'answer,
        'scope: 'answer,
        'options: 'answer,
    {
        let runs_out = i64::try_from(START).unwrap() + 36_000;
        let runs_out = OffsetDateTime::from_unix_timestamp(runs_out).unwrap();
        Box::pin(async move { Ok(AccessToken::new("same", runs_out)) })
    }
}

/// Tokens that are good for an hour.
pub(crate) fn good_tokens() -> HubTokens {
    HubTokens::new(Credential::doing(&[Way::GivesFor(3_600)]), date)
}
