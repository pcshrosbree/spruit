//! Notices if the pages of a list lead round in a circle (decisions 0111, point 4, and 0135).

use std::collections::BTreeSet;
use std::collections::hash_map::RandomState;
use std::hash::BuildHasher;

use super::marker::Marker;

/// The markers of one list, as far as they are remembered. However long the list is, this stays small.
pub(super) struct Markers {
    /// A key of its own for each list, which nobody outside the process knows.
    random: RandomState,
    /// Of each marker of the first pages.
    fingerprints: BTreeSet<u64>,
    most_fingerprints: usize,
    /// Of the later pages, one marker at a time.
    later: Option<Later>,
}

struct Later {
    marker: Marker,
    /// So many pages have come since.
    since: u64,
    /// After so many, another one takes its place.
    until: u64,
}

impl Markers {
    pub(super) fn new(most_fingerprints: usize) -> Self {
        Self {
            random: RandomState::new(),
            fingerprints: BTreeSet::new(),
            most_fingerprints,
            later: None,
        }
    }

    /// Whether this marker, which a page has named, has come before. If it is the one by which that page itself was asked for, the page is refused as it is read
    /// (`PageSender`).
    pub(super) fn comes_again(&mut self, marker: &Marker) -> bool {
        let fingerprint = self.random.hash_one(marker);
        // It is compared before it can take another one's place.
        if self.fingerprints.contains(&fingerprint)
            || (self.later.as_ref()).is_some_and(|later| later.marker == *marker)
        {
            return true;
        }
        if self.fingerprints.len() < self.most_fingerprints {
            self.fingerprints.insert(fingerprint);
            return false;
        }
        let until = match &mut self.later {
            None => 1,
            Some(later) => {
                later.since = later.since.saturating_add(1);
                if later.since < later.until {
                    return false;
                }
                later.until.saturating_mul(2)
            }
        };
        self.later = Some(Later {
            // clone: the list goes on with it. Its length is bounded, since the size of a page is.
            marker: marker.clone(),
            since: 0,
            until,
        });
        false
    }
}
