//! What Spruit says to a hub over one connection, and what it makes of the answers: the login, the sessions, the tokens, and the receiver.
//!
//! It has the rules alone, as a machine. Bytes and moments go in. Frames to write, messages, and what has become of a token, come out. It waits for
//! nothing and starts nothing, so whoever holds the socket and the clocks is a thin part around it.
//!
//! Everything from the hub is untrusted. What isn't expected ends the connection, with a [`Fault`].

use std::fmt;
use std::time::Duration;

use tokio::time::Instant;

use super::amqp::frame::{AMQP_HEADER, Frame, FrameKind, SASL_HEADER, first_frame};
use super::amqp::read::{Command, Login, Open};
use super::amqp::write::{self, OurOpen, SIGN_OF_LIFE};
use super::hub::{Condition, EndingKind, Message, Step};
use event_link::{EventLink, Wanted};
use token_exchange::{HubToken, TokenExchange, TokenOutcome};
use written::Written;

pub(crate) mod event_link;
mod pieces;
#[cfg(fuzzing)]
pub(super) mod rows;
mod session;
pub(crate) mod token_exchange;
pub(crate) mod written;

/// So many bytes a frame of the hub's may have, and one of ours.
pub(crate) const LARGEST_FRAME: usize = 64 << 10;
/// So many each side has to take before it has said more (part 2, section 4.1).
const LARGEST_FRAME_AT_FIRST: usize = 512;
/// Our channels. The tokens have a session of their own.
const CHANNEL_OF_THE_TOKENS: u16 = 0;
const CHANNEL_OF_THE_EVENTS: u16 = 1;
const HIGHEST_CHANNEL: u16 = CHANNEL_OF_THE_EVENTS;
/// We ask the hub for a sign of life each minute, in milliseconds.
const WE_WANT_TO_HEAR: u32 = 60_000;
/// After so long without a byte, the connection counts as broken (decision 0110, point 5).
const LONGEST_SILENCE: Duration = Duration::from_secs(120);
/// A hub that wants to hear something more often than this is refused.
const SHORTEST_TIME_OF_THE_HUB: Duration = Duration::from_secs(5);

/// Why the hub, or Spruit, ends something. It has no text of the hub's.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct Fault {
    pub(crate) kind: EndingKind,
    /// What the hub named as the reason.
    pub(crate) condition: Option<Condition>,
}

impl Fault {
    const BROKEN_ANSWER: Self = Self::of(EndingKind::BrokenAnswer);

    pub(crate) const fn of(kind: EndingKind) -> Self {
        Self {
            kind,
            condition: None,
        }
    }

    /// The hub has ended something, with this for a reason.
    fn ended(condition: Option<Condition>) -> Self {
        let kind = match condition {
            None => EndingKind::ClosedWithoutReason,
            Some(Condition::LinkStolen) => EndingKind::TakenOver,
            Some(Condition::MessageSizeExceeded) => EndingKind::MessageTooLarge,
            Some(Condition::UnauthorizedAccess) => EndingKind::RightRefused,
            Some(Condition::NotFound) => EndingKind::NotFound,
            Some(Condition::ResourceLimitExceeded) => EndingKind::TooManyReaders,
            Some(Condition::ServerBusy) => EndingKind::TooBusy,
            Some(_) => EndingKind::Other,
        };
        Self { kind, condition }
    }
}

/// Whether an address that the hub names can be `ours`. One that it leaves out is no other one.
fn may_be(address: Option<&str>, ours: &str) -> bool {
    address.is_none_or(|address| address.eq_ignore_ascii_case(ours))
}

/// What the hub has to say next.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Stage {
    HeaderOfTheLogin,
    WaysToLogIn,
    Outcome,
    Header,
    Open,
    /// The hub's `open` said that it was none. Its `close` has the reason.
    Reason,
    /// Anything that belongs to a session of ours.
    Talking,
    /// We have said our last word. Only the hub's `close` counts.
    Closed,
}

/// What we have to say next, on the way to the hub's `open`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Greeting {
    HeaderOfTheLogin,
    /// The same, and then our choice. The hub has spoken first.
    HeaderAndWay(&'static str),
    Way(&'static str),
    Header,
    Open,
}

/// How much an ending says, the most telling one first.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
struct Rank {
    /// Another reader's takeover counts, whatever else comes with it.
    is_no_takeover: bool,
    has_no_reason: bool,
    /// The link's own ending goes before that of its session, and that before the connection's.
    level: u8,
}

/// Who talks to whom.
#[derive(Clone)]
pub(crate) struct Names {
    /// Our name for the connection. It has no meaning, and is another one each time.
    pub(crate) container: String,
    /// The namespace's own name, wherever the connection goes.
    pub(crate) host: String,
    /// The hub, as a token names it.
    pub(crate) audience: String,
}

/// See the module.
pub(crate) struct Talk {
    names: Names,
    stage: Stage,
    greeting: Option<Greeting>,
    /// So many bytes the hub takes in a frame.
    largest: usize,
    /// It wants to hear something at least this often. Half of the time after which it ends the connection.
    sign_of_life: Option<Duration>,
    last_written: Instant,
    last_heard: Instant,
    tokens: TokenExchange,
    events: EventLink,
    /// Nothing goes out any more, but for our `close`.
    is_over: bool,
}

/// Without the names and the token.
impl fmt::Debug for Talk {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("Talk")
            .field("stage", &self.stage)
            .finish_non_exhaustive()
    }
}

impl Talk {
    /// The connection stands, and its certificate has been checked. The token goes out as soon as the hub can take it.
    pub(crate) fn new(names: Names, wanted: Wanted, token: HubToken, now: Instant) -> Self {
        let mut tokens = TokenExchange::new(
            CHANNEL_OF_THE_TOKENS,
            names.container.clone(),
            names.audience.clone(),
        );
        tokens.takes(token);
        let events = EventLink::new(CHANNEL_OF_THE_EVENTS, &names.container, wanted, now);
        Self {
            names,
            stage: Stage::HeaderOfTheLogin,
            greeting: Some(Greeting::HeaderOfTheLogin),
            largest: LARGEST_FRAME_AT_FIRST,
            sign_of_life: None,
            last_written: now,
            last_heard: now,
            tokens,
            events,
            is_over: false,
        }
    }

    /// Hands the next token over. If the connection can't go on, it goes here.
    pub(crate) fn takes_a_token(&mut self, token: HubToken) {
        if !self.is_over {
            self.tokens.takes(token);
        }
    }

    /// The connection can't go on. A token that hasn't gone out isn't kept for that long.
    fn is_at_its_end(&mut self) {
        self.is_over = true;
        self.sign_of_life = None;
        self.tokens.lets_go_of_the_token();
    }

    /// The time for the last token is over. What the hub still says about it is passed over.
    pub(crate) fn gives_the_token_up(&mut self) {
        self.tokens.gives_up();
    }

    /// What has become of the last token, once.
    pub(crate) fn token_outcome(&mut self) -> Option<TokenOutcome> {
        self.tokens.outcome()
    }

    /// Whether the token of the last outcome had gone out. A hub that refuses the link for tokens has seen none.
    pub(crate) const fn token_had_gone_out(&self) -> bool {
        self.tokens.had_gone_out()
    }

    /// The token that the hub hasn't got yet.
    pub(crate) const fn waiting_token(&self) -> Option<&HubToken> {
        self.tokens.waiting_token()
    }

    /// It doesn't go out any more. The next one can.
    pub(crate) fn lets_go_of_the_token(&mut self) {
        self.tokens.lets_go_of_the_token();
    }

    /// Whether the hub has opened the receiver.
    pub(crate) fn is_open(&self) -> bool {
        self.events.is_open()
    }

    /// How far it has got.
    pub(crate) fn step(&self) -> Step {
        if self.events.is_open() {
            Step::Receiving
        } else if self.events.has_begun() {
            Step::OpeningTheReceiver
        } else {
            Step::SigningIn
        }
    }

    /// The hub may send until so many messages have come, counted from the first one on.
    pub(crate) fn wants(&mut self, goal: u64) {
        self.events.wants(goal);
    }

    /// The next message, in the hub's order.
    pub(crate) fn takes_a_message(&mut self) -> Option<Message> {
        self.events.takes_a_message()
    }

    /// `bytes` is what has come and wasn't used before. Returns how many of them it has used. The rest is the beginning of a frame.
    ///
    /// What the hub may say first can come before ours has gone out. A hub that answers what we haven't said breaks the protocol. If `bytes` isn't
    /// empty, at least one of them is new: any byte here is a sign of the hub's, so the same half frame once more would hide its silence.
    ///
    /// A fault is the end. Only [`close`](Self::close) is left to say.
    pub(crate) fn hears(&mut self, bytes: &[u8], now: Instant) -> Result<usize, Fault> {
        let heard = self.hears_each(bytes, now);
        if heard.is_err() {
            self.is_at_its_end();
        }
        heard
    }

    fn hears_each(&mut self, bytes: &[u8], now: Instant) -> Result<usize, Fault> {
        if !bytes.is_empty() {
            self.last_heard = now;
        }
        let mut used = 0_usize;
        loop {
            let rest = bytes.get(used..).unwrap_or_default();
            let header = match self.stage {
                Stage::HeaderOfTheLogin => Some((SASL_HEADER, Stage::WaysToLogIn)),
                Stage::Header => Some((AMQP_HEADER, Stage::Open)),
                Stage::WaysToLogIn
                | Stage::Outcome
                | Stage::Open
                | Stage::Reason
                | Stage::Talking
                | Stage::Closed => None,
            };
            let length = if let Some((header, next)) = header {
                let Some((found, _)) = rest.split_first_chunk() else {
                    return Ok(used);
                };
                if *found != header {
                    return Err(Fault::BROKEN_ANSWER);
                }
                self.stage = next;
                header.len()
            } else {
                let frame = first_frame(rest, LARGEST_FRAME).map_err(|_| Fault::BROKEN_ANSWER)?;
                let Some((frame, length)) = frame else {
                    return Ok(used);
                };
                // Before it is heard: afterwards, a link can be gone.
                let ending = self.ending_in(&frame);
                if let Err(fault) = self.hears_a_frame(&frame) {
                    let rest = rest.get(length..).unwrap_or_default();
                    return Err(ending.map_or(fault, |ending| self.most_telling(ending, rest)));
                }
                length
            };
            used = used.saturating_add(length);
        }
    }

    /// Whether the hub ends the receiver, its session or the connection with this frame, and how much that says.
    fn ending_in(&mut self, frame: &Frame<'_>) -> Option<(Rank, Fault)> {
        let has_begun = matches!(self.stage, Stage::Reason | Stage::Talking);
        if !has_begun || frame.kind != FrameKind::Amqp || frame.contents.is_empty() {
            return None;
        }
        let is_of_the_events = self.events.session().hears_on(frame.channel);
        let (level, condition, fault) = match Command::read(frame.contents).ok()? {
            Command::Detach(detach) if is_of_the_events && self.events.is_link(detach.handle) => {
                let condition = detach.condition;
                (0, condition, self.events.fault_of_the_link(condition))
            }
            Command::End(condition) if is_of_the_events => (1, condition, Fault::ended(condition)),
            Command::Close(condition) => (2, condition, self.fault_of_the_connection(condition)),
            Command::Detach(_)
            | Command::End(_)
            | Command::Open(_)
            | Command::Begin(_)
            | Command::Attach(_)
            | Command::Flow(_)
            | Command::Transfer(_)
            | Command::Disposition(_) => return None,
        };
        let rank = Rank {
            is_no_takeover: condition != Some(Condition::LinkStolen),
            has_no_reason: condition.is_none(),
            level,
        };
        Some((rank, fault))
    }

    /// Why the hub has ended the connection. Until it has taken a token, a missing right is about that one.
    fn fault_of_the_connection(&self, condition: Option<Condition>) -> Fault {
        let fault = Fault::ended(condition);
        if fault.kind == EndingKind::RightRefused && !self.events.has_begun() {
            return Fault {
                kind: EndingKind::TokenRefused,
                ..fault
            };
        }
        fault
    }

    /// The hub can end the link, its session and the connection one right after the other, and only one of them says why. `rest` is what has come
    /// behind the first.
    fn most_telling(&mut self, first: (Rank, Fault), mut rest: &[u8]) -> Fault {
        let mut best = first;
        while let Ok(Some((frame, length))) = first_frame(rest, LARGEST_FRAME) {
            if let Some(ending) = self.ending_in(&frame)
                && ending.0 < best.0
            {
                best = ending;
            }
            rest = rest.get(length..).unwrap_or_default();
        }
        best.1
    }

    fn hears_a_frame(&mut self, frame: &Frame<'_>) -> Result<(), Fault> {
        if self.stage == Stage::Closed {
            // Nobody wants the rest any more.
            return match Command::read(frame.contents) {
                Ok(Command::Close(condition)) if frame.kind == FrameKind::Amqp => {
                    Err(Fault::ended(condition))
                }
                _ => Ok(()),
            };
        }
        let is_login = matches!(self.stage, Stage::WaysToLogIn | Stage::Outcome);
        if is_login != (frame.kind == FrameKind::Sasl) {
            return Err(Fault::BROKEN_ANSWER);
        }
        if is_login {
            let step = Login::read(frame.contents).map_err(|_| Fault::BROKEN_ANSWER)?;
            return self.hears_of_the_login(step);
        }
        // A sign of life belongs to the connection, whatever its channel. Only the first frame has to be an `open`.
        if frame.contents.is_empty() && self.stage != Stage::Open {
            return Ok(());
        }
        let command = Command::read(frame.contents).map_err(|_| Fault::BROKEN_ANSWER)?;
        match (self.stage, command) {
            (Stage::Open, Command::Open(open)) if frame.channel == 0 => self.hears_open(&open),
            (Stage::Reason | Stage::Talking, Command::Close(condition)) => {
                Err(self.fault_of_the_connection(condition))
            }
            (Stage::Talking, command) => self.hears_a_session(frame.channel, &command),
            _ => Err(Fault::BROKEN_ANSWER),
        }
    }

    fn hears_of_the_login(&mut self, step: Login) -> Result<(), Fault> {
        match (self.stage, step) {
            (Stage::WaysToLogIn, Login::Ways { mssbcbs, anonymous }) => {
                // Neither has a secret in it. The token comes later.
                let way = if mssbcbs {
                    write::MSSBCBS
                } else if anonymous {
                    write::ANONYMOUS
                } else {
                    return Err(Fault::BROKEN_ANSWER);
                };
                // A hub doesn't have to wait for our header.
                self.greeting = Some(if self.greeting.is_some() {
                    Greeting::HeaderAndWay(way)
                } else {
                    Greeting::Way(way)
                });
                self.stage = Stage::Outcome;
                Ok(())
            }
            (Stage::Outcome, Login::Outcome(0)) if self.greeting.is_none() => {
                self.greeting = Some(Greeting::Header);
                self.stage = Stage::Header;
                Ok(())
            }
            // No token has gone out yet, so this says nothing of one.
            (Stage::Outcome, Login::Outcome(1..)) if self.greeting.is_none() => {
                Err(Fault::of(EndingKind::Other))
            }
            _ => Err(Fault::BROKEN_ANSWER),
        }
    }

    fn hears_open(&mut self, open: &Open) -> Result<(), Fault> {
        if open.has_failed {
            self.is_at_its_end();
            self.stage = Stage::Reason;
            return Ok(());
        }
        let largest = usize::try_from(open.max_frame_size).unwrap_or(usize::MAX);
        let time = Duration::from_millis(open.idle_time_out.unwrap_or_default().into());
        let is_too_short = !time.is_zero() && time < SHORTEST_TIME_OF_THE_HUB;
        if largest < LARGEST_FRAME_AT_FIRST || open.channel_max < HIGHEST_CHANNEL || is_too_short {
            return Err(Fault::BROKEN_ANSWER);
        }
        self.largest = largest.min(LARGEST_FRAME);
        self.sign_of_life = time.checked_div(2).filter(|half| !half.is_zero());
        self.stage = Stage::Talking;
        Ok(())
    }

    fn hears_a_session(&mut self, channel: u16, command: &Command<'_>) -> Result<(), Fault> {
        let is_of_the_tokens = self.tokens.session().hears_on(channel);
        let is_of_the_events = self.events.session().hears_on(channel);
        match command {
            Command::Begin(begin) => {
                let session = match begin.remote_channel {
                    Some(CHANNEL_OF_THE_TOKENS) => self.tokens.session(),
                    Some(CHANNEL_OF_THE_EVENTS) => self.events.session(),
                    _ => return Err(Fault::BROKEN_ANSWER),
                };
                if is_of_the_tokens || is_of_the_events {
                    return Err(Fault::BROKEN_ANSWER);
                }
                session.is_answered(channel, begin)
            }
            Command::End(condition) if is_of_the_events => Err(Fault::ended(*condition)),
            command if is_of_the_events => self.events.hears(command, self.last_heard),
            Command::End(condition) if is_of_the_tokens => {
                self.tokens.is_ended(*condition);
                Ok(())
            }
            command if is_of_the_tokens => {
                self.tokens.hears(command)?;
                if self.tokens.has_been_taken() {
                    self.events.begins();
                }
                Ok(())
            }
            // Nobody hears on this channel.
            Command::Open(_)
            | Command::Attach(_)
            | Command::Flow(_)
            | Command::Transfer(_)
            | Command::Disposition(_)
            | Command::Detach(_)
            | Command::End(_)
            | Command::Close(_) => Err(Fault::BROKEN_ANSWER),
        }
    }

    /// The next frame to write, or `None` if nothing is due. It has to go out whole before this is asked again. A fault is the end, as in
    /// [`hears`](Self::hears).
    pub(crate) fn next_frame(&mut self, now: Instant) -> Result<Option<Written>, Fault> {
        if self.is_over {
            return Ok(None);
        }
        let frame = self.next_due(now);
        if frame.is_err() {
            self.is_at_its_end();
        }
        frame
    }

    fn next_due(&mut self, now: Instant) -> Result<Option<Written>, Fault> {
        let mut frame = self.greets()?;
        if frame.is_none() && self.stage == Stage::Talking {
            frame = self.events.next_frame(self.largest)?;
            if frame.is_none() {
                frame = self.tokens.next_frame(self.largest)?;
            }
            let is_due = self.next_sign_of_life().is_some_and(|due| due <= now);
            if frame.is_none() && is_due {
                frame = Some(Written::plain(&SIGN_OF_LIFE));
            }
        }
        if frame.is_some() {
            self.last_written = now;
        }
        Ok(frame)
    }

    fn greets(&mut self) -> Result<Option<Written>, Fault> {
        let Some(greeting) = self.greeting.take() else {
            return Ok(None);
        };
        let frame = match greeting {
            Greeting::HeaderOfTheLogin => Written::plain(&SASL_HEADER),
            Greeting::HeaderAndWay(way) => {
                self.greeting = Some(Greeting::Way(way));
                Written::plain(&SASL_HEADER)
            }
            Greeting::Way(way) => {
                Written::frame(FrameKind::Sasl, 0, LARGEST_FRAME_AT_FIRST, |to| {
                    write::sasl_init(to, way);
                })?
            }
            Greeting::Header => {
                self.greeting = Some(Greeting::Open);
                Written::plain(&AMQP_HEADER)
            }
            Greeting::Open => {
                let open = OurOpen {
                    container: &self.names.container,
                    host: &self.names.host,
                    max_frame_size: u32::try_from(LARGEST_FRAME).unwrap_or(u32::MAX),
                    channel_max: HIGHEST_CHANNEL,
                    idle_time_out: WE_WANT_TO_HEAR,
                };
                Written::frame(FrameKind::Amqp, 0, LARGEST_FRAME_AT_FIRST, |to| {
                    open.write(to);
                })?
            }
        };
        Ok(Some(frame))
    }

    /// Our last word, once. Behind it, nothing is due any more, and [`hears`](Self::hears) passes over all but the hub's own `close`, which comes back
    /// as a fault.
    ///
    /// `None` as long as one side hasn't said its `open`: then the connection just goes.
    pub(crate) fn close(&mut self) -> Option<Written> {
        self.is_at_its_end();
        let has_begun =
            matches!(self.stage, Stage::Reason | Stage::Talking) && self.greeting.is_none();
        self.stage = Stage::Closed;
        let close = Written::frame(FrameKind::Amqp, 0, LARGEST_FRAME_AT_FIRST, write::close);
        close.ok().filter(|_| has_begun)
    }

    fn next_sign_of_life(&self) -> Option<Instant> {
        self.sign_of_life
            .and_then(|time| self.last_written.checked_add(time))
    }

    fn end_of_the_silence(&self) -> Option<Instant> {
        self.last_heard.checked_add(LONGEST_SILENCE)
    }

    /// When to look again, if nothing comes before. Our sign of life counts only if it `can_go_out` then: as long as another frame is in its way, its
    /// moment can be past, and nobody would ever wait.
    pub(crate) fn wakes_at(&self, can_go_out: bool) -> Option<Instant> {
        let moments = [
            self.next_sign_of_life().filter(|_| can_go_out),
            self.end_of_the_silence(),
            self.events.end_of_the_pause(),
        ];
        moments.into_iter().flatten().min()
    }

    /// Whether the connection still counts as good. A fault is the end, as in [`hears`](Self::hears).
    pub(crate) fn looks(&mut self, now: Instant) -> Result<(), Fault> {
        let ends = [self.end_of_the_silence(), self.events.end_of_the_pause()];
        if ends.into_iter().flatten().any(|end| end <= now) {
            self.is_at_its_end();
            return Err(Fault::of(EndingKind::ConnectionFailed));
        }
        Ok(())
    }
}

#[cfg(test)]
#[allow(
    clippy::unwrap_used,
    clippy::expect_used,
    clippy::panic,
    clippy::indexing_slicing,
    clippy::arithmetic_side_effects,
    reason = "a test reports failure by panicking"
)]
mod tests;
