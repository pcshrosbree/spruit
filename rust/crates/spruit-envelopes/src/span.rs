//! Numbers in a row.

/// All numbers from the first to the last one. It stays a pair, whatever it covers: that can be nine quintillion numbers.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct Span {
    pub(crate) first: i64,
    /// It is never below `first`.
    pub(crate) last: i64,
}

impl Span {
    /// `None` if there is no number from the first to the last one.
    pub(crate) fn new(first: i64, last: i64) -> Option<Self> {
        (first <= last).then_some(Self { first, last })
    }

    pub(crate) fn contains(self, number: i64) -> bool {
        self.first <= number && number <= self.last
    }

    /// What is left below a number of the span, and what is left above it.
    pub(crate) fn without(self, number: i64) -> (Option<Self>, Option<Self>) {
        // Neither step can leave the numbers of 64 bits: one is taken only above the first number, and the other only below the last.
        let below = (number > self.first).then(|| Self {
            last: number.saturating_sub(1),
            ..self
        });
        let above = (number < self.last).then(|| Self {
            first: number.saturating_add(1),
            ..self
        });
        (below, above)
    }
}
