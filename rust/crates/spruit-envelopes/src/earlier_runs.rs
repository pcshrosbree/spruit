//! What the first event of a run says about earlier ones: the text of `spruitended` (ENV-4). [`ended`](crate::ended) reads it.

use crate::RunName;
use crate::ended::{ALL, MORE, RUNS};

/// A run that has ended, as the writer knows it.
///
/// Its uncertain numbers are always one stretch, up to the last one: a run ends with the first batch or closing event whose fate isn't known.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct EarlierRun {
    pub(crate) run: RunName,
    /// Up to which number everything was confirmed, or 0.
    pub(crate) confirmed: i64,
    /// The last number that was used, from 1 on. It is not below `confirmed`.
    pub(crate) last: i64,
}

/// Whether other runs ended before those that a writer remembers.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Before {
    Nothing,
    More,
}

/// The text of `spruitended` that names these runs, which stand in the order in which they ended. `None` if there are none.
///
/// If there are more than eight, it names the latest eight, and says that there were more. It allocates, so a
/// writer calls it once for each run and not for each event.
pub(crate) fn text(runs: &[EarlierRun], before: Before) -> Option<String> {
    if runs.is_empty() {
        return None;
    }
    let named = runs.last_chunk::<RUNS>().map_or(runs, |latest| latest);
    let are_all = before == Before::Nothing && named.len() == runs.len();
    let mut text = String::from(if are_all { ALL } else { MORE });
    for EarlierRun {
        run,
        confirmed,
        last,
    } in named
    {
        text.push_str(&format!(";{run},{confirmed},{last}"));
        if confirmed < last {
            // Below another number, so there is a next one.
            let start = confirmed.saturating_add(1);
            text.push_str(&format!(",{start}-{last}"));
        }
    }
    Some(text)
}

#[cfg(test)]
#[allow(clippy::unwrap_used, reason = "a test reports failure by panicking")]
mod tests;
