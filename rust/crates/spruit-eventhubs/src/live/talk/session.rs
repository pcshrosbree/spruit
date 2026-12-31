//! One of our sessions: its two channels, and how many frames each side may still send (part 2, section 2.5).
//!
//! All numbers go round at 2 to the power of 32. A window counts frames with a piece of a message, and no others.

use super::Fault;
use crate::live::amqp::frame::FrameKind;
use crate::live::amqp::read::{Begin, Flow};
use crate::live::amqp::write::{self, OurBegin, OurFlow, OurLinkFlow, Values};
use crate::live::talk::written::Written;

/// So many frames the hub may send before we say that there is room again.
pub(super) const OUR_WINDOW: u32 = 2_048;
/// So many links a session of ours can have, less one.
const HIGHEST_HANDLE: u32 = 1;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Phase {
    /// Our `begin` hasn't gone out.
    New,
    /// The hub hasn't answered it.
    Begun,
    Open {
        hubs_channel: u16,
    },
    /// We have given it up. All that comes for it is passed over until the hub's `end`.
    GivenUp {
        /// `None` as long as the hub hasn't answered our `begin`.
        hubs_channel: Option<u16>,
        our_end_is_due: bool,
    },
    /// The hub has ended it first. Our `end` is the answer.
    EndedByHub,
    Over,
}

#[derive(Debug)]
pub(super) struct Session {
    channel: u16,
    phase: Phase,
    /// The number of the hub's next frame.
    next_incoming: u32,
    /// So many frames the hub may still send.
    our_window: u32,
    /// The number of our next frame.
    next_outgoing: u32,
    /// So many frames we may still send. The hub's first `flow` says it: without one, we have no credit either.
    hubs_window: u32,
    /// The hub has to hear our numbers again.
    flow_is_due: bool,
    /// The number of the last message that has begun on any link of the session.
    last_delivery: Option<u32>,
}

impl Session {
    pub(super) fn new(channel: u16) -> Self {
        Self {
            channel,
            phase: Phase::New,
            next_incoming: 0,
            our_window: OUR_WINDOW,
            next_outgoing: 0,
            hubs_window: 0,
            flow_is_due: false,
            last_delivery: None,
        }
    }

    pub(super) fn channel(&self) -> u16 {
        self.channel
    }

    pub(super) fn is_open(&self) -> bool {
        matches!(self.phase, Phase::Open { .. })
    }

    pub(super) fn is_given_up(&self) -> bool {
        matches!(self.phase, Phase::GivenUp { .. })
    }

    /// Nothing more comes for it, and nothing goes out. Its channel can be used again.
    pub(super) fn is_over(&self) -> bool {
        self.phase == Phase::Over
    }

    /// Whether what comes on this channel of the hub's is for this session.
    pub(super) fn hears_on(&self, channel: u16) -> bool {
        match self.phase {
            Phase::Open { hubs_channel }
            | Phase::GivenUp {
                hubs_channel: Some(hubs_channel),
                ..
            } => hubs_channel == channel,
            Phase::New | Phase::Begun | Phase::GivenUp { .. } | Phase::EndedByHub | Phase::Over => {
                false
            }
        }
    }

    /// The hub's `begin` names our channel. It comes once, and has to allow the links that we need.
    pub(super) fn is_answered(&mut self, channel: u16, begin: &Begin) -> Result<(), Fault> {
        if begin.handle_max < HIGHEST_HANDLE {
            return Err(Fault::BROKEN_ANSWER);
        }
        match &mut self.phase {
            Phase::Begun => {
                self.phase = Phase::Open {
                    hubs_channel: channel,
                };
                self.next_incoming = begin.next_outgoing_id;
                Ok(())
            }
            Phase::GivenUp {
                hubs_channel: hubs_channel @ None,
                ..
            } => {
                *hubs_channel = Some(channel);
                Ok(())
            }
            Phase::New
            | Phase::Open { .. }
            | Phase::GivenUp { .. }
            | Phase::EndedByHub
            | Phase::Over => Err(Fault::BROKEN_ANSWER),
        }
    }

    /// A frame with a piece of a message has come.
    pub(super) fn takes_a_frame(&mut self) -> Result<(), Fault> {
        self.our_window = self.our_window.checked_sub(1).ok_or(Fault::BROKEN_ANSWER)?;
        self.next_incoming = self.next_incoming.wrapping_add(1);
        self.flow_is_due |= self.our_window <= OUR_WINDOW / 2;
        Ok(())
    }

    /// A message begins. Its number is the one behind that of the last message, or one was lost.
    pub(super) fn begins_a_delivery(&mut self, number: u32) -> Result<(), Fault> {
        if self
            .last_delivery
            .is_some_and(|last| last.wrapping_add(1) != number)
        {
            return Err(Fault::BROKEN_ANSWER);
        }
        self.last_delivery = Some(number);
        Ok(())
    }

    /// What a `flow` of the hub's says of the session.
    pub(super) fn hears_a_flow(&mut self, flow: &Flow) {
        // Without a number, the hub hadn't seen our `begin`. Our numbers begin with 0.
        let seen = flow.next_incoming_id.unwrap_or_default();
        self.hubs_window = room_left(self.next_outgoing, seen, flow.incoming_window);
        self.flow_is_due |= flow.echo && flow.link.is_none();
    }

    /// The hub's `end`. Whether we had given the session up before.
    pub(super) fn is_ended(&mut self) -> bool {
        let we_did = self.is_given_up();
        self.phase = if we_did && !self.can_speak() {
            Phase::Over
        } else {
            Phase::EndedByHub
        };
        we_did
    }

    pub(super) fn gives_up(&mut self) {
        self.phase = match self.phase {
            Phase::New => Phase::Over,
            Phase::Begun => Phase::GivenUp {
                hubs_channel: None,
                our_end_is_due: true,
            },
            Phase::Open { hubs_channel } => Phase::GivenUp {
                hubs_channel: Some(hubs_channel),
                our_end_is_due: true,
            },
            as_it_is @ (Phase::GivenUp { .. } | Phase::EndedByHub | Phase::Over) => as_it_is,
        };
    }

    /// Whether a frame of ours can still go out on it.
    pub(super) fn can_speak(&self) -> bool {
        matches!(
            self.phase,
            Phase::Open { .. }
                | Phase::GivenUp {
                    our_end_is_due: true,
                    ..
                }
        )
    }

    /// Whether there is room for a piece of a message of ours.
    pub(super) fn has_room(&self) -> bool {
        self.is_open() && self.hubs_window > 0
    }

    /// The frame that is due for the session itself.
    pub(super) fn next_frame(&mut self, most: usize) -> Result<Option<Written>, Fault> {
        match &mut self.phase {
            Phase::New => {
                let begin = OurBegin {
                    next_outgoing_id: self.next_outgoing,
                    incoming_window: self.our_window,
                    outgoing_window: OUR_WINDOW,
                    handle_max: HIGHEST_HANDLE,
                };
                self.phase = Phase::Begun;
                self.frame(most, |to| begin.write(to)).map(Some)
            }
            Phase::GivenUp { our_end_is_due, .. } if *our_end_is_due => {
                *our_end_is_due = false;
                self.frame(most, write::end).map(Some)
            }
            Phase::EndedByHub => {
                self.phase = Phase::Over;
                self.frame(most, write::end).map(Some)
            }
            Phase::Open { .. } if self.flow_is_due => self.flow(most, None).map(Some),
            Phase::Begun | Phase::Open { .. } | Phase::GivenUp { .. } | Phase::Over => Ok(None),
        }
    }

    /// Our numbers, and those of a link. The hub may fill our window again from here on.
    pub(super) fn flow(
        &mut self,
        most: usize,
        link: Option<OurLinkFlow>,
    ) -> Result<Written, Fault> {
        self.our_window = OUR_WINDOW;
        self.flow_is_due = false;
        let flow = OurFlow {
            next_incoming_id: Some(self.next_incoming),
            incoming_window: self.our_window,
            next_outgoing_id: self.next_outgoing,
            outgoing_window: OUR_WINDOW,
            link,
        };
        self.frame(most, |to| flow.write(to))
    }

    /// A frame with a whole message of ours. Only if there is room for it.
    pub(super) fn transfer(
        &mut self,
        most: usize,
        contents: impl Fn(&mut Values, u32),
    ) -> Result<Written, Fault> {
        let number = self.next_outgoing;
        let frame = self.frame(most, |to| contents(to, number))?;
        self.next_outgoing = number.wrapping_add(1);
        self.hubs_window = self.hubs_window.saturating_sub(1);
        Ok(frame)
    }

    pub(super) fn frame(
        &self,
        most: usize,
        contents: impl Fn(&mut Values),
    ) -> Result<Written, Fault> {
        Written::frame(FrameKind::Amqp, self.channel, most, contents)
    }
}

/// What is left of the room that the other side gives, as we have sent up to `sent` and it had only seen what came before `seen`. If more is on
/// its way than it allows, that is 0.
pub(super) fn room_left(sent: u32, seen: u32, allowed: u32) -> u32 {
    allowed.saturating_sub(sent.wrapping_sub(seen))
}
