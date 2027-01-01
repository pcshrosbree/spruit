//! The files of a partition for a read that lists them again: those that it began with, and whatever the test puts there since.

use std::ops::Range;
use std::sync::{Arc, Mutex, MutexGuard};

use tokio::sync::Notify;

use crate::capture::limits::Limits;
use crate::names::partition_names::FileOrder;
use crate::partition::file_source::{
    ArrivedPart, Asked, AskedPart, FileList, FileSource, NoMoreBytes,
};
use crate::partition::joined_read::at_the_end::LaterFiles;
use crate::partition::listed_file::{Content, ListedFile, Unavailable};
use crate::partition::new_files::{FileInTheList, FileVersion};
use crate::storage::partition_files::{ListedEntry, NotFetched};

type Fetched = Result<Vec<u8>, Unavailable>;

#[derive(Clone, Default)]
pub(crate) struct Shelf(Arc<World>);

#[derive(Default)]
struct World {
    state: Mutex<State>,
    /// Somebody may go on.
    changes: Notify,
}

#[derive(Default)]
struct State {
    files: Vec<OnTheShelf>,
    listings: usize,
    /// The names of the files that were fetched, in their order.
    fetched: Vec<String>,
    /// No request gets an answer.
    is_silent: bool,
    /// Only so many fetches get one, counted from the first. `None` for all.
    answered_fetches: Option<usize>,
    /// Every request fails for good.
    fails: bool,
    /// How many bytes one request asks for at most. `None` for whole files.
    part: Option<usize>,
    /// Of the file of this second, no byte comes from this place on.
    breaks: Option<(u64, usize, Break)>,
    /// By what the list says of the file of this second, it can't be asked for.
    ruled_out: Option<(u64, fn() -> NoMoreBytes)>,
}

/// What a request meets at the place where a file breaks off.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Break {
    /// It fails for good.
    Fails,
    Changed,
}

#[derive(Clone)]
struct OnTheShelf {
    /// The files stand in the order of these.
    second: u64,
    version: u64,
    content: Fetched,
}

impl Shelf {
    /// With the files that a read begins with, ten seconds apart.
    pub(crate) fn with(files: &[ListedFile<'_>]) -> Self {
        let shelf = Self::default();
        for (file, place) in files.iter().zip(1..) {
            shelf.puts(
                place * 10,
                0,
                match file.content {
                    Content::Bytes(bytes) => Ok(bytes.to_vec()),
                    Content::Unavailable(why) => Err(why),
                },
            );
        }
        shelf
    }

    fn state(&self) -> MutexGuard<'_, State> {
        self.0.state.lock().unwrap()
    }

    /// This version of the file of this second is there now, in place of any other.
    pub(crate) fn puts(&self, second: u64, version: u64, content: Fetched) {
        let mut state = self.state();
        state.files.retain(|file| file.second != second);
        state.files.push(OnTheShelf {
            second,
            version,
            content,
        });
        state.files.sort_by_key(|file| file.second);
    }

    /// A file comes behind all others.
    pub(crate) fn gets(&self, content: Fetched) {
        let last = self.state().files.last().map_or(0, |file| file.second);
        self.puts(last + 10, 0, content);
    }

    pub(crate) fn listings(&self) -> usize {
        self.state().listings
    }

    pub(crate) fn fetched(&self) -> Vec<String> {
        self.state().fetched.clone()
    }

    pub(crate) fn is_silent(&self, is_silent: bool) {
        self.state().is_silent = is_silent;
        self.0.changes.notify_waiters();
    }

    /// From the first one on. The others wait.
    pub(crate) fn answers_so_many_fetches(&self, count: usize) {
        self.state().answered_fetches = Some(count);
        self.0.changes.notify_waiters();
    }

    pub(crate) fn fails(&self) {
        self.state().fails = true;
        self.0.changes.notify_waiters();
    }

    pub(crate) fn gives_parts_of(&self, part: usize) {
        self.state().part = Some(part);
    }

    /// From this place on, no byte of this file comes any more.
    pub(crate) fn breaks(&self, second: u64, place: usize, with: Break) {
        self.state().breaks = Some((second, place, with));
    }

    /// The list says so much of this file that nobody has to ask for it.
    pub(crate) fn rules_out(&self, second: u64, why: fn() -> NoMoreBytes) {
        self.state().ruled_out = Some((second, why));
    }

    /// The content of the file of this name.
    fn content(&self, name: &str) -> Fetched {
        let state = self.state();
        let mut files = state.files.iter();
        let file = files.find(|file| format!("{}.avro", file.second) == name);
        file.map_or(Err(Unavailable::Gone), |file| file.content.clone())
    }

    /// These bytes of it, or as many as there are before it breaks off.
    fn part_of(&self, name: &str, part: Range<usize>) -> ArrivedPart {
        let bytes = match self.content(name) {
            Ok(bytes) => bytes,
            Err(why) => {
                return ArrivedPart {
                    bytes: Vec::new(),
                    no_more: Some(NoMoreBytes::Unavailable(why)),
                };
            }
        };
        let breaks = self.state().breaks;
        let breaks = breaks
            .filter(|(second, place, _)| format!("{second}.avro") == name && *place < part.end);
        let end = breaks.map_or(part.end, |(_, place, _)| place.max(part.start));
        ArrivedPart {
            bytes: bytes[part.start..end].to_vec(),
            no_more: breaks.map(|(_, _, with)| match with {
                Break::Fails => NoMoreBytes::Failed(NotFetched::Circle),
                Break::Changed => NoMoreBytes::Unavailable(Unavailable::Changed),
            }),
        }
    }

    pub(crate) fn list(&self) -> FileList {
        let state = self.state();
        let files = state.files.iter();
        files
            .map(|file| FileInTheList {
                order: FileOrder::of_a_second(file.second),
                version: FileVersion {
                    etag: Some(file.version.to_string().into()),
                    length: None,
                },
                file: ListedEntry::default(),
            })
            .collect()
    }

    /// What the read gets of this shelf.
    pub(crate) fn later(&self) -> LaterFiles {
        self.read_by(Limits::default())
    }

    pub(crate) fn read_by(&self, limits: Limits) -> LaterFiles {
        LaterFiles::new(Box::new(self.clone()), self.list(), limits)
    }

    /// The same for a read that begins without a list.
    pub(crate) fn unlisted(&self) -> LaterFiles {
        LaterFiles::new(Box::new(self.clone()), FileList::new(), Limits::default())
    }

    /// `is_held` says whether this request has to wait.
    async fn answers(self, is_held: impl Fn(&State) -> bool) -> Result<Self, NotFetched> {
        loop {
            let changes = self.0.changes.notified();
            if self.state().fails {
                return Err(NotFetched::Circle);
            }
            let is_held = {
                let state = self.state();
                state.is_silent || is_held(&state)
            };
            if !is_held {
                break;
            }
            changes.await;
        }
        Ok(self)
    }
}

impl FileSource for Shelf {
    fn lists(&self) -> Asked<FileList> {
        self.state().listings += 1;
        let shelf = self.clone();
        Box::pin(async move { Ok(shelf.answers(|_| false).await?.list()) })
    }

    fn name_of(&self, file: &FileOrder) -> String {
        format!("{}.avro", file.second())
    }

    /// The list knows nothing of a file but what [`Shelf::rules_out`] says. So any other one whose bytes can't be had has a length too.
    fn length_of(&self, file: &FileInTheList<ListedEntry>) -> Result<usize, NoMoreBytes> {
        let ruled_out = self.state().ruled_out;
        if let Some((_, why)) = ruled_out.filter(|(second, _)| *second == file.order.second()) {
            return Err(why());
        }
        Ok(self
            .content(&self.name_of(&file.order))
            .map_or(1, |bytes| bytes.len()))
    }

    fn most_of_a_part(&self) -> usize {
        self.state().part.unwrap_or(usize::MAX)
    }

    fn fetches(&self, file: FileInTheList<ListedEntry>, part: Range<usize>) -> AskedPart {
        let name = self.name_of(&file.order);
        let before = self.state().fetched.len();
        self.state().fetched.push(name.clone());
        let shelf = self.clone();
        Box::pin(async move {
            let is_held = |state: &State| state.answered_fetches.is_some_and(|all| before >= all);
            match shelf.answers(is_held).await {
                Ok(shelf) => shelf.part_of(&name, part),
                Err(error) => ArrivedPart {
                    bytes: Vec::new(),
                    no_more: Some(NoMoreBytes::Failed(error)),
                },
            }
        })
    }
}
