//! The list of delivered events (CHECK-12, CHECK-13 and CHECK-15).

use super::content::{Content, Dropped};
use super::keyed_hash::{EventHash, KeyedHash};
use super::places::Places;
use crate::RunName;

/// How many events the list has room for.
pub(in crate::check) const EVENTS: u16 = 16_384;

/// For how many events a list makes room at its first one.
const FIRST_ROOM: usize = 16;

/// What the list says of an event with a number.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(in crate::check) enum Delivery {
    /// It can't be compared. It is delivered, and isn't in the list.
    NotComparable,
    /// The list has the same event, so this one is left out.
    Repeat,
    /// The list had only other events with this run and number. This one is delivered, and is now in the list.
    NumberUsedTwice,
    /// The list had none with this run and number. This one is delivered, and is now in the list.
    FirstOfNumber,
}

/// An event that was delivered.
///
/// It has no `Debug`, since the hash must not leave the check.
#[derive(Clone, Copy, PartialEq, Eq)]
struct Entry {
    /// As bytes, since a number of 128 bits would take 8 bytes more for its alignment.
    run: [u8; 16],
    number: i64,
    hash: EventHash,
}

impl Entry {
    fn has_number_of(&self, other: &Self) -> bool {
        self.run == other.run && self.number == other.number
    }
}

/// The latest events that were delivered and can be compared.
///
/// Nothing here goes through the list, since a stranger can fill it with different events that have one run and number. One table finds an
/// event by its hash. The other one finds the newest entry with a run and number. The oldest entry always goes out first, so as long as any
/// entry has them, the newest one is there. That tells whether there are others, with no count to keep.
pub(in crate::check) struct DeliveredEvents {
    hash: KeyedHash,
    /// Room for the order of an event's names.
    order: Vec<usize>,
    entries: Vec<Entry>,
    /// How many entries the list keeps.
    limit: u16,
    /// Where the next entry goes. In a full list, the oldest one stands there.
    next: u16,
    by_hash: Places,
    by_number: Places,
}

impl DeliveredEvents {
    /// An empty list. It keeps one event at least, and [`EVENTS`] at most.
    pub(in crate::check) fn new(hash: KeyedHash, limit: u16) -> Self {
        Self {
            hash,
            order: Vec::new(),
            entries: Vec::new(),
            limit: limit.clamp(1, EVENTS),
            next: 0,
            by_hash: Places::new(),
            by_number: Places::new(),
        }
    }

    /// Says what becomes of an event, and puts it into the list if it is delivered and can be compared.
    pub(in crate::check) fn take(
        &mut self,
        run: RunName,
        number: i64,
        content: &Content<'_>,
    ) -> Delivery {
        match content.dropped {
            Dropped::SomethingOrUnknown => return Delivery::NotComparable,
            Dropped::Nothing => {}
        }
        let entry = Entry {
            run: run.to_bytes(),
            number,
            hash: self.hash.of_event(run, number, content, &mut self.order),
        };
        self.take_entry(entry)
    }

    /// The same for an event whose hash is known.
    fn take_entry(&mut self, entry: Entry) -> Delivery {
        // The hash covers the run and the number, but all three have to be equal: a match takes an event away.
        let is_same = |position| self.entry(position) == Some(&entry);
        if self.by_hash.find(entry.hash.home(), is_same).is_some() {
            return Delivery::Repeat;
        }
        let home = self.hash.home_of_number(entry.run, entry.number);
        // Before the entry goes in, since the oldest one, which goes out for it, may be the only other one with this number.
        let is_used_twice = self.newest_with_number_of(&entry, home).is_some();
        self.put(entry, home);
        if is_used_twice {
            Delivery::NumberUsedTwice
        } else {
            Delivery::FirstOfNumber
        }
    }

    fn entry(&self, position: u16) -> Option<&Entry> {
        self.entries.get(usize::from(position))
    }

    fn newest_with_number_of(&self, entry: &Entry, home: u16) -> Option<u16> {
        self.by_number.find(home, |position| {
            let other = self.entry(position);
            other.is_some_and(|other| other.has_number_of(entry))
        })
    }

    /// Adds an entry as the newest one. In a full list, the oldest one goes out for it. `home` is that of its run and number.
    fn put(&mut self, entry: Entry, home: u16) {
        let position = self.next;
        if let Some(oldest) = self.entry(position).copied() {
            self.by_hash.remove(oldest.hash.home(), position);
            // If a newer entry has the same run and number, the table has that one, and nothing is removed.
            let oldest_home = self.hash.home_of_number(oldest.run, oldest.number);
            self.by_number.remove(oldest_home, position);
        } else {
            self.make_room();
        }
        // Only now, since the oldest entry may have been the one.
        match self.newest_with_number_of(&entry, home) {
            Some(newest) => self.by_number.replace(home, newest, position),
            None => self.by_number.insert(home, position),
        }
        self.by_hash.insert(entry.hash.home(), position);
        if let Some(place) = self.entries.get_mut(usize::from(position)) {
            *place = entry;
        } else {
            self.entries.push(entry);
        }
        let next = position.saturating_add(1);
        self.next = if next < self.limit { next } else { 0 };
    }

    /// Makes room for one more entry if there is none. The room doubles, and stops at the limit.
    fn make_room(&mut self) {
        let count = self.entries.len();
        if count < self.entries.capacity().min(self.by_hash.room()) {
            return;
        }
        let room = count.saturating_mul(2).max(FIRST_ROOM);
        let room = room.min(self.limit.into());
        self.entries.reserve_exact(room.saturating_sub(count));
        self.by_hash.grow(room);
        self.by_number.grow(room);
    }
}

#[cfg(test)]
impl DeliveredEvents {
    pub(in crate::check) const BYTES_OF_AN_ENTRY: usize = size_of::<Entry>();
    pub(in crate::check) const BYTES_OF_A_PLACE: usize = Places::BYTES_OF_A_PLACE;

    /// Takes an event with a hash that the test chooses, since nobody can make two events with one hash.
    pub(in crate::check) fn take_with_hash(
        &mut self,
        run: RunName,
        number: i64,
        hash: [u8; 16],
    ) -> Delivery {
        self.take_entry(Entry {
            run: run.to_bytes(),
            number,
            hash: EventHash::from_bytes(hash),
        })
    }

    /// The runs, the numbers and the hashes, from the oldest entry to the newest.
    pub(in crate::check) fn in_order(&self) -> Vec<([u8; 16], i64, [u8; 16])> {
        let next = usize::from(self.next);
        let entries = self.entries.iter().skip(next);
        let entries = entries.chain(self.entries.iter().take(next));
        entries
            .map(|entry| (entry.run, entry.number, entry.hash.bytes()))
            .collect()
    }

    pub(in crate::check) fn tables(&self) -> [&Places; 2] {
        [&self.by_hash, &self.by_number]
    }

    /// Where each part stands on the heap, and for how many elements there is room. This is all of the heap that a list uses.
    pub(in crate::check) fn storage(&self) -> [(usize, usize); 4] {
        [
            (self.order.as_ptr().addr(), self.order.capacity()),
            (self.entries.as_ptr().addr(), self.entries.capacity()),
            self.by_hash.storage(),
            self.by_number.storage(),
        ]
    }

    /// How many places of the tables were looked at so far.
    pub(in crate::check) fn steps(&self) -> u64 {
        self.by_hash.steps().saturating_add(self.by_number.steps())
    }
}
