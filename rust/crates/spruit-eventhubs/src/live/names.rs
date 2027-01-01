//! Which of the events that the hub has named the read keeps (ITEM-18, "An event that the hub has only named", decision 0191).

use crate::partition::known_events::{KnownEvent, LowestAndHighest};

/// So many events that the hub has named are kept until the stream has begun. The hub is asked once a second at most, and most answers repeat a number.
const MOST_NAMES: usize = 16;

/// What the hub has named. Nobody knows before the stream's first event which of them are behind that one. So each is kept until then, and from then on the lowest and the
/// highest of the later ones (ITEM-18, "An event that the hub has only named").
#[expect(
    clippy::large_enum_variant,
    reason = "a read has a few of these, and a box would be an allocation that can fail"
)]
#[derive(Debug, Clone, Copy)]
pub(crate) enum Names {
    /// The stream has given no event, and goes on from none. The one with the lowest number is the first here.
    NotBegun([Option<KnownEvent>; MOST_NAMES]),
    Begun(LowestAndHighest),
}

impl Default for Names {
    fn default() -> Self {
        Self::NotBegun([None; MOST_NAMES])
    }
}

impl Names {
    /// Of two under one number, the first one stays.
    pub(crate) fn adds(&mut self, event: KnownEvent) {
        match self {
            Self::NotBegun(names) => *names = with(names, event),
            Self::Begun(names) => names.adds(event),
        }
    }

    /// What is up to this number isn't to come. That doesn't begin the stream.
    pub(crate) fn lets_go_up_to(&mut self, number: i64) {
        match self {
            Self::NotBegun(names) => {
                let old = names.iter().flatten();
                *names = placed(old.filter(|known| known.number() > number).copied());
            }
            Self::Begun(names) => names.goes_on_behind(number),
        }
    }

    /// The stream has come to this number, or goes on from it. What is at it or before it isn't to come any more.
    pub(crate) fn goes_on_behind(&mut self, number: i64) {
        self.lets_go_up_to(number);
        if !self.has_begun() {
            *self = Self::Begun(self.lowest_and_highest());
        }
    }

    pub(crate) fn has_begun(&self) -> bool {
        matches!(self, Self::Begun(_))
    }

    pub(crate) fn lowest_and_highest(&self) -> LowestAndHighest {
        match self {
            Self::NotBegun(names) => {
                let mut both = LowestAndHighest::default();
                names.iter().flatten().for_each(|known| both.adds(*known));
                both
            }
            Self::Begun(names) => *names,
        }
    }
}

/// The names with one more. If all places are taken, the lowest but one goes, also if that is the new one. So at a start that waits for long, old numbers make room for new
/// ones.
fn with(
    names: &[Option<KnownEvent>; MOST_NAMES],
    event: KnownEvent,
) -> [Option<KnownEvent>; MOST_NAMES] {
    let old = || names.iter().flatten().copied();
    if old().any(|known| known.number() == event.number()) {
        return *names;
    }
    let is_full = old().count() == MOST_NAMES;
    let lower = old().filter(|known| known.number() < event.number());
    let higher = old().filter(|known| known.number() > event.number());
    let all = lower.chain([event]).chain(higher).enumerate();
    placed(all.filter_map(|(place, known)| (!is_full || place != 1).then_some(known)))
}

fn placed(events: impl Iterator<Item = KnownEvent>) -> [Option<KnownEvent>; MOST_NAMES] {
    let mut names = [None; MOST_NAMES];
    for (place, event) in names.iter_mut().zip(events) {
        *place = Some(event);
    }
    names
}
