//! All files of one partition, from the list in storage, each fetched whole, for the reader that goes over several files.
//!
//! This only joins the parts that are there: the requests, the rules for names, and the reader's own input. **All files are in memory together,** so what goes over
//! one of the bounds below ends with an error, before the first file is asked for. Those for bytes go once files are read in parts, and those for the list with the reader's own list.

use std::collections::hash_map::RandomState;
use std::collections::{BTreeMap, BTreeSet};
use std::hash::BuildHasher;
use std::sync::Arc;
use std::time::Duration;

use super::Unusable;
use super::answer_error::AnswerError;
use super::container::{Container, KindSender, PageSender, PartSender};
use super::entry_address::EntryAddress;
use super::entry_kind::EntryKind;
use super::file_part::{FilePart, NotAsked};
use super::list_page::{Entry, WhichPage};
use crate::names::format::{FormatFault, NameFormat};
use crate::names::listing::Listing;
use crate::names::partition_names::{FileOrder, NameKind, PartitionNames};
use crate::partition::file_source::{Asked, FileList, FileSource};
use crate::partition::listed_file::{Content, ListedFile, Unavailable};
use crate::partition::new_files::{FileInTheList, FileVersion};
use crate::retry::programs_own::Shared;
use crate::retry::run::{NoRuntime, Request, RequestError, Sender, next_request_number, start};
use crate::retry::strategy::RetryStrategy;
use crate::retry::{RequestKind, StorageMemory};

/// Entries with the name of a file of the partition. A folder with such a name counts too, and each entry of a name that comes more than once. So there are never
/// more questions about folders than that either.
pub(super) const MOST_FILES: usize = 10_000;

/// Of the list, with whatever names. Of each, a fingerprint of its marker is kept, so one that comes again is always noticed (decision 0135, point 1).
pub(super) const MOST_PAGES: usize = 1_000;

/// Bytes of the names and ETags of those entries together. A page can have millions in one of them.
pub(super) const MOST_TEXT: usize = 16 * 1024 * 1024;

/// Of all files together, by their lengths in the list.
pub(super) const MOST_BYTES: u64 = 256 * 1024 * 1024;

/// Which files.
#[derive(Clone, Copy)]
pub(crate) struct WhichFiles<'w> {
    /// The format of their names, as Azure has it.
    pub(crate) format: &'w str,
    pub(crate) namespace: &'w str,
    pub(crate) hub: &'w str,
    pub(crate) partition: &'w str,
}

/// The same for a read that goes on and asks again later.
#[derive(Clone)]
pub(crate) struct TheseFiles {
    pub(crate) format: String,
    pub(crate) namespace: String,
    pub(crate) hub: String,
    pub(crate) partition: String,
}

/// The files of one partition in storage.
pub(crate) struct FilesInStorage {
    storage: Arc<Storage>,
    which: TheseFiles,
}

/// What the requests for them share.
pub(crate) struct Storage {
    pub(crate) container: Container,
    pub(crate) hub: Arc<StorageMemory>,
    pub(crate) strategy: Shared<dyn RetryStrategy>,
    /// For each request, with all its tries.
    pub(crate) limit: Option<Duration>,
}

/// The files, in the order in which they are read.
pub(crate) struct PartitionFiles {
    files: Vec<Fetched>,
    /// The list that they are from.
    pub(crate) list: FileList,
    /// How many pages the list had.
    pub(crate) pages: usize,
    /// How many names in the list are almost those of the partition's files.
    pub(crate) almost_fit: usize,
}

struct Fetched {
    name: String,
    content: Result<Vec<u8>, Unavailable>,
}

/// Why there are no files to read. It has nothing that storage wrote.
#[derive(Debug, thiserror::Error)]
pub(crate) enum NotFetched {
    #[error(transparent)]
    Format(#[from] FormatFault),
    #[error("the list of files has more than {most} pages")]
    TooManyPages { most: usize },
    /// Storage has named the same next page twice (decision 0111, point 4).
    #[error("the pages of the list of files lead round in a circle")]
    Circle,
    #[error("the list has more than {most} entries with the name of a file of the partition")]
    TooManyFiles { most: usize },
    #[error(
        "the entries with the name of a file of the partition have more than {most} bytes of names and ETags"
    )]
    TooMuchText { most: usize },
    #[error(
        "the files of the partition have {bytes} bytes together, and Spruit reads at most {most}"
    )]
    TooManyBytes { bytes: u64, most: u64 },
    #[error(transparent)]
    NotAsked(#[from] NotAsked),
    #[error("storage did not give what was asked for")]
    Answer(AnswerError),
    #[error("a request to storage failed")]
    Request(RequestError),
    #[error(transparent)]
    Runtime(#[from] NoRuntime),
}

/// The entries with the name of a file of the partition.
struct Listed {
    entries: Vec<Entry>,
    pages: usize,
    almost_fit: usize,
}

/// A file of the list, before its bytes are asked for.
#[derive(Clone)]
pub(crate) struct ListedEntry {
    entry: Entry,
    /// Storage has said by now that none of its bytes can be had. It is asked only about a name whose last entry has the length 0 or none, and that one counts then,
    /// unless the name is a folder.
    unavailable: Option<Unavailable>,
}

/// The files of the partition by one list.
pub(crate) struct WholeList {
    /// In the order in which they are read, without the folders.
    pub(crate) files: FileList,
    pages: usize,
    almost_fit: usize,
}

/// What a file of the list needs.
enum Planned {
    Ask(FilePart),
    Unavailable(Unavailable),
}

#[cfg(test)]
impl ListedEntry {
    pub(crate) fn for_a_test(name: &str, length: usize) -> Self {
        Self {
            entry: Entry {
                name: name.to_owned(),
                length: u64::try_from(length).ok(),
                etag: None,
                is_archived: false,
            },
            unavailable: None,
        }
    }

    pub(crate) fn name(&self) -> &str {
        &self.entry.name
    }
}

impl ListedEntry {
    fn plan(&self) -> Result<Planned, NotAsked> {
        // If there is nothing under the name any more, the list's tier says nothing.
        Ok(if let Some(why) = self.unavailable {
            Planned::Unavailable(why)
        } else if self.entry.is_archived {
            Planned::Unavailable(Unavailable::InArchiveTier)
        } else {
            Planned::Ask(FilePart::whole(&self.entry)?)
        })
    }
}

impl PartitionFiles {
    /// As the reader takes them. A name can hold a secret, and the reader keeps that out of its errors.
    pub(crate) fn listed(&self) -> Vec<ListedFile<'_>> {
        self.files.iter().map(ListedFile::from).collect()
    }
}

impl<'f> From<&'f Fetched> for ListedFile<'f> {
    fn from(file: &'f Fetched) -> Self {
        Self {
            name: &file.name,
            content: match &file.content {
                Ok(bytes) => Content::Bytes(bytes),
                Err(why) => Content::Unavailable(*why),
            },
        }
    }
}

impl FilesInStorage {
    pub(crate) fn new(storage: Arc<Storage>, which: TheseFiles) -> Self {
        Self { storage, which }
    }
}

impl FileSource for FilesInStorage {
    fn lists(&self) -> Asked<FileList> {
        let (storage, which) = (Arc::clone(&self.storage), self.which.clone());
        Box::pin(async move {
            let which = WhichFiles {
                format: &which.format,
                namespace: &which.namespace,
                hub: &which.hub,
                partition: &which.partition,
            };
            Ok(storage.list_of(which).await?.files)
        })
    }

    fn fetches(&self, file: ListedEntry) -> Asked<Result<Vec<u8>, Unavailable>> {
        let storage = Arc::clone(&self.storage);
        Box::pin(async move { storage.fetch(&file).await })
    }
}

impl Storage {
    /// Lists the files and fetches each, one after the other. A file that has changed since, is gone or is in the archive tier is there without its bytes: the
    /// reader has the rules for it. Every other failure ends this with an error, and then no event comes out, also none of the files before it.
    pub(crate) async fn files_of(
        &self,
        which: WhichFiles<'_>,
    ) -> Result<PartitionFiles, NotFetched> {
        let list = self.list_of(which).await?;
        // All bounds come before the first byte of a file is asked for.
        let (mut planned, mut bytes) = (Vec::new(), 0_u64);
        for file in &list.files {
            let plan = file.file.plan()?;
            if let Planned::Ask(part) = &plan {
                bytes = bytes.saturating_add(part.length);
            }
            planned.push((file.name.clone(), plan));
        }
        if bytes > MOST_BYTES {
            return Err(NotFetched::TooManyBytes {
                bytes,
                most: MOST_BYTES,
            });
        }
        let mut files = Vec::new();
        for (name, plan) in planned {
            let content = self.fetches(plan).await?;
            files.push(Fetched { name, content });
        }
        Ok(PartitionFiles {
            files,
            list: list.files,
            pages: list.pages,
            almost_fit: list.almost_fit,
        })
    }

    /// Lists the files, and fetches none. It asks storage about each name whose last entry can be a folder, at every list anew.
    pub(crate) async fn list_of(&self, which: WhichFiles<'_>) -> Result<WholeList, NotFetched> {
        let names = || {
            let format = NameFormat::new(which.format, which.namespace, which.hub)?;
            Ok::<_, NotFetched>(PartitionNames::new(format, which.partition))
        };
        let Listed {
            entries,
            pages,
            almost_fit,
        } = self.lists(&names()?).await?;
        let files = self.sorts_out(entries, names()?).await?;
        Ok(WholeList {
            files,
            pages,
            almost_fit,
        })
    }

    /// All bytes of one file, in the version that was listed, or why none can be had.
    pub(crate) async fn fetch(
        &self,
        file: &ListedEntry,
    ) -> Result<Result<Vec<u8>, Unavailable>, NotFetched> {
        self.fetches(file.plan()?).await
    }

    /// Asks for all names in the container. To ask only for those with the partition's own beginning comes with the reader's list.
    async fn lists(&self, names: &PartitionNames) -> Result<Listed, NotFetched> {
        let mut listed = Listed {
            entries: Vec::new(),
            pages: 0,
            almost_fit: 0,
        };
        let (random, mut markers) = (RandomState::new(), BTreeSet::new());
        let mut text = 0_usize;
        let mut which = WhichPage::default();
        loop {
            if listed.pages == MOST_PAGES {
                return Err(NotFetched::TooManyPages { most: MOST_PAGES });
            }
            listed.pages = listed.pages.saturating_add(1);
            let page = PageSender::asking(self.container.clone(), which.clone());
            let page = self.asks(RequestKind::ListFiles, page).await?;
            let page = page.map_err(NotFetched::Answer)?;
            for entry in page.entries {
                let is_a_file = match names.judge(&entry.name) {
                    NameKind::File(_) => true,
                    NameKind::AlmostFits => {
                        listed.almost_fit = listed.almost_fit.saturating_add(1);
                        false
                    }
                    NameKind::Other => false,
                };
                if is_a_file {
                    if listed.entries.len() == MOST_FILES {
                        return Err(NotFetched::TooManyFiles { most: MOST_FILES });
                    }
                    let etag = entry.etag.as_ref().map_or(0, String::len);
                    text = text.saturating_add(entry.name.len()).saturating_add(etag);
                    if text > MOST_TEXT {
                        return Err(NotFetched::TooMuchText { most: MOST_TEXT });
                    }
                    listed.entries.push(entry);
                }
            }
            let Some(marker) = page.next else {
                return Ok(listed);
            };
            if !markers.insert(random.hash_one(&marker)) {
                return Err(NotFetched::Circle);
            }
            which.marker = Some(marker);
        }
    }

    /// Leaves the folders out, and brings the files into their order.
    async fn sorts_out(
        &self,
        entries: Vec<Entry>,
        names: PartitionNames,
    ) -> Result<Vec<FileInTheList<ListedEntry>>, NotFetched> {
        let mut listing = Listing::new(names);
        let mut unavailable = BTreeMap::new();
        for entry in &entries {
            listing.add(&entry.name, entry.length);
        }
        for name in listing.in_doubt() {
            let address = EntryAddress::of(name).ok_or(NotAsked::NoAddress)?;
            let question = KindSender::asking(self.container.clone(), address);
            match self.asks(RequestKind::ReadFile, question).await? {
                Ok(EntryKind::File) => {}
                Ok(EntryKind::Folder) => listing.is_a_folder(name),
                Err(error) => {
                    let why = unavailable_by(error).ok_or(NotFetched::Answer(error))?;
                    unavailable.insert(name, why);
                }
            }
        }
        let mut files = Vec::new();
        for (file, place) in listing.files_in_order() {
            // Each file has its place in the list. If one hadn't, its events would be missing without a word.
            let entry = entries
                .get(place)
                .ok_or(NotFetched::Request(RequestError::SpruitIsAtFault))?;
            files.push(FileInTheList {
                name: entry.name.clone(),
                order: FileOrder::from(file),
                version: FileVersion {
                    etag: entry.etag.clone(),
                    length: entry.length,
                },
                file: ListedEntry {
                    entry: entry.clone(),
                    unavailable: unavailable.get(entry.name.as_str()).copied(),
                },
            });
        }
        Ok(files)
    }

    async fn fetches(&self, plan: Planned) -> Result<Result<Vec<u8>, Unavailable>, NotFetched> {
        let part = match plan {
            Planned::Unavailable(why) => return Ok(Err(why)),
            Planned::Ask(part) => part,
        };
        let file = PartSender::asking(self.container.clone(), part);
        match self.asks(RequestKind::ReadFile, file).await? {
            Ok(bytes) => Ok(Ok(bytes)),
            Err(error) => unavailable_by(error)
                .map(Err)
                .ok_or(NotFetched::Answer(error)),
        }
    }

    async fn asks<S: Sender>(&self, kind: RequestKind, sender: S) -> Result<S::Answer, NotFetched> {
        let request = Request {
            number: next_request_number(),
            kind,
            limit: self.limit,
        };
        let mut running = start(
            request,
            self.strategy.clone(),
            Arc::clone(&self.hub),
            sender,
        )?;
        running.outcome().await.map_err(NotFetched::Request)
    }
}

/// What the reader is told if none of a file's bytes can be had. `None` for a failure after which somebody has to act.
fn unavailable_by(error: AnswerError) -> Option<Unavailable> {
    match error.why {
        Unusable::Changed => Some(Unavailable::Changed),
        Unusable::Gone => Some(Unavailable::Gone),
        Unusable::Archived => Some(Unavailable::InArchiveTier),
        Unusable::Refused
        | Unusable::TooLarge
        | Unusable::Unexpected
        | Unusable::NoMemory
        | Unusable::NoRequest => None,
    }
}
