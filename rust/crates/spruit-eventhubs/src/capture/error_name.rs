//! What an error keeps of a file's name (CAP-33, decision 0112).

use std::fmt;

use super::format_error::without_secrets;
use crate::read_error::ReadError;

/// In bytes of UTF-8. A longer name is in no error's field.
const MOST_IN_FIELD: usize = 100_000;

/// In bytes of UTF-8. The `...` does not count.
const MOST_IN_TEXT: usize = 1024;

/// A file's name in an error. A program gets it whole or not at all. As text, it is cut if it is long, and `Debug` counts as text.
#[derive(Clone, PartialEq, Eq)]
pub(crate) struct ErrorName {
    /// The name. If that is too long for the field, only its beginning, for the text.
    kept: String,
    is_whole: bool,
}

impl ErrorName {
    /// Takes out what could be a secret, and then looks at the length of what is left. `None` if no name may be shown.
    pub(crate) fn of(name: &str) -> Option<Self> {
        let (kept, is_whole) = judged(name)?;
        Some(Self {
            kept: kept.to_owned(),
            is_whole,
        })
    }

    /// The same, for a list of names. Together they can be large.
    ///
    /// # Errors
    ///
    /// [`ReadError::OutOfMemory`] if there is no room for it.
    pub(crate) fn copied(name: &str) -> Result<Option<Self>, ReadError> {
        let Some((beginning, is_whole)) = judged(name) else {
            return Ok(None);
        };
        let mut kept = String::new();
        kept.try_reserve_exact(beginning.len())
            .map_err(|_| ReadError::OutOfMemory)?;
        kept.push_str(beginning);
        Ok(Some(Self { kept, is_whole }))
    }

    /// The whole name for a program, or `None` if it is too long. It is never a part of a long one.
    pub(crate) fn field(&self) -> Option<&str> {
        self.is_whole.then_some(self.kept.as_str())
    }
}

/// What is kept of a name, and whether that is all that may be shown of it.
fn judged(name: &str) -> Option<(&str, bool)> {
    let safe = without_secrets(name)?;
    Some(if safe.len() <= MOST_IN_FIELD {
        (safe, true)
    } else {
        (beginning_of(safe), false)
    })
}

/// As many whole characters as fit into the text.
fn beginning_of(name: &str) -> &str {
    (0..=MOST_IN_TEXT)
        .rev()
        .find_map(|end| name.get(..end))
        .unwrap_or_default()
}

/// The name, or how a long one begins and `...`.
impl fmt::Display for ErrorName {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        if self.is_whole && self.kept.len() <= MOST_IN_TEXT {
            f.write_str(&self.kept)
        } else {
            write!(f, "{}...", beginning_of(&self.kept))
        }
    }
}

impl fmt::Debug for ErrorName {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        fmt::Debug::fmt(&self.to_string(), f)
    }
}
