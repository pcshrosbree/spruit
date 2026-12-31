//! Which files of a later list a read still has to read (decisions 0070, point 12, and 0083, points 5 to 8).
//!
//! It is told each list, whole and in the order of the files, and asks nobody.

use std::cmp::Ordering;
use std::collections::BTreeMap;

use crate::names::partition_names::FileOrder;

/// Which version of a file a list names. Storage gives each version an ETag of its own (decision 0070, point 4).
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct FileVersion {
    pub(crate) etag: Option<String>,
    pub(crate) length: Option<u64>,
}

/// A file as a list has it. `F` is what it takes to fetch it.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct FileInTheList<F> {
    pub(crate) name: String,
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
#[derive(Debug, Default)]
pub(crate) struct KnownFiles {
    files: BTreeMap<FileOrder, FileVersion>,
    boundary: Option<Boundary>,
    stay_out: usize,
}

/// The file with the checkpoint's event has another version now, and the read has given nothing yet. It could hold events that the read hasn't seen.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct HasChanged {
    pub(crate) name: String,
}

impl KnownFiles {
    /// The files that the read began with.
    pub(crate) fn of<F>(list: &[FileInTheList<F>]) -> Self {
        Self {
            files: known(list),
            ..Self::default()
        }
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

    /// The files that are to be read, in their order. From here on, this list is the last one.
    ///
    /// # Errors
    ///
    /// The read can't go on.
    pub(crate) fn new_ones<F>(
        &mut self,
        list: Vec<FileInTheList<F>>,
    ) -> Result<Vec<FileInTheList<F>>, HasChanged> {
        let before = std::mem::replace(&mut self.files, known(&list));
        let mut new = Vec::new();
        for file in list {
            if before.get(&file.order) == Some(&file.version) {
                continue;
            }
            match &mut self.boundary {
                None => new.push(file),
                Some(Boundary::HasTheCheckpointsEvent(own)) => match file.order.cmp(own) {
                    // The search has come past it, and isn't made again (ITEM-19).
                    Ordering::Less => self.stay_out = self.stay_out.saturating_add(1),
                    Ordering::Equal => return Err(HasChanged { name: file.name }),
                    Ordering::Greater => new.push(file),
                },
                Some(Boundary::GaveAnEvent {
                    file: last,
                    has_changed,
                }) => match file.order.cmp(last) {
                    // Its events could come out of order.
                    Ordering::Less => self.stay_out = self.stay_out.saturating_add(1),
                    Ordering::Equal => {
                        let is_the_first_time = !std::mem::replace(has_changed, true);
                        self.stay_out = self.stay_out.saturating_add(is_the_first_time.into());
                    }
                    Ordering::Greater => new.push(file),
                },
            }
        }
        Ok(new)
    }
}

fn known<F>(list: &[FileInTheList<F>]) -> BTreeMap<FileOrder, FileVersion> {
    // clone: the list goes on to be fetched, and the next one is compared with this.
    let files = list.iter();
    files
        .map(|file| (file.order.clone(), file.version.clone()))
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A file of this second, in this version. What it takes to fetch it are these two.
    fn file(second: u64, version: u64) -> FileInTheList<String> {
        FileInTheList {
            name: format!("{second}.avro"),
            order: FileOrder::of_a_second(second),
            version: FileVersion {
                etag: Some(format!("0x{version}")),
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

    fn names(new: Result<Vec<FileInTheList<String>>, HasChanged>) -> Vec<String> {
        let files = new.into_iter().flatten();
        files.map(|file| file.file).collect()
    }

    fn after_an_event_of(second: u64, files: &[(u64, u64)]) -> KnownFiles {
        let mut known = KnownFiles::of(&list(files));
        known.gave_an_event(FileOrder::of_a_second(second));
        known
    }

    #[test]
    fn what_stands_behind_the_last_file_is_read_in_its_order() {
        let mut known = after_an_event_of(2, &[(1, 0), (2, 0)]);
        let new = known.new_ones(list(&[(1, 0), (2, 0), (3, 0), (4, 0)]));
        assert_eq!(names(new), ["3v0", "4v0"]);
        assert_eq!(known.stay_out(), 0);
    }

    /// As an empty file, which leaves the boundary where it is.
    #[test]
    fn a_file_is_new_only_once() {
        let mut known = after_an_event_of(2, &[(2, 0)]);
        assert_eq!(names(known.new_ones(list(&[(2, 0), (3, 0)]))), ["3v0"]);
        let nothing: [&str; 0] = [];
        assert_eq!(names(known.new_ones(list(&[(2, 0), (3, 0)]))), nothing);
        // In another version, it is another one.
        assert_eq!(names(known.new_ones(list(&[(2, 0), (3, 1)]))), ["3v1"]);
        assert_eq!(known.stay_out(), 0);
    }

    #[test]
    fn another_length_alone_is_another_version() {
        let mut known = after_an_event_of(2, &[(3, 0)]);
        let mut longer = file(3, 0);
        longer.version.length = Some(509);
        assert_eq!(names(known.new_ones(vec![longer])), ["3v0"]);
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
        assert_eq!(names(known.new_ones(list(&[(3, 3), (4, 0)]))), ["4v0"]);
        known.gave_an_event(FileOrder::of_a_second(4));
        assert_eq!(known.new_ones(list(&[(3, 3), (4, 1)])), Ok(Vec::new()));
        assert_eq!(known.stay_out(), 2);
    }

    #[test]
    fn a_file_that_has_gone_says_nothing() {
        let mut known = after_an_event_of(2, &[(1, 0), (2, 0)]);
        assert_eq!(names(known.new_ones(list(&[(3, 0)]))), ["3v0"]);
        assert_eq!(known.stay_out(), 0);
    }

    #[test]
    fn behind_a_checkpoint_only_later_files_are_read() {
        let mut known = KnownFiles::of(&list(&[(2, 0)]));
        known.has_the_checkpoints_event(FileOrder::of_a_second(2));
        let new = known.new_ones(list(&[(1, 0), (2, 0), (3, 0)]));
        assert_eq!(names(new), ["3v0"]);
        assert_eq!(known.stay_out(), 1);
    }

    #[test]
    fn a_change_of_the_checkpoints_own_file_ends_the_read_until_an_event_has_come_out() {
        let mut known = KnownFiles::of(&list(&[(2, 0)]));
        known.has_the_checkpoints_event(FileOrder::of_a_second(2));
        assert_eq!(
            known.new_ones(list(&[(2, 1)])),
            Err(HasChanged {
                name: "2.avro".to_owned()
            })
        );

        known.gave_an_event(FileOrder::of_a_second(2));
        assert_eq!(known.new_ones(list(&[(2, 2)])), Ok(Vec::new()));
        assert_eq!(known.stay_out(), 1);
    }

    /// The files of a list have given no event, and no checkpoint is in them.
    #[test]
    fn before_all_that_each_new_file_is_read() {
        let mut known = KnownFiles::of(&list(&[(2, 0)]));
        let new = known.new_ones(list(&[(1, 0), (2, 0), (3, 0)]));
        assert_eq!(names(new), ["1v0", "3v0"]);
    }
}
