//! Which files of a later list a read still has to read (decisions 0070, point 12, and 0083, points 5 to 8).
//!
//! It is told each list, whole and in the order of the files, and asks nobody.

use std::cmp::Ordering;
use std::collections::TryReserveError;

use crate::names::partition_names::FileOrder;

/// Which version of a file a list names. Storage gives each version an ETag of its own (decision 0070, point 4).
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct FileVersion {
    pub(crate) etag: Option<Box<str>>,
    pub(crate) length: Option<u64>,
}

/// A file as a list has it. `F` is what else it takes to fetch it.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct FileInTheList<F> {
    /// No other file of the partition has it.
    pub(crate) order: FileOrder,
    pub(crate) version: FileVersion,
    pub(crate) file: F,
}

/// Up to where the read has come.
#[derive(Debug, Clone, PartialEq, Eq)]
enum Boundary {
    /// The last event that came out was in this file.
    GaveAnEvent {
        file: FileOrder,
        /// Another version of it has been listed, and that counts once.
        has_changed: bool,
    },
    /// Nothing has come out yet. The event of the checkpoint is in this file, and the read goes on behind it.
    HasTheCheckpointsEvent(FileOrder),
}

/// The files of the last list, and how far the read is in them.
#[derive(Debug)]
pub(crate) struct KnownFiles<F> {
    /// In their order.
    files: Vec<FileInTheList<F>>,
    boundary: Option<Boundary>,
    stay_out: usize,
}

/// Why a read can't go on with a later list.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) enum NoNewFiles {
    /// This file has the checkpoint's event. It has another version now, and the read has given nothing yet. It could hold events that the read hasn't seen.
    HasChanged(FileOrder),
    NoMemory(TryReserveError),
}

impl<F> KnownFiles<F> {
    /// The files that the read began with.
    pub(crate) fn of(list: Vec<FileInTheList<F>>) -> Self {
        Self {
            files: list,
            boundary: None,
            stay_out: 0,
        }
    }

    /// The last list.
    pub(crate) fn files(&self) -> &[FileInTheList<F>] {
        &self.files
    }

    /// The file with this place in the last list.
    pub(crate) fn file(&self, place: usize) -> Option<&FileOrder> {
        self.files.get(place).map(|file| &file.order)
    }

    /// The read has given an event out of this file.
    pub(crate) fn gave_an_event(&mut self, file: FileOrder) {
        if !matches!(&self.boundary, Some(Boundary::GaveAnEvent { file: last, .. }) if *last == file)
        {
            self.boundary = Some(Boundary::GaveAnEvent {
                file,
                has_changed: false,
            });
        }
    }

    /// The read goes on behind the checkpoint's event, which is in this file, and has given nothing.
    pub(crate) fn has_the_checkpoints_event(&mut self, file: FileOrder) {
        self.boundary = Some(Boundary::HasTheCheckpointsEvent(file));
    }

    /// So many files or versions of files have stayed out: they stand before the last event that came out, or are the file that gave it. The program is to be
    /// warned of them.
    pub(crate) fn stay_out(&self) -> usize {
        self.stay_out
    }

    /// The places in this list of the files that are to be read, in their order. From here on, it is the last list.
    ///
    /// # Errors
    ///
    /// The read can't go on.
    pub(crate) fn new_ones(
        &mut self,
        list: Vec<FileInTheList<F>>,
    ) -> Result<Vec<usize>, NoNewFiles> {
        // Both lists are in order, so they are compared side by side. At most these two are in memory together.
        let mut before = self.files.iter().peekable();
        let mut new = Vec::new();
        for (place, file) in list.iter().enumerate() {
            while before.next_if(|before| before.order < file.order).is_some() {}
            let is_known = before
                .peek()
                .is_some_and(|before| before.order == file.order && before.version == file.version);
            if is_known {
                continue;
            }
            let is_to_be_read = match &mut self.boundary {
                None => true,
                Some(Boundary::HasTheCheckpointsEvent(own)) => match file.order.cmp(own) {
                    // The search has come past it, and isn't made again (ITEM-19).
                    Ordering::Less => {
                        self.stay_out = self.stay_out.saturating_add(1);
                        false
                    }
                    Ordering::Equal => return Err(NoNewFiles::HasChanged(file.order.clone())),
                    Ordering::Greater => true,
                },
                Some(Boundary::GaveAnEvent {
                    file: last,
                    has_changed,
                }) => match file.order.cmp(last) {
                    // Its events could come out of order.
                    Ordering::Less => {
                        self.stay_out = self.stay_out.saturating_add(1);
                        false
                    }
                    Ordering::Equal => {
                        let is_the_first_time = !std::mem::replace(has_changed, true);
                        self.stay_out = self.stay_out.saturating_add(is_the_first_time.into());
                        false
                    }
                    Ordering::Greater => true,
                },
            };
            if is_to_be_read {
                new.try_reserve(1).map_err(NoNewFiles::NoMemory)?;
                new.push(place);
            }
        }
        self.files = list;
        Ok(new)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A file of this second, in this version. What it takes to fetch it are these two.
    fn file(second: u64, version: u64) -> FileInTheList<String> {
        FileInTheList {
            order: FileOrder::of_a_second(second),
            version: FileVersion {
                etag: Some(format!("0x{version}").into()),
                length: Some(508),
            },
            file: format!("{second}v{version}"),
        }
    }

    fn list(files: &[(u64, u64)]) -> Vec<FileInTheList<String>> {
        let files = files.iter();
        files
            .map(|(second, version)| file(*second, *version))
            .collect()
    }

    /// What is new in this list.
    fn new_of(known: &mut KnownFiles<String>, files: &[(u64, u64)]) -> Vec<String> {
        let new = known.new_ones(list(files)).unwrap();
        let new = new
            .iter()
            .map(|place| known.files().get(*place).unwrap().file.clone());
        new.collect()
    }

    fn after_an_event_of(second: u64, files: &[(u64, u64)]) -> KnownFiles<String> {
        let mut known = KnownFiles::of(list(files));
        known.gave_an_event(FileOrder::of_a_second(second));
        known
    }

    #[test]
    fn what_stands_behind_the_last_file_is_read_in_its_order() {
        let mut known = after_an_event_of(2, &[(1, 0), (2, 0)]);
        let new = new_of(&mut known, &[(1, 0), (2, 0), (3, 0), (4, 0)]);
        assert_eq!(new, ["3v0", "4v0"]);
        assert_eq!(known.stay_out(), 0);
    }

    /// As an empty file, which leaves the boundary where it is.
    #[test]
    fn a_file_is_new_only_once() {
        let mut known = after_an_event_of(2, &[(2, 0)]);
        assert_eq!(new_of(&mut known, &[(2, 0), (3, 0)]), ["3v0"]);
        let nothing: [&str; 0] = [];
        assert_eq!(new_of(&mut known, &[(2, 0), (3, 0)]), nothing);
        // In another version, it is another one.
        assert_eq!(new_of(&mut known, &[(2, 0), (3, 1)]), ["3v1"]);
        assert_eq!(known.stay_out(), 0);
    }

    #[test]
    fn another_length_alone_is_another_version() {
        let mut known = after_an_event_of(2, &[(3, 0)]);
        let mut longer = file(3, 0);
        longer.version.length = Some(509);
        assert_eq!(known.new_ones(vec![longer]), Ok(vec![0]));
    }

    #[test]
    fn a_file_before_the_last_one_stays_out_and_counts_once() {
        let mut known = after_an_event_of(3, &[(1, 0), (3, 0)]);
        for _ in 0..2 {
            let new = known.new_ones(list(&[(1, 0), (2, 0), (3, 0)]));
            assert_eq!(new, Ok(Vec::new()));
            assert_eq!(known.stay_out(), 1);
        }
    }

    #[test]
    fn other_versions_of_the_last_file_stay_out_and_count_once() {
        let mut known = after_an_event_of(3, &[(3, 0)]);
        for version in 1..4 {
            assert_eq!(known.new_ones(list(&[(3, version)])), Ok(Vec::new()));
            // More events of the same file change nothing.
            known.gave_an_event(FileOrder::of_a_second(3));
            assert_eq!(known.stay_out(), 1);
        }
        // Once another file is the last one, a change of that one counts again.
        assert_eq!(new_of(&mut known, &[(3, 3), (4, 0)]), ["4v0"]);
        known.gave_an_event(FileOrder::of_a_second(4));
        assert_eq!(known.new_ones(list(&[(3, 3), (4, 1)])), Ok(Vec::new()));
        assert_eq!(known.stay_out(), 2);
    }

    #[test]
    fn a_file_that_has_gone_says_nothing() {
        let mut known = after_an_event_of(2, &[(1, 0), (2, 0)]);
        assert_eq!(new_of(&mut known, &[(3, 0)]), ["3v0"]);
        assert_eq!(known.stay_out(), 0);
    }

    #[test]
    fn behind_a_checkpoint_only_later_files_are_read() {
        let mut known = KnownFiles::of(list(&[(2, 0)]));
        known.has_the_checkpoints_event(FileOrder::of_a_second(2));
        let new = new_of(&mut known, &[(1, 0), (2, 0), (3, 0)]);
        assert_eq!(new, ["3v0"]);
        assert_eq!(known.stay_out(), 1);
    }

    #[test]
    fn a_change_of_the_checkpoints_own_file_ends_the_read_until_an_event_has_come_out() {
        let mut known = KnownFiles::of(list(&[(2, 0)]));
        known.has_the_checkpoints_event(FileOrder::of_a_second(2));
        assert_eq!(
            known.new_ones(list(&[(2, 1)])),
            Err(NoNewFiles::HasChanged(FileOrder::of_a_second(2)))
        );

        known.gave_an_event(FileOrder::of_a_second(2));
        assert_eq!(known.new_ones(list(&[(2, 2)])), Ok(Vec::new()));
        assert_eq!(known.stay_out(), 1);
    }

    /// The files of a list have given no event, and no checkpoint is in them.
    #[test]
    fn before_all_that_each_new_file_is_read() {
        let mut known = KnownFiles::of(list(&[(2, 0)]));
        let new = new_of(&mut known, &[(1, 0), (2, 0), (3, 0)]);
        assert_eq!(new, ["1v0", "3v0"]);
    }
}
