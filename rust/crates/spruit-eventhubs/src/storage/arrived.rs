//! The bytes of a part of a file that have come so far, over all tries of its request (decision 0127, points 5 to 8).

use std::fmt;
use std::sync::{Arc, Mutex, MutexGuard, PoisonError};

use super::Unusable;
use super::file_part::{FilePart, room};
use super::progress::Progress;

/// Outlives each try, since one that is given up is dropped where it waits, and none of its code runs after that. So nothing has to be put right at its end:
/// whoever looks at the bytes next, the following try or the one who takes them, works out which of them count.
#[derive(Clone)]
pub(super) struct Arrived(Arc<Mutex<Bytes>>);

struct Bytes {
    held: Vec<u8>,
    /// How many the whole part has. Not zero.
    most: u64,
    /// How many counted when the present try began.
    before_this_try: usize,
    /// The number of the present try.
    this_try: u64,
    /// The whole part is there, and the answer with its last byte has ended.
    is_whole: bool,
    /// How many the try that came furthest had. A later one can bring some of them again.
    furthest: usize,
    /// Hears of each byte that comes for the first time.
    progress: Progress,
}

/// What one try asks for: the bytes of the part that do not count yet. It goes with the try, down to our own HTTP client.
#[derive(Clone)]
pub(super) struct Missing {
    pub(super) part: FilePart,
    arrived: Arrived,
    /// The number of the try.
    this_try: u64,
}

/// They are the program's data, so nothing prints them.
impl fmt::Debug for Arrived {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("Arrived").finish_non_exhaustive()
    }
}

impl Arrived {
    /// None yet, of a part with so many.
    pub(super) fn none_of(most: u64, progress: Progress) -> Self {
        Self(Arc::new(Mutex::new(Bytes {
            held: Vec::new(),
            most,
            before_this_try: 0,
            this_try: 0,
            is_whole: false,
            furthest: 0,
            progress,
        })))
    }

    /// Nothing can panic while it is locked, so it is never poisoned. No try waits while it holds the lock.
    fn bytes(&self) -> MutexGuard<'_, Bytes> {
        self.0.lock().unwrap_or_else(PoisonError::into_inner)
    }

    /// A try begins. It asks for what is missing of this part.
    pub(super) fn missing_of(&self, part: &FilePart) -> Missing {
        let mut bytes = self.bytes();
        bytes.leaves_what_counts();
        bytes.before_this_try = bytes.held.len();
        bytes.this_try = bytes.this_try.saturating_add(1);
        let there = u64::try_from(bytes.held.len()).unwrap_or(u64::MAX);
        Missing {
            part: FilePart {
                first: part.first.saturating_add(there),
                length: part.length.saturating_sub(there),
                ..part.clone()
            },
            arrived: self.clone(),
            this_try: bytes.this_try,
        }
    }

    /// The whole part, once. `None` as long as it is not there, or its last answer has not ended.
    pub(super) fn takes_whole(&self) -> Option<Vec<u8>> {
        let mut bytes = self.bytes();
        std::mem::take(&mut bytes.is_whole).then(|| std::mem::take(&mut bytes.held))
    }

    /// The bytes that count, from the beginning of the part, if the request has ended without the whole of it.
    pub(super) fn takes_what_counts(&self) -> Vec<u8> {
        let mut bytes = self.bytes();
        bytes.leaves_what_counts();
        std::mem::take(&mut bytes.held)
    }
}

impl Missing {
    /// Takes in the next bytes of the answer. If there are too many, the answer is wrong, and none of its bytes count. Those of earlier tries stay.
    ///
    /// Only the present try adds bytes. An older one that still ran would put its own in the wrong place.
    pub(super) fn add(&self, piece: &[u8]) -> Result<(), Unusable> {
        let mut bytes = self.arrived.bytes();
        if bytes.this_try != self.this_try {
            return Err(Unusable::Unexpected);
        }
        let most = usize::try_from(bytes.most).map_err(|_| Unusable::NoMemory)?;
        if piece.len() > most.saturating_sub(bytes.held.len()) {
            let before = bytes.before_this_try;
            bytes.held.truncate(before);
            return Err(Unusable::Unexpected);
        }
        let needed = bytes.held.len().saturating_add(piece.len());
        if needed > bytes.held.capacity() {
            // By what has come, and never by what the answer says of its length.
            let more = room(needed, most).saturating_sub(bytes.held.len());
            bytes
                .held
                .try_reserve_exact(more)
                .map_err(|_| Unusable::NoMemory)?;
        }
        bytes.held.extend_from_slice(piece);
        if bytes.held.len() > bytes.furthest {
            bytes.furthest = bytes.held.len();
            bytes.progress.is_made();
        }
        Ok(())
    }

    /// The answer is over. Says whether the whole part is there.
    pub(super) fn answer_is_over(&self) -> bool {
        let mut bytes = self.arrived.bytes();
        if bytes.this_try != self.this_try {
            return false;
        }
        bytes.is_whole = bytes.has_all();
        bytes.is_whole
    }
}

impl Bytes {
    fn has_all(&self) -> bool {
        u64::try_from(self.held.len()).is_ok_and(|there| there == self.most)
    }

    /// Until an answer has ended, it can still bring a byte too many and be wrong. So the last byte of the part counts only then.
    fn leaves_what_counts(&mut self) {
        if self.has_all() && !self.is_whole {
            self.held.pop();
        }
    }
}
