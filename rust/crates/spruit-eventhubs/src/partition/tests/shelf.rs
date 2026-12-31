//! The files of a partition for a read that lists them again: those that it began with, and whatever the test puts there since.

use std::sync::{Arc, Mutex, MutexGuard};

use tokio::sync::Notify;

use crate::capture::limits::Limits;
use crate::names::partition_names::FileOrder;
use crate::partition::file_source::{Asked, FileList, FileSource};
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

    fn list(&self) -> FileList {
        let state = self.state();
        let files = state.files.iter();
        files
            .map(|file| {
                let name = format!("{}.avro", file.second);
                let length = file.content.as_ref().map_or(1, Vec::len);
                FileInTheList {
                    order: FileOrder::of_a_second(file.second),
                    version: FileVersion {
                        etag: Some(file.version.to_string()),
                        length: None,
                    },
                    file: ListedEntry::for_a_test(&name, length),
                    name,
                }
            })
            .collect()
    }

    /// What the read gets of this shelf.
    pub(crate) fn later(&self) -> LaterFiles {
        LaterFiles::new(Box::new(self.clone()), &self.list(), Limits::default())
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

    fn fetches(&self, file: ListedEntry) -> Asked<Fetched> {
        let name = file.name().to_owned();
        let before = self.state().fetched.len();
        self.state().fetched.push(name.clone());
        let shelf = self.clone();
        Box::pin(async move {
            let is_held = |state: &State| state.answered_fetches.is_some_and(|all| before >= all);
            let shelf = shelf.answers(is_held).await?;
            let state = shelf.state();
            let mut files = state.files.iter();
            let file = files.find(|file| format!("{}.avro", file.second) == name);
            Ok(file.map_or(Err(Unavailable::Gone), |file| file.content.clone()))
        })
    }
}
