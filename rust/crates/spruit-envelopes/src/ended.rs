//! What the first event of a run says about earlier ones: the reading of `spruitended` (ENV-4). Only the check for missing events goes by it.

use crate::RunName;
use crate::digits;
use crate::span::Span;

/// The length in bytes of the longest text in this form. The other rules refuse a longer one too. This only saves the work.
const LONGEST: usize = 5_708;

/// The first part, if every run that ended is named.
pub(crate) const ALL: &str = "all";

/// The first part, if more runs ended than are named.
pub(crate) const MORE: &str = "more";

/// How many runs it can name.
pub(crate) const RUNS: usize = 8;

/// How many ranges a run can have.
const RANGES: usize = 16;

/// A text that has the form of ENV-4. It is the event's own, and no copy.
///
/// It has no `Debug`, since a log should not get a text of an event.
#[derive(Clone, Copy)]
pub(crate) struct Statement<'e>(&'e str);

impl<'e> Statement<'e> {
    /// The statement of an event of the run `own`, if the text has the form.
    pub(crate) fn from_text(text: &'e str, own: RunName) -> Option<Self> {
        let mut parts = if_short_enough(text)?.split(';');
        if !matches!(parts.next(), Some(ALL | MORE)) {
            return None;
        }
        let mut named = [None; RUNS];
        for part in parts {
            let run = EndedRun::from_text(part)?.run;
            if run == own || named.contains(&Some(run)) {
                return None;
            }
            // There is no place for a ninth run.
            let free = named.iter_mut().find(|place| place.is_none())?;
            *free = Some(run);
        }
        let is_any_named = named.iter().any(Option::is_some);
        is_any_named.then_some(Self(text))
    }

    /// Whether more runs ended than are named.
    pub(crate) fn has_more(self) -> bool {
        self.0.split(';').next() == Some(MORE)
    }

    /// The runs that are named, in the order in which they ended.
    pub(crate) fn runs(self) -> impl Iterator<Item = EndedRun<'e>> {
        // Each part has its form, so none ends this early.
        self.0.split(';').skip(1).map_while(EndedRun::from_text)
    }
}

/// The text, unless it is longer than any in this form.
fn if_short_enough(text: &str) -> Option<&str> {
    (text.len() <= LONGEST).then_some(text)
}

/// What a statement says about one run.
pub(crate) struct EndedRun<'e> {
    pub(crate) run: RunName,
    /// Up to which number everything was confirmed, or 0.
    pub(crate) confirmed: i64,
    /// The last number that was used, from 1 on. It is not below `confirmed`.
    pub(crate) last: i64,
    /// The text of the ranges, if there are any.
    ranges: Option<&'e str>,
}

impl<'e> EndedRun<'e> {
    /// The run that a part names, if the part has its form: the name, the confirmed number, the last number, and the ranges.
    fn from_text(part: &'e str) -> Option<Self> {
        let mut entries = part.splitn(4, ',');
        let ended = Self {
            run: RunName::from_text(entries.next()?)?,
            confirmed: digits::plain(entries.next()?)?,
            last: digits::plain(entries.next()?)?,
            ranges: entries.next(),
        };
        ended.are_its_numbers_in_order().then_some(ended)
    }

    /// The numbers whose fate the sender doesn't know, from the lowest range to the highest. At least one number lies between two of them.
    pub(crate) fn uncertain(&self) -> impl Iterator<Item = Span> + use<'e> {
        // Each range has its form, so none ends this early.
        self.range_texts().map_while(range_of)
    }

    fn range_texts(&self) -> impl Iterator<Item = &'e str> + use<'e> {
        self.ranges.into_iter().flat_map(|ranges| ranges.split(','))
    }

    fn are_its_numbers_in_order(&self) -> bool {
        if self.last < 1 {
            return false;
        }
        let mut before = self.confirmed;
        for (index, range) in self.range_texts().enumerate() {
            let Some(Span { first, last }) = range_of(range) else {
                return false;
            };
            // No number here is negative, so this can't overflow.
            let step = first.saturating_sub(before);
            // The first range begins right behind the confirmed number. Before each other one, at least one number is left out.
            let is_in_place = if index == 0 { step == 1 } else { step > 1 };
            if index >= RANGES || !is_in_place || last > self.last {
                return false;
            }
            before = last;
        }
        // A range always moves this place, so there was none if it hasn't moved. Then every number has to be confirmed. This also refuses
        // a confirmed number above the last one, since no range fits behind it.
        let has_no_range = before == self.confirmed;
        !has_no_range || self.confirmed == self.last
    }
}

/// The numbers of a range, if its text has the form.
fn range_of(text: &str) -> Option<Span> {
    let (first, last) = text.split_once('-')?;
    Span::new(digits::plain(first)?, digits::plain(last)?)
}

#[cfg(test)]
#[allow(
    clippy::unwrap_used,
    clippy::arithmetic_side_effects,
    reason = "a test reports failure by panicking"
)]
mod tests;
