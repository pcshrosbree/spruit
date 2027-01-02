//! The files that a search has not heard from, since a request for each has failed (decision 0134).

use crate::ReadError;
use crate::partition::files_error::FilesError;

/// A file with a failed request.
#[derive(Debug)]
struct Entry {
    file: usize,
    /// It has answered since, as far as the search has needed it.
    is_heard: bool,
    /// The search knows whether it begins early enough. Nothing takes that away.
    begins: bool,
    /// It was asked for again on the way back (steps 1 and 2).
    was_asked_again: bool,
    /// It has had its one turn on the way forward, or before a search ends badly (steps 3 and 4).
    had_its_turn: bool,
}

impl Entry {
    /// Whether its answer can still change where the way forward begins.
    fn is_needed(&self, whole: Option<usize>) -> bool {
        !self.is_heard && (!self.begins || Some(self.file) == whole)
    }
}

/// See the module. A file stays in here once a request for it has failed, since it has each of its turns only once.
#[derive(Debug, Default)]
pub(in crate::partition) struct NotHeard {
    /// From the last file of the list back: that is the order in which most of them fail.
    files: Vec<Entry>,
}

impl NotHeard {
    /// A request for this file has failed, and the search needed what it was to bring.
    ///
    /// # Errors
    ///
    /// There is no memory to note it.
    #[cfg_attr(
        not(feature = "storage"),
        allow(dead_code, reason = "only a file from storage needs a request")
    )]
    pub(in crate::partition) fn fails(&mut self, file: usize) -> Result<(), FilesError> {
        let place = self.place_of(file);
        match self.files.get_mut(place) {
            Some(entry) if entry.file == file => entry.is_heard = false,
            _ => {
                (self.files.try_reserve(1)).map_err(|_| ReadError::OutOfMemory)?;
                let entry = Entry {
                    file,
                    is_heard: false,
                    begins: false,
                    was_asked_again: false,
                    had_its_turn: false,
                };
                #[expect(
                    clippy::disallowed_methods,
                    reason = "the place is one of the list's or right behind its last, by `partition_point`"
                )]
                self.files.insert(place, entry);
            }
        }
        Ok(())
    }

    /// The file has said what the search needs of it.
    pub(in crate::partition) fn hears(&mut self, file: usize) {
        if let Some(entry) = self.entry(file) {
            entry.is_heard = true;
            entry.begins = true;
        }
    }

    /// Whether the search asks for this file on its way back. One that hasn't answered is asked for once more, and then no more.
    pub(in crate::partition) fn asks_on_the_way_back(&mut self, file: usize) -> bool {
        self.entry(file).is_none_or(|entry| {
            entry.is_heard
                || !entry.had_its_turn && !std::mem::replace(&mut entry.was_asked_again, true)
        })
    }

    /// The last file before this one that hasn't answered and is to be asked for again on the way back. It counts as asked for from now on.
    pub(in crate::partition) fn next_on_the_way_back(&mut self, before: usize) -> Option<usize> {
        let place = self.files.partition_point(|entry| entry.file >= before);
        let mut others = self.files.iter_mut().skip(place);
        let entry = others
            .find(|entry| !entry.is_heard && !entry.was_asked_again && !entry.had_its_turn)?;
        entry.was_asked_again = true;
        Some(entry.file)
    }

    /// The search needs this file on its way forward. Whether it is asked for: if it hasn't answered, this is its one turn.
    pub(in crate::partition) fn asks_on_the_way_forward(&mut self, file: usize) -> bool {
        self.entry(file)
            .is_none_or(|entry| entry.is_heard || !std::mem::replace(&mut entry.had_its_turn, true))
    }

    /// The first file behind this one that still has its turn, and whose answer the search needs. It has its turn now. Of the file `whole`, the search needs more than its beginning.
    pub(in crate::partition) fn next_turn(
        &mut self,
        behind: usize,
        whole: Option<usize>,
    ) -> Option<usize> {
        let end = self.files.partition_point(|entry| entry.file > behind);
        let mut later = self.files.iter_mut().take(end).rev();
        let entry = later.find(|entry| entry.is_needed(whole) && !entry.had_its_turn)?;
        entry.had_its_turn = true;
        Some(entry.file)
    }

    /// Whether there is such a file.
    pub(in crate::partition) fn has_a_turn_behind(
        &self,
        file: usize,
        whole: Option<usize>,
    ) -> bool {
        let end = self.files.partition_point(|entry| entry.file > file);
        let mut later = self.files.iter().take(end);
        later.any(|entry| entry.is_needed(whole) && !entry.had_its_turn)
    }

    /// Whether this file hasn't answered since a request for it has failed.
    pub(in crate::partition) fn lacks(&self, file: usize) -> bool {
        let entry = self.files.get(self.place_of(file));
        entry.is_some_and(|entry| entry.file == file && !entry.is_heard)
    }

    /// Whether no request has failed yet.
    pub(in crate::partition) fn is_empty(&self) -> bool {
        self.files.is_empty()
    }

    /// The first file that hasn't answered and whose answer the search needs: each on the way forward from this one on, as far as the search has come on it, and behind that those of
    /// [`Self::next_turn`].
    pub(in crate::partition) fn first_needed(
        &self,
        from: usize,
        up_to: usize,
        whole: Option<usize>,
    ) -> Option<usize> {
        let end = self.files.partition_point(|entry| entry.file >= from);
        let mut later = self.files.iter().take(end).rev();
        let needed =
            later.find(|entry| !entry.is_heard && entry.file <= up_to || entry.is_needed(whole))?;
        Some(needed.file)
    }

    fn entry(&mut self, file: usize) -> Option<&mut Entry> {
        let place = self.place_of(file);
        self.files.get_mut(place).filter(|entry| entry.file == file)
    }

    fn place_of(&self, file: usize) -> usize {
        self.files.partition_point(|entry| entry.file > file)
    }
}
