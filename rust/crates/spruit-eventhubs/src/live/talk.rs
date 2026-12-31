//! What Spruit says to a hub over one connection, and what it makes of the answers: the login, the sessions, and the tokens.
//!
//! It has the rules alone, as a machine. Bytes and moments go in. Frames to write, and what has become of a token, come out. It waits for
//! nothing and starts nothing, so whoever holds the socket and the clocks is a thin part around it.
//!
//! Everything from the hub is untrusted. What isn't expected ends the connection, with a [`Fault`].

use std::fmt;
use std::time::Duration;

use tokio::time::Instant;

use super::amqp::frame::{AMQP_HEADER, Frame, FrameKind, SASL_HEADER, first_frame};
use super::amqp::read::{Command, Login, Open};
use super::amqp::write::{self, OurOpen, SIGN_OF_LIFE};
use super::hub::{Condition, EndingKind};
use token_exchange::{HubToken, TokenExchange, TokenOutcome};
use written::Written;

mod pieces;
mod session;
pub(crate) mod token_exchange;
pub(crate) mod written;

/// So many bytes a frame of the hub's may have, and one of ours.
pub(crate) const LARGEST_FRAME: usize = 64 << 10;
/// So many each side has to take before it has said more (part 2, section 4.1).
const LARGEST_FRAME_AT_FIRST: usize = 512;
/// The tokens go over this channel of ours, and the events come over the next.
const CHANNEL_OF_THE_TOKENS: u16 = 0;
const HIGHEST_CHANNEL: u16 = 1;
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

    const fn of(kind: EndingKind) -> Self {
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
    pub(crate) fn new(names: Names, token: HubToken, now: Instant) -> Self {
        let mut tokens = TokenExchange::new(
            CHANNEL_OF_THE_TOKENS,
            names.container.clone(),
            names.audience.clone(),
        );
        tokens.takes(token);
        Self {
            names,
            stage: Stage::HeaderOfTheLogin,
            greeting: Some(Greeting::HeaderOfTheLogin),
            largest: LARGEST_FRAME_AT_FIRST,
            sign_of_life: None,
            last_written: now,
            last_heard: now,
            tokens,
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
                self.hears_a_frame(&frame)?;
                length
            };
            used = used.saturating_add(length);
        }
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
                Err(Fault::ended(condition))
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
        if let Command::Begin(begin) = command {
            return if begin.remote_channel == Some(CHANNEL_OF_THE_TOKENS) {
                self.tokens.session().is_answered(channel, begin)
            } else {
                Err(Fault::BROKEN_ANSWER)
            };
        }
        if !self.tokens.session().hears_on(channel) {
            return Err(Fault::BROKEN_ANSWER);
        }
        if let Command::End(condition) = command {
            self.tokens.is_ended(*condition);
            return Ok(());
        }
        self.tokens.hears(command)
    }

    /// The next frame to write, or `None` if nothing is due. It has to go out whole before this is asked again.
    pub(crate) fn next_frame(&mut self, now: Instant) -> Result<Option<Written>, Fault> {
        if self.is_over {
            return Ok(None);
        }
        let mut frame = self.greets()?;
        if frame.is_none() && self.stage == Stage::Talking {
            frame = self.tokens.next_frame(self.largest)?;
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

    /// When to look again, if nothing comes before.
    pub(crate) fn wakes_at(&self) -> Option<Instant> {
        let moments = [self.next_sign_of_life(), self.end_of_the_silence()];
        moments.into_iter().flatten().min()
    }

    /// Whether the connection still counts as good. A fault is the end, as in [`hears`](Self::hears).
    pub(crate) fn looks(&mut self, now: Instant) -> Result<(), Fault> {
        if self.end_of_the_silence().is_some_and(|end| end <= now) {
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
