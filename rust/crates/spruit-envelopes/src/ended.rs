//! The form of `spruitended`, which says how earlier runs ended (ENV-4). The program doesn't get what it says yet.

use crate::RunName;
use crate::digits;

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

/// Whether a text has the form of ENV-4, in an event of the run `own`.
pub(crate) fn has_its_form(text: &str, own: RunName) -> bool {
    let Some(text) = if_short_enough(text) else {
        return false;
    };
    let mut parts = text.split(';');
    if !matches!(parts.next(), Some(ALL | MORE)) {
        return false;
    }
    let mut named = [None; RUNS];
    for part in parts {
        let Some(run) = run_of(part) else {
            return false;
        };
        if run == own || named.contains(&Some(run)) {
            return false;
        }
        // There is no place for a ninth run.
        let Some(free) = named.iter_mut().find(|place| place.is_none()) else {
            return false;
        };
        *free = Some(run);
    }
    named.iter().any(Option::is_some)
}

/// The text, unless it is longer than any in this form.
fn if_short_enough(text: &str) -> Option<&str> {
    (text.len() <= LONGEST).then_some(text)
}

/// The run that a part names, if the part has its form: the name, the confirmed number, the last number, and the ranges.
fn run_of(part: &str) -> Option<RunName> {
    let mut entries = part.split(',');
    let run = RunName::from_text(entries.next()?)?;
    let confirmed = digits::plain(entries.next()?)?;
    let last = digits::plain(entries.next()?)?;
    if last < 1 {
        return None;
    }
    let mut before = confirmed;
    for (index, range) in entries.enumerate() {
        if index >= RANGES {
            return None;
        }
        let (start, end) = range.split_once('-')?;
        let (start, end) = (digits::plain(start)?, digits::plain(end)?);
        let step = start.checked_sub(before)?;
        // The first range begins right behind the confirmed number. Before each other one, at least one number is left out.
        let is_in_place = if index == 0 { step == 1 } else { step > 1 };
        if !is_in_place || end < start || end > last {
            return None;
        }
        before = end;
    }
    // A range always moves this place, so there was none if it hasn't moved. Then every number has to be confirmed. This also refuses
    // a confirmed number above the last one, since no range fits behind it.
    let has_no_range = before == confirmed;
    if has_no_range && confirmed != last {
        return None;
    }
    Some(run)
}

#[cfg(test)]
#[allow(
    clippy::unwrap_used,
    clippy::arithmetic_side_effects,
    reason = "a test reports failure by panicking"
)]
mod tests;
