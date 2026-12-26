//! All names of a source, up to `.avro`, as a machine that reads one byte at a time.

use std::collections::BTreeSet;
use std::mem;

use super::characters::Characters;
use super::format::{Field, NameFormat, Part};

/// The state in which a name begins.
const START: usize = 0;

/// What a name can have right behind its second.
#[derive(Clone, Copy)]
pub(super) enum BehindSecond {
    /// What the format says, and nothing else.
    Nothing,
    /// `_` and a whole number from 1 on, without a leading zero.
    Number,
    /// `_` and one or more digits.
    Digits,
}

/// What can come last.
#[derive(Clone, Copy)]
pub(super) enum Ending {
    /// What the format says, and nothing else.
    Nothing,
    /// The same, or `_` and a whole number from 1 on behind it, without a leading zero.
    Number,
}

/// Which other sources count.
#[derive(Clone, Copy, PartialEq, Eq)]
pub(super) enum Others {
    /// Another partition, or any partition of another hub.
    All,
    /// Those of another hub.
    OfOtherHubs,
}

/// What ends with a step.
#[derive(Clone, Copy, PartialEq, Eq)]
enum Border {
    None,
    Hub,
    Partition,
}

/// One way to go on from a state.
#[derive(Clone, Copy)]
struct Step {
    on: Characters,
    next: usize,
    ends: Border,
}

/// It can be in several states at once. So the time that a name takes grows with the name's length times the number of states,
/// whatever the name is.
pub(super) struct Machine {
    /// The steps from each state. There are two at most.
    states: Vec<Vec<Step>>,
    /// The states in which a name can end.
    ends: Vec<usize>,
}

impl Machine {
    /// The machine for the names of one source. `None` as the hub or the partition stands for any.
    pub(super) fn new(
        format: &NameFormat,
        hub: Option<&str>,
        partition: Option<&str>,
        behind: BehindSecond,
        ending: Ending,
    ) -> Self {
        let mut made = Self {
            states: Vec::new(),
            ends: Vec::new(),
        };
        for part in format.parts() {
            match part {
                Part::Text(text) => made.add_text(text, Border::None),
                Part::Field(Field::Namespace) => {
                    made.add_text(format.namespace(), Border::None);
                }
                Part::Field(Field::EventHub) => match hub {
                    Some(hub) => made.add_text(hub, Border::Hub),
                    None => made.add_any(
                        [Characters::HubEnd, Characters::Hub, Characters::HubEnd],
                        Characters::HubEnd,
                        Border::Hub,
                    ),
                },
                Part::Field(Field::PartitionId) => match partition {
                    Some(partition) => made.add_text(partition, Border::Partition),
                    None => made.add_number(Characters::Digit, Border::Partition),
                },
                Part::Field(time) => {
                    for _ in 0..time.digits() {
                        made.add(Characters::Digit, Border::None);
                    }
                    if *time == Field::Second {
                        made.add_behind_second(behind);
                    }
                }
            }
        }
        made.ends.push(made.states.len());
        match ending {
            Ending::Nothing => made.states.push(Vec::new()),
            Ending::Number => {
                made.add(Characters::One(b'_'), Border::None);
                made.add(Characters::DigitFrom1, Border::None);
                let last = made.states.len();
                made.ends.push(last);
                made.states.push(vec![Step {
                    on: Characters::Digit,
                    next: last,
                    ends: Border::None,
                }]);
            }
        }
        made
    }

    /// Whether this is the whole of such a name.
    pub(super) fn fits(&self, name: &str) -> bool {
        let (mut now, mut next) = (vec![START], Vec::new());
        // For each state, the last place at which it was added, so that none is there twice.
        let mut added_at = vec![0; self.states.len()];
        for (place, byte) in (1_usize..).zip(name.bytes()) {
            next.clear();
            for step in now.iter().flat_map(|state| self.steps(*state)) {
                if let Some(added) = added_at.get_mut(step.next)
                    && *added != place
                    && step.on.contains(byte)
                {
                    *added = place;
                    next.push(step.next);
                }
            }
            if next.is_empty() {
                return false;
            }
            mem::swap(&mut now, &mut next);
        }
        now.iter().any(|state| self.ends.contains(state))
    }

    /// Whether a name of `self`, which are those of this hub, can also be one of `others`, which are those of any hub, and stand for
    /// another source there. If `are_apart`, the two stand for different sources in any case.
    ///
    /// Both read the same name side by side. If both have the number of a further file in the same place, they stand for the same
    /// source as long as the hub's name and the partition's number end at the same places in both.
    pub(super) fn can_share(&self, others: &Self, are_apart: bool, count: Others) -> bool {
        let start = (START, START, are_apart);
        let mut seen = BTreeSet::from([start]);
        let mut open = vec![start];
        while let Some((here, there, are_apart)) = open.pop() {
            if are_apart && self.ends.contains(&here) && others.ends.contains(&there) {
                return true;
            }
            for step in self.steps(here) {
                for other in others.steps(there) {
                    let part = match count {
                        Others::All => step.ends != other.ends,
                        Others::OfOtherHubs => {
                            (step.ends == Border::Hub) != (other.ends == Border::Hub)
                        }
                    };
                    let following = (step.next, other.next, are_apart || part);
                    if step.on.meets(other.on) && seen.insert(following) {
                        open.push(following);
                    }
                }
            }
        }
        false
    }

    fn steps(&self, state: usize) -> &[Step] {
        self.states.get(state).map_or(&[], Vec::as_slice)
    }

    fn add_behind_second(&mut self, behind: BehindSecond) {
        match behind {
            BehindSecond::Nothing => {}
            BehindSecond::Number => {
                self.add(Characters::One(b'_'), Border::None);
                self.add_number(Characters::DigitFrom1, Border::None);
            }
            BehindSecond::Digits => {
                self.add(Characters::One(b'_'), Border::None);
                self.add_any([Characters::Digit; 3], Characters::Digit, Border::None);
            }
        }
    }

    /// A number without a leading zero. `alone` says which ones of a single digit there are.
    fn add_number(&mut self, alone: Characters, ends: Border) {
        self.add_any(
            [Characters::DigitFrom1, Characters::Digit, Characters::Digit],
            alone,
            ends,
        );
    }

    /// One byte of `alone`, or a first one, any number in the middle and a last one.
    fn add_any(&mut self, [first, middle, last]: [Characters; 3], alone: Characters, ends: Border) {
        let inside = self.states.len().saturating_add(1);
        let behind = inside.saturating_add(1);
        let whole = |on| Step {
            on,
            next: behind,
            ends,
        };
        let part = |on| Step {
            on,
            next: inside,
            ends: Border::None,
        };
        self.states.push(vec![whole(alone), part(first)]);
        self.states.push(vec![part(middle), whole(last)]);
    }

    fn add_text(&mut self, text: &str, ends: Border) {
        let mut bytes = text.bytes().peekable();
        while let Some(byte) = bytes.next() {
            let is_last = bytes.peek().is_none();
            self.add(
                Characters::One(byte),
                if is_last { ends } else { Border::None },
            );
        }
    }

    fn add(&mut self, on: Characters, ends: Border) {
        let next = self.states.len().saturating_add(1);
        self.states.push(vec![Step { on, next, ends }]);
    }
}
