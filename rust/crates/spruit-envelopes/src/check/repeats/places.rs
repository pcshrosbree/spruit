//! A table that finds entries of the list by a hash.

#[cfg(test)]
use std::cell::Cell;
use std::mem;

/// One entry of the list, by its position there.
#[derive(Clone, Copy)]
struct Place {
    /// Where in the table it is looked for first. More bits than the table has places are left out.
    home: u16,
    position: u16,
}

/// The list has far fewer entries than this position.
const VACANT: Place = Place {
    home: 0,
    position: u16::MAX,
};

impl Place {
    fn is_vacant(self) -> bool {
        self.position == VACANT.position
    }
}

/// Positions in the list, each at its home or in one of the places right behind it, with no vacant place in between.
///
/// At least half of the places are vacant, so a search is short if the homes are as good as random. Each home has to come from a hash with a
/// secret key: with homes that strangers can choose, a search could go through the whole table. After a removal, nothing stays behind that
/// would make later searches longer or would call for a clean-up.
pub(in crate::check) struct Places {
    /// None, or a power of two.
    places: Vec<Place>,
    /// How many places were looked at. The tests count these, since a clock would say little.
    #[cfg(test)]
    steps: Cell<u64>,
}

impl Places {
    pub(in crate::check) fn new() -> Self {
        Self {
            places: Vec::new(),
            #[cfg(test)]
            steps: Cell::new(0),
        }
    }

    /// How many entries it can take.
    pub(super) fn room(&self) -> usize {
        self.places.len() >> 1
    }

    /// Makes room for this many entries, and keeps those that are there. This is the only work that takes longer the more there are. It
    /// comes seldom, since the caller doubles the room each time.
    pub(in crate::check) fn grow(&mut self, room: usize) {
        let count = room.saturating_mul(2).next_power_of_two();
        for place in mem::replace(&mut self.places, vec![VACANT; count]) {
            if !place.is_vacant() {
                self.insert(place.home, place.position);
            }
        }
    }

    /// The position with this home that `is_wanted`.
    pub(in crate::check) fn find(&self, home: u16, is_wanted: impl Fn(u16) -> bool) -> Option<u16> {
        let index = self.index_of(home, is_wanted)?;
        Some(self.places.get(index)?.position)
    }

    /// Adds a position. The caller has made sure that there is room.
    pub(in crate::check) fn insert(&mut self, home: u16, position: u16) {
        for step in 0..self.places.len() {
            let index = self.index(home, step);
            #[cfg(test)]
            self.count_step();
            if let Some(place) = self.places.get_mut(index)
                && place.is_vacant()
            {
                *place = Place { home, position };
                return;
            }
        }
    }

    /// Puts `position` in the place of `old`, which has the same home.
    pub(super) fn replace(&mut self, home: u16, old: u16, position: u16) {
        if let Some(index) = self.index_of(home, |place| place == old)
            && let Some(place) = self.places.get_mut(index)
        {
            place.position = position;
        }
    }

    /// Takes a position away, if it is there. Those behind it move closer to their homes, so that no search ends too early.
    pub(in crate::check) fn remove(&mut self, home: u16, position: u16) {
        let Some(mut free) = self.index_of(home, |place| place == position) else {
            return;
        };
        let mut index = free;
        for _ in 1..self.places.len() {
            index = self.wrap(index, 1);
            #[cfg(test)]
            self.count_step();
            let place = self.places.get(index).filter(|place| !place.is_vacant());
            let Some(place) = place.copied() else { break };
            // It can move only if its home doesn't lie behind the free place, where no search would find it.
            if self.distance(place.home.into(), index) >= self.distance(free, index) {
                self.set(free, place);
                free = index;
            }
        }
        self.set(free, VACANT);
    }

    fn set(&mut self, index: usize, place: Place) {
        if let Some(to) = self.places.get_mut(index) {
            *to = place;
        }
    }

    /// The index of the place with this home and a position that `is_wanted`.
    fn index_of(&self, home: u16, is_wanted: impl Fn(u16) -> bool) -> Option<usize> {
        for step in 0..self.places.len() {
            let index = self.index(home, step);
            #[cfg(test)]
            self.count_step();
            let place = self.places.get(index).filter(|place| !place.is_vacant())?;
            if place.home == home && is_wanted(place.position) {
                return Some(index);
            }
        }
        None
    }

    /// The index that lies `step` places behind a home. Behind the last place comes the first one.
    fn index(&self, home: u16, step: usize) -> usize {
        self.wrap(usize::from(home), step)
    }

    fn wrap(&self, index: usize, step: usize) -> usize {
        index.wrapping_add(step) & self.lower_bits()
    }

    /// How many places `to` lies behind `from`.
    fn distance(&self, from: usize, to: usize) -> usize {
        to.wrapping_sub(from) & self.lower_bits()
    }

    /// The count of places is a power of two, so these bits are those of an index.
    fn lower_bits(&self) -> usize {
        self.places.len().wrapping_sub(1)
    }
}

#[cfg(test)]
impl Places {
    pub(super) const BYTES_OF_A_PLACE: usize = size_of::<Place>();

    fn count_step(&self) {
        self.steps.update(|steps| steps.saturating_add(1));
    }

    pub(in crate::check) fn steps(&self) -> u64 {
        self.steps.get()
    }

    /// Where the table stands on the heap, and for how many places there is room.
    pub(in crate::check) fn storage(&self) -> (usize, usize) {
        (self.places.as_ptr().addr(), self.places.capacity())
    }

    /// Each entry's home and position, and how far it stands behind its home.
    pub(in crate::check) fn entries(&self) -> Vec<(u16, u16, usize)> {
        let places = self.places.iter().enumerate();
        let taken = places.filter(|(_, place)| !place.is_vacant());
        let entry = |(index, place): (usize, &Place)| {
            let behind = self.distance(place.home.into(), index);
            (place.home, place.position, behind)
        };
        taken.map(entry).collect()
    }
}
