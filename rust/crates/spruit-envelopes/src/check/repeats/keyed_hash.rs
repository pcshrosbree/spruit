//! The hash with a secret key (CHECK-14).

use hmac::digest::Key;
use hmac::{Hmac, KeyInit, Mac};
use sha2::Sha256;

use super::content::Content;
use super::form;
use super::no_random_bits::NoRandomBits;
use crate::RunName;

/// How many random bytes the key has.
const KEY: usize = 32;

/// How many bytes of a hash are kept.
pub(super) const HASH: usize = 16;

/// The hash of an event.
///
/// It has no `Debug`, since it must not leave the check.
#[derive(Clone, Copy, PartialEq, Eq)]
pub(in crate::check) struct EventHash([u8; HASH]);

impl EventHash {
    /// Where the event's place in a table is looked for first.
    ///
    /// The hash is itself the result of a hash with a secret key. So its first bytes are as good as random to a stranger, who can't choose
    /// events that all begin in one place.
    pub(super) fn home(self) -> u16 {
        let [first, second, ..] = self.0;
        u16::from_be_bytes([first, second])
    }
}

/// HMAC-SHA-256 with the check's secret key.
///
/// It has no `Debug`, since the key must not leave the check. The key itself isn't kept, but only what the function makes of it.
pub(in crate::check) struct KeyedHash {
    /// The function with the key taken in, and no message yet.
    start: Hmac<Sha256>,
}

impl KeyedHash {
    /// Asks the source once, for the whole key.
    pub(in crate::check) fn draw(
        source: impl FnOnce(&mut [u8]) -> Result<(), getrandom::Error>,
    ) -> Result<Self, NoRandomBits> {
        let mut key = [0; KEY];
        source(&mut key).map_err(NoRandomBits::new)?;
        // The function takes a whole block, which begins as zeros. HMAC itself fills a key that is shorter than a block with zeros, so the
        // hash is the same as with the short key.
        let mut block = Key::<Hmac<Sha256>>::default();
        for (to, from) in block.iter_mut().zip(key) {
            *to = from;
        }
        Ok(Self {
            start: Hmac::new(&block),
        })
    }

    /// The hash of an event that can be compared. `order` is room that [`form::write`] uses.
    pub(super) fn of_event(
        &self,
        run: RunName,
        number: i64,
        content: &Content<'_>,
        order: &mut Vec<usize>,
    ) -> EventHash {
        // clone: each event begins with the key taken in. The state stands in place, so this takes nothing from the heap.
        let mut state = self.start.clone();
        form::write(run, number, content, order, |bytes| state.update(bytes));
        EventHash(first_bytes(state))
    }

    /// Where the place of a run and number in a table is looked for first.
    ///
    /// Strangers choose both, so it rests on the secret key too: without the key, nobody can tell which runs and numbers begin in one place.
    /// It is the same function as for events. That gives nothing away, since no event has a form this short.
    pub(in crate::check) fn home_of_number(&self, run: [u8; 16], number: i64) -> u16 {
        // clone: as for an event.
        let mut state = self.start.clone();
        state.update(&run);
        state.update(&number.to_be_bytes());
        EventHash(first_bytes(state)).home()
    }
}

fn first_bytes(state: Hmac<Sha256>) -> [u8; HASH] {
    let mut first = [0; HASH];
    for (to, from) in first.iter_mut().zip(state.finalize().into_bytes()) {
        *to = from;
    }
    first
}

#[cfg(test)]
impl EventHash {
    pub(super) fn from_bytes(bytes: [u8; HASH]) -> Self {
        Self(bytes)
    }

    pub(in crate::check) fn bytes(self) -> [u8; HASH] {
        self.0
    }
}
