//! Which file of a container a request is about.

/// The name of an entry that an address can mean. A request about an entry takes this and no plain name.
///
/// Without the check, the library would ask about another file for some names: it leaves out a tab and the end of a line, and the whole
/// name if it is `.` or `..`. The other names that are refused here are so by the rules for a name format: every other control
/// character (decision 0122, point 1), and `.` or `..` between slashes, which an address with plain slashes would lose (decision 0111,
/// point 7).
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct EntryAddress {
    name: String,
}

impl EntryAddress {
    /// `None` if no address means this name. Whoever asks must not pass over the entry in silence.
    pub(crate) fn of(name: &str) -> Option<Self> {
        let can_be_meant = !name.is_empty()
            && !name.contains(char::is_control)
            && name.split('/').all(|part| !matches!(part, "." | ".."));
        can_be_meant.then(|| Self {
            name: name.to_owned(),
        })
    }

    pub(super) fn name(&self) -> &str {
        &self.name
    }
}
