//! Which entries of a listing are a partition's files, and which of them storage has to be asked about.
//!
//! A listing can have ten million of them. So no name is kept: each is made anew from the file's place when somebody needs it.

use std::cmp::Reverse;
use std::collections::TryReserveError;
use std::sync::Arc;

use super::partition_names::{FileOrder, NameKind, PartitionNames};

/// The entries of one listing, over all its pages, as they come. `T` is what the caller keeps of each.
pub(crate) struct Listing<T> {
    names: Arc<PartitionNames>,
    entries: Vec<Entry<T>>,
}

/// An entry with the name of a file of the partition.
struct Entry<T> {
    order: FileOrder,
    /// Among these entries, from the first one that came.
    came: u32,
    state: State,
    file: T,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum State {
    IsAFile,
    /// A listing shows a folder like a file without a byte. It may also leave the length out (decision 0122, point 2).
    CanBeAFolder,
    /// It doesn't count.
    IsOut,
}

/// The same entries in the order of the files. Of each name there is the last entry. If that one can be a folder, the last one that can't comes right behind it, if there
/// is one, and counts if it is.
pub(crate) struct FilesInOrder<T> {
    names: Arc<PartitionNames>,
    entries: Vec<Entry<T>>,
    /// All in front of this are settled.
    settled: usize,
}

impl<T> Listing<T> {
    pub(crate) const fn new(names: Arc<PartitionNames>) -> Self {
        Self {
            names,
            entries: Vec::new(),
        }
    }

    /// Takes the next entry, and says what its name is. `file` is asked for only if that is a file of the partition.
    ///
    /// # Errors
    ///
    /// There is no memory for it.
    pub(crate) fn add<'n>(
        &mut self,
        name: &'n str,
        length: Option<u64>,
        file: impl FnOnce() -> T,
    ) -> Result<NameKind<'n>, TryReserveError> {
        let kind = self.names.judge(name);
        let NameKind::File(found) = kind else {
            return Ok(kind);
        };
        self.entries.try_reserve(1)?;
        self.entries.push(Entry {
            order: FileOrder::of(found)?,
            came: u32::try_from(self.entries.len()).unwrap_or(u32::MAX),
            // A length above 0 shows that it is a file.
            state: if length.is_none_or(|length| length == 0) {
                State::CanBeAFolder
            } else {
                State::IsAFile
            },
            file: file(),
        });
        Ok(kind)
    }

    /// So many entries have the name of a file of the partition. A name counts each time that it comes.
    pub(crate) fn len(&self) -> usize {
        self.entries.len()
    }

    /// The listing is whole. Two entries have the same place only if they have the same name, and then the last one counts (decision 0108, point 4).
    pub(crate) fn in_order(mut self) -> FilesInOrder<T> {
        // The last one comes first. This needs no other memory.
        (self.entries).sort_unstable_by(|one, other| {
            (&one.order, Reverse(one.came)).cmp(&(&other.order, Reverse(other.came)))
        });
        self.entries.dedup_by(|older, kept| {
            // The answer for the last entry holds for all entries of the name that could be a folder, so one of them is enough.
            older.order == kept.order
                && (kept.state == State::IsAFile || older.state == State::CanBeAFolder)
        });
        FilesInOrder {
            names: self.names,
            entries: self.entries,
            settled: 0,
        }
    }
}

impl<T> FilesInOrder<T> {
    /// The next name of which storage has to be asked whether it is a folder, each once. If the last entry of a name has a length above 0, it is a file and counts, whatever
    /// stands before it, and nobody has to ask. [`Self::is_a_folder`] or [`Self::is_a_file`] has to follow.
    ///
    /// # Errors
    ///
    /// There is no memory for the name.
    pub(crate) fn next_in_doubt(&mut self) -> Result<Option<String>, TryReserveError> {
        let rest = self.entries.get(self.settled..).unwrap_or_default();
        let next = rest
            .iter()
            .position(|entry| entry.state == State::CanBeAFolder);
        self.settled = self.settled.saturating_add(next.unwrap_or(rest.len()));
        let entry = self.entries.get(self.settled);
        entry
            .map(|entry| self.names.name_of(&entry.order))
            .transpose()
    }

    /// Storage has said that the name asked about last is a folder. An entry of it with a length is a file all the same.
    pub(crate) fn is_a_folder(&mut self) {
        if let Some(entry) = self.entries.get_mut(self.settled) {
            entry.state = State::IsOut;
        }
        self.settled = self.settled.saturating_add(1);
    }

    /// Storage has said that it is a file, or that nobody can have it. This is what the caller keeps of it.
    pub(crate) fn is_a_file(&mut self) -> Option<&mut T> {
        let (_, rest) = self.entries.split_at_mut_checked(self.settled)?;
        let (entry, behind) = rest.split_first_mut()?;
        entry.state = State::IsAFile;
        if let Some(older) = behind.first_mut()
            && older.order == entry.order
        {
            older.state = State::IsOut;
        }
        self.settled = self.settled.saturating_add(1);
        Some(&mut entry.file)
    }

    /// The partition's files in the order in which they are read, each once. Each name in doubt has been settled before.
    pub(crate) fn files(self) -> impl Iterator<Item = (FileOrder, T)> {
        let files = self.entries.into_iter();
        files
            .filter(|entry| entry.state != State::IsOut)
            .map(|entry| (entry.order, entry.file))
    }
}
