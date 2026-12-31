//! Hands tokens to the hub, on a session of their own. A message goes out on one link, and the hub's answer comes on another (claims-based
//! security, "CBS").
//!
//! The session is their own because the hub numbers its messages for each session, answers among them. On the receiver's session, the first
//! renewal would spoil the numbers of the events.
//!
//! If anything goes wrong here, the session is given up as a whole, and the next token gets a new one. A late answer finds nobody then.

use std::time::Duration;

use azure_core::credentials::Secret;

use super::pieces::{Pieces, Whole};
use super::session::{Session, room_left};
use super::written::Written;
use super::{Fault, may_be};
use crate::live::amqp::read::{Attach, Command, Flow, Role, Transfer};
use crate::live::amqp::write::{self, OurAttach, OurLinkFlow, PutToken, Values};
use crate::live::hub::{Condition, EndingKind};
use crate::live::items::Items;
use crate::live::sections::Sections;
use crate::live::value::Value;

/// The hub takes tokens and answers under this name.
const NODE: &str = "$cbs";
/// So many bytes an answer may have.
const LONGEST_ANSWER: usize = 64 << 10;

/// The handles that we give our two links.
mod handle {
    pub(super) const QUESTIONS: u32 = 0;
    pub(super) const ANSWERS: u32 = 1;
}

/// A token for a hub.
#[derive(Clone)]
pub(crate) struct HubToken {
    pub(crate) token: Secret,
    /// Since 1970.
    pub(crate) runs_out: Duration,
}

impl HubToken {
    /// Whether it is this one. A credential can name another time for the same text.
    pub(crate) fn is(&self, other: &Self) -> bool {
        self.token.secret() == other.token.secret()
    }
}

/// What has become of a token.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum TokenOutcome {
    /// The hub takes it. It is good until then, since 1970.
    Taken { runs_out: Duration },
    /// The hub has not taken it, or the exchange has come to an end before it said so.
    NotTaken(Fault),
}

/// The hub's side of a link.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Attached {
    /// Our `attach` hasn't gone out.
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

impl Attached {
    fn hubs_handle(self) -> Option<u32> {
        match self {
            Self::There { hubs_handle } | Self::Refused { hubs_handle } => Some(hubs_handle),
            Self::New | Self::Asked => None,
        }
    }
}

/// Where the token is.
enum Handing {
    Nothing,
    /// It goes out as soon as the hub has room for it.
    Waits(HubToken),
    /// The hub has no link for it, and its reason follows. The token is gone.
    IsRefused,
    /// It has gone out, and this is until when it is good.
    IsOut {
        runs_out: Duration,
    },
}

/// The names of one pair of links. None is used twice.
struct Names {
    questions: String,
    answers: String,
    /// Where the hub sends its answers.
    address: String,
}

/// See the module.
pub(super) struct TokenExchange {
    /// Without a meaning, and different for each connection.
    prefix: String,
    /// The hub that the tokens are for.
    audience: String,
    session: Session,
    /// How many pairs of links there have been.
    pair: u64,
    names: Names,
    questions: Attached,
    /// So many bytes the hub takes in a message on the link.
    largest: Option<u64>,
    /// How many messages we have sent on the link, and how many more the hub takes.
    sent: u32,
    credit: u32,
    /// The hub has to hear these two.
    questions_flow_is_due: bool,
    /// The hub has asked us to use the credit up at once. What is left of it goes back.
    gives_credit_back: bool,
    answers: Attached,
    /// How many answers have begun on the link, by the hub's own count.
    heard: u32,
    /// The hub may send an answer.
    may_answer: bool,
    credit_is_due: bool,
    /// The hub has to hear the count and the credit of the answers.
    answers_flow_is_due: bool,
    /// Our question had gone out before the answer began that is coming.
    answers_us: bool,
    pieces: Pieces,
    /// An answer that waits for our word.
    to_accept: Option<u32>,
    handing: Handing,
    /// How many tokens have gone out. It is the name of the last one.
    question: u64,
    outcome: Option<TokenOutcome>,
    /// Whether the last token had gone out when its outcome came. Otherwise, a refusal is none of that token.
    had_gone_out: bool,
}

impl TokenExchange {
    pub(super) fn new(channel: u16, prefix: String, audience: String) -> Self {
        Self {
            names: Names::of(&prefix, 0),
            prefix,
            audience,
            session: Session::new(channel),
            pair: 0,
            questions: Attached::New,
            largest: None,
            sent: 0,
            credit: 0,
            questions_flow_is_due: false,
            gives_credit_back: false,
            answers: Attached::New,
            heard: 0,
            may_answer: false,
            credit_is_due: false,
            answers_flow_is_due: false,
            answers_us: false,
            pieces: Pieces::new(LONGEST_ANSWER, EndingKind::BrokenAnswer),
            to_accept: None,
            handing: Handing::Nothing,
            question: 0,
            outcome: None,
            had_gone_out: false,
        }
    }

    pub(super) fn session(&mut self) -> &mut Session {
        &mut self.session
    }

    /// Hands this one over. Only one is under way at a time.
    pub(super) fn takes(&mut self, token: HubToken) {
        self.handing = Handing::Waits(token);
        self.credit_is_due = true;
        self.outcome = None;
    }

    #[cfg(test)]
    pub(super) fn holds_a_token(&self) -> bool {
        self.waiting_token().is_some()
    }

    /// The token that is still to go out.
    pub(super) const fn waiting_token(&self) -> Option<&HubToken> {
        match &self.handing {
            Handing::Waits(token) => Some(token),
            Handing::Nothing | Handing::IsRefused | Handing::IsOut { .. } => None,
        }
    }

    pub(super) const fn had_gone_out(&self) -> bool {
        self.had_gone_out
    }

    /// Whether the hub has just taken a token.
    pub(super) fn has_been_taken(&self) -> bool {
        matches!(self.outcome, Some(TokenOutcome::Taken { .. }))
    }

    /// What has become of the last token, once.
    pub(super) fn outcome(&mut self) -> Option<TokenOutcome> {
        self.outcome.take()
    }

    /// Nothing goes out on this connection any more.
    pub(super) fn lets_go_of_the_token(&mut self) {
        self.handing = Handing::Nothing;
    }

    /// Nobody waits for the answer any longer.
    pub(super) fn gives_up(&mut self) {
        self.handing = Handing::Nothing;
        self.session.gives_up();
    }

    fn fails(&mut self, fault: Fault) {
        // Without a token under way, a link that ends is no news. The next token gets a new one.
        if !matches!(self.handing, Handing::Nothing) {
            self.outcome = Some(TokenOutcome::NotTaken(fault));
            self.had_gone_out = matches!(self.handing, Handing::IsOut { .. });
        }
        self.gives_up();
    }

    /// The hub's `end`, or `None` for a reason.
    pub(super) fn is_ended(&mut self, condition: Option<Condition>) {
        // If we had given it up, a token that waits is for the next one.
        if !self.session.is_ended() {
            self.fails(refusal(condition));
        }
    }

    /// A command of the hub's for this session. An error ends the whole connection.
    pub(super) fn hears(&mut self, command: &Command<'_>) -> Result<(), Fault> {
        if self.session.is_given_up() {
            return Ok(());
        }
        match command {
            Command::Attach(attach) => self.hears_attach(attach)?,
            Command::Flow(flow) => self.hears_flow(flow)?,
            Command::Transfer(piece) => self.hears_piece(piece)?,
            Command::Detach(detach) => {
                let handle = Some(detach.handle);
                if handle != self.questions.hubs_handle() && handle != self.answers.hubs_handle() {
                    return Err(Fault::BROKEN_ANSWER);
                }
                self.fails(refusal(detach.condition));
            }
            // What we have sent is settled, and nobody waits for a word on it.
            Command::Disposition(_) => {}
            Command::Open(_) | Command::Begin(_) | Command::End(_) | Command::Close(_) => {
                return Err(Fault::BROKEN_ANSWER);
            }
        }
        Ok(())
    }

    fn hears_attach(&mut self, attach: &Attach<'_>) -> Result<(), Fault> {
        let hubs_handle = attach.handle;
        let is_taken = [self.questions, self.answers]
            .iter()
            .any(|link| link.hubs_handle() == Some(hubs_handle));
        // Each link is known by its name, and by being the other end of ours.
        let link = match attach.role {
            Role::Receiver if attach.name == self.names.questions => &mut self.questions,
            Role::Sender if attach.name == self.names.answers => &mut self.answers,
            Role::Receiver | Role::Sender => return Err(Fault::BROKEN_ANSWER),
        };
        if is_taken || *link != Attached::Asked {
            return Err(Fault::BROKEN_ANSWER);
        }
        let address = match attach.role {
            Role::Receiver => (attach.target.as_ref()).map(|target| target.address),
            Role::Sender => (attach.source.as_ref()).map(|source| source.address),
        };
        let Some(address) = address else {
            *link = Attached::Refused { hubs_handle };
            if !matches!(self.handing, Handing::Nothing) {
                self.handing = Handing::IsRefused;
            }
            return Ok(());
        };
        *link = Attached::There { hubs_handle };
        if !may_be(address, NODE) {
            self.fails(Fault::BROKEN_ANSWER);
            return Ok(());
        }
        if attach.role == Role::Receiver {
            // 0 stands for no limit too.
            self.largest = attach.max_message_size.filter(|&most| most > 0);
        } else {
            self.heard = attach.initial_delivery_count.ok_or(Fault::BROKEN_ANSWER)?;
        }
        Ok(())
    }

    fn hears_flow(&mut self, flow: &Flow) -> Result<(), Fault> {
        self.session.hears_a_flow(flow);
        let Some(link) = flow.link else {
            return Ok(());
        };
        let handle = Some(link.handle);
        if handle == self.questions.hubs_handle() {
            let seen = link.delivery_count.unwrap_or_default();
            self.credit = room_left(self.sent, seen, link.credit.unwrap_or_default());
            self.gives_credit_back = link.drain;
            self.questions_flow_is_due |= flow.echo || link.drain;
        } else if handle == self.answers.hubs_handle() {
            self.answers_flow_is_due |= flow.echo;
        } else {
            return Err(Fault::BROKEN_ANSWER);
        }
        Ok(())
    }

    fn hears_piece(&mut self, piece: &Transfer<'_>) -> Result<(), Fault> {
        self.session.takes_a_frame()?;
        if !matches!(self.answers, Attached::There { hubs_handle } if hubs_handle == piece.handle) {
            return Err(Fault::BROKEN_ANSWER);
        }
        if self.pieces.is_empty() {
            // One credit for each answer that we wait for, and it goes at the first piece.
            if !std::mem::take(&mut self.may_answer) {
                return Err(Fault::BROKEN_ANSWER);
            }
            self.heard = self.heard.wrapping_add(1);
            self.answers_us = matches!(self.handing, Handing::IsOut { .. });
        }
        if let Some(answer) = self.pieces.takes(piece, &mut self.session)? {
            self.hears_answer(&answer);
        }
        Ok(())
    }

    fn hears_answer(&mut self, answer: &Whole) {
        if !answer.is_settled {
            self.to_accept = Some(answer.number);
        }
        let question = self.answers_us.then_some(&self.handing);
        let Some(&Handing::IsOut { runs_out }) = question else {
            // It is for no question of ours that is still open.
            self.credit_is_due = true;
            return;
        };
        match read_answer(&answer.bytes, &question_name(self.question)) {
            Ok(None) => self.credit_is_due = true,
            Ok(Some(200 | 202)) => {
                self.handing = Handing::Nothing;
                self.outcome = Some(TokenOutcome::Taken { runs_out });
            }
            Ok(Some(status)) => self.fails(Fault::of(match status {
                401 => EndingKind::TokenRefused,
                404 => EndingKind::NotFound,
                _ => EndingKind::Other,
            })),
            Err(fault) => self.fails(fault),
        }
    }

    /// The next frame that is due.
    pub(super) fn next_frame(&mut self, most: usize) -> Result<Option<Written>, Fault> {
        if self.session.is_over() {
            if matches!(self.handing, Handing::Nothing) {
                return Ok(None);
            }
            self.begins_anew();
        }
        // An answer is accepted also if it was a no, before the session ends.
        if self.session.can_speak()
            && let Some(number) = self.to_accept.take()
        {
            return self.speaks(most, |to| write::accept(to, number, number));
        }
        if let Some(frame) = self.session.next_frame(most)? {
            return Ok(Some(frame));
        }
        if !self.session.is_open() {
            return Ok(None);
        }
        if self.questions == Attached::New {
            self.questions = Attached::Asked;
            return self.attaches(most, Role::Sender);
        }
        if self.answers == Attached::New {
            self.answers = Attached::Asked;
            return self.attaches(most, Role::Receiver);
        }
        let are_there = matches!(
            (self.questions, self.answers),
            (Attached::There { .. }, Attached::There { .. })
        );
        if are_there && std::mem::take(&mut self.credit_is_due) {
            self.may_answer = true;
            self.answers_flow_is_due = true;
        }
        if std::mem::take(&mut self.answers_flow_is_due) {
            return self.tells_answers(most).map(Some);
        }
        // Before the credit goes back, a token that waits uses its part of it.
        let may_ask = are_there && self.credit > 0 && self.session.has_room();
        if may_ask && let Some(frame) = self.asks(most)? {
            return Ok(Some(frame));
        }
        if std::mem::take(&mut self.questions_flow_is_due) {
            return self.tells_questions(most).map(Some);
        }
        Ok(None)
    }

    /// The last session is over, and there is another token.
    fn begins_anew(&mut self) {
        let handing = std::mem::replace(&mut self.handing, Handing::Nothing);
        let (pair, question) = (self.pair.wrapping_add(1), self.question);
        let (prefix, audience) = (
            std::mem::take(&mut self.prefix),
            std::mem::take(&mut self.audience),
        );
        *self = Self::new(self.session.channel(), prefix, audience);
        self.names = Names::of(&self.prefix, pair);
        self.pair = pair;
        self.question = question;
        self.handing = handing;
        self.credit_is_due = true;
    }

    fn speaks(
        &self,
        most: usize,
        contents: impl Fn(&mut Values),
    ) -> Result<Option<Written>, Fault> {
        self.session.frame(most, contents).map(Some)
    }

    /// `role` is our end of the link.
    fn attaches(&self, most: usize, role: Role) -> Result<Option<Written>, Fault> {
        let is_sender = role == Role::Sender;
        let (name, handle) = if is_sender {
            (&self.names.questions, handle::QUESTIONS)
        } else {
            (&self.names.answers, handle::ANSWERS)
        };
        let address = Some(self.names.address.as_str());
        let attach = OurAttach {
            name,
            handle,
            role,
            is_sent_settled: is_sender,
            source: if is_sender { address } else { Some(NODE) },
            selector: None,
            target: if is_sender { Some(NODE) } else { address },
            max_message_size: (!is_sender).then_some(LONGEST_ANSWER as u64),
        };
        self.speaks(most, |to| attach.write(to))
    }

    fn tells_questions(&mut self, most: usize) -> Result<Written, Fault> {
        let drain = std::mem::take(&mut self.gives_credit_back);
        if drain {
            // As if it had been used up.
            self.sent = self.sent.wrapping_add(std::mem::take(&mut self.credit));
        }
        let link = OurLinkFlow {
            handle: handle::QUESTIONS,
            delivery_count: self.sent,
            credit: self.credit,
            drain,
        };
        self.session.flow(most, Some(link))
    }

    fn tells_answers(&mut self, most: usize) -> Result<Written, Fault> {
        let link = OurLinkFlow {
            handle: handle::ANSWERS,
            delivery_count: self.heard,
            credit: self.may_answer.into(),
            drain: false,
        };
        self.session.flow(most, Some(link))
    }

    /// Writes the token down, in this one place, and lets go of it.
    fn asks(&mut self, most: usize) -> Result<Option<Written>, Fault> {
        let token = match std::mem::replace(&mut self.handing, Handing::Nothing) {
            Handing::Waits(token) => token,
            as_it_is @ (Handing::Nothing | Handing::IsRefused | Handing::IsOut { .. }) => {
                self.handing = as_it_is;
                return Ok(None);
            }
        };
        let question = self.question.wrapping_add(1);
        let name = question_name(question);
        // In milliseconds. A time that has no place there is as good as never.
        let runs_out = i64::try_from(token.runs_out.as_millis()).unwrap_or(i64::MAX);
        let (audience, address) = (&self.audience, &self.names.address);
        let message = PutToken {
            id: &name,
            answer_to: address,
            audience,
            runs_out,
            token: token.token.secret(),
        };
        self.question = question;
        self.handing = Handing::IsOut {
            runs_out: token.runs_out,
        };
        let length = u64::try_from(write::length(|to| message.write(to))).unwrap_or(u64::MAX);
        let frame = if self.largest.is_some_and(|largest| length > largest) {
            Err(Fault::BROKEN_ANSWER)
        } else {
            self.session.transfer(most, |to, number| {
                write::transfer(to, handle::QUESTIONS, number, |to| {
                    message.write(to);
                });
            })
        };
        let frame = match frame {
            Ok(frame) => frame,
            // The hub's own limits leave no room for a token. No byte of it has gone out.
            Err(fault) if fault == Fault::BROKEN_ANSWER => {
                self.fails(fault);
                return self.session.next_frame(most);
            }
            // Memory has run out. No test shows it, since none can make that happen.
            Err(fault) => return Err(fault),
        };
        self.sent = self.sent.wrapping_add(1);
        self.credit = self.credit.saturating_sub(1);
        Ok(Some(frame))
    }
}

impl Names {
    fn of(prefix: &str, pair: u64) -> Self {
        Self {
            questions: format!("{prefix}-tokens-{pair}"),
            answers: format!("{prefix}-answers-{pair}"),
            address: format!("{prefix}-address-{pair}"),
        }
    }
}

fn question_name(question: u64) -> String {
    format!("token-{question}")
}

/// Why the hub has ended a link or a session on which tokens go.
fn refusal(condition: Option<Condition>) -> Fault {
    let fault = Fault::ended(condition);
    if fault.kind == EndingKind::RightRefused {
        Fault {
            kind: EndingKind::TokenRefused,
            ..fault
        }
    } else {
        fault
    }
}

/// The status in an answer, or `None` if it is one to another question. Nothing else in it is looked at, least of all the hub's text.
fn read_answer(message: &[u8], question: &str) -> Result<Option<i32>, Fault> {
    /// The place of the `correlation-id` among the properties.
    const CORRELATION: usize = 5;
    let broken = |_| Fault::BROKEN_ANSWER;
    let sections = Sections::split(message).map_err(broken)?;
    let mut answers = None;
    if let Some(properties) = sections.properties {
        let mut fields = Items::new(properties);
        for _ in 0..CORRELATION {
            fields.next().map_err(broken)?;
        }
        answers = fields.next().map_err(broken)?;
    }
    if answers != Some(Value::String(question)) {
        return Ok(None);
    }
    let mut status = None;
    if let Some(properties) = sections.application_properties {
        let mut entries = Items::new(properties);
        while let Some((key, value)) = entries.next_entry().map_err(broken)? {
            if key != Value::String("status-code") {
                continue;
            }
            // Two of them could say two things.
            let (Value::Signed(code), None) = (value, status) else {
                return Err(Fault::BROKEN_ANSWER);
            };
            status = Some(code);
        }
    }
    status.map(Some).ok_or(Fault::BROKEN_ANSWER)
}
