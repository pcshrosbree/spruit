//! Which entries of a listing are a partition's files, and which of them storage has to be asked about.

use std::collections::{BTreeMap, BTreeSet};

use super::partition_names::{FileName, NameKind, PartitionNames};

/// The entries of one listing, over all its pages. A listing shows a folder like a file without a byte, so whoever uses this asks storage
/// about each name in doubt, and says here which ones are folders.
pub(crate) struct Listing<'n> {
    names: PartitionNames,
    entries: Vec<Entry<'n>>,
    /// How many entries have come, also those with other names.
    count: usize,
    folders: BTreeSet<&'n str>,
}

/// An entry with the name of a file of the partition.
struct Entry<'n> {
    file: FileName<'n>,
    place: usize,
    can_be_a_folder: bool,
}

impl<'n> Listing<'n> {
    pub(crate) const fn new(names: PartitionNames) -> Self {
        Self {
            names,
            entries: Vec::new(),
            count: 0,
            folders: BTreeSet::new(),
        }
    }

    /// Takes the next entry, and says what its name is.
    pub(crate) fn add(&mut self, name: &'n str, length: Option<u64>) -> NameKind<'n> {
        let place = self.count;
        self.count = self.count.saturating_add(1);
        let kind = self.names.judge(name);
        let NameKind::File(file) = kind else {
            return kind;
        };
        // A greater length shows that it is a file. A listing may leave the length out (decision 0122, point 2).
        let can_be_a_folder = length.is_none_or(|length| length == 0);
        self.entries.push(Entry {
            file,
            place,
            can_be_a_folder,
        });
        kind
    }

    /// The names of which storage has to be asked whether they are a folder, each once. The answer holds for all entries of the name that could be one. If the last
    /// entry has a length above 0, it is a file and counts, whatever stands before it, and nobody has to ask.
    pub(crate) fn in_doubt(&self) -> Vec<&'n str> {
        let entries = self.entries.iter();
        let last: BTreeMap<_, _> = entries
            .map(|entry| (entry.file.name, entry.can_be_a_folder))
            .collect();
        let in_doubt = last
            .into_iter()
            .filter(|(_, can_be_a_folder)| *can_be_a_folder);
        in_doubt.map(|(name, _)| name).collect()
    }

    /// Storage has said that this name is a folder.
    pub(crate) fn is_a_folder(&mut self, name: &'n str) {
        self.folders.insert(name);
    }

    /// The partition's files in the order in which they are read, each name once, with the place of its entry in the listing, counted from
    /// zero.
    #[cfg(test)]
    pub(crate) fn files(&self) -> Vec<(&'n str, usize)> {
        let files = self.files_in_order().into_iter();
        files.map(|(file, place)| (file.name, place)).collect()
    }

    /// The same with what is known of each name.
    pub(crate) fn files_in_order(&self) -> Vec<(FileName<'n>, usize)> {
        // Folders go out first. Otherwise one that is listed last would take the place of a file.
        let files = self
            .entries
            .iter()
            .filter(|entry| !(entry.can_be_a_folder && self.folders.contains(entry.file.name)));
        // Two entries have the same place in the order only if they have the same name. Then the last one counts (decision 0108, point 4).
        let by_order: BTreeMap<_, _> = files
            .map(|entry| (entry.file.order(), (entry.file, entry.place)))
            .collect();
        by_order.into_values().collect()
    }
}
