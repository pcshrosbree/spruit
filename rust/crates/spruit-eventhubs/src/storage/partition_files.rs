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
use crate::names::partition_names::{NameKind, PartitionNames};
use crate::partition::listed_file::{Content, ListedFile, Unavailable};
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

/// What is known of a file before its bytes are asked for.
enum Planned {
    Ask(FilePart),
    Unavailable(Unavailable),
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

impl Storage {
    /// Lists the files and fetches each, one after the other. A file that has changed since, is gone or is in the archive tier is there without its bytes: the
    /// reader has the rules for it. Every other failure ends this with an error, and then no event comes out, also none of the files before it.
    pub(crate) async fn files_of(
        &self,
        which: WhichFiles<'_>,
    ) -> Result<PartitionFiles, NotFetched> {
        let names = || {
            let format = NameFormat::new(which.format, which.namespace, which.hub)?;
            Ok::<_, NotFetched>(PartitionNames::new(format, which.partition))
        };
        let Listed {
            entries,
            pages,
            almost_fit,
        } = self.lists(&names()?).await?;
        let planned = self.plans(&entries, names()?).await?;
        let mut files = Vec::new();
        for (name, planned) in planned {
            let content = match planned {
                Planned::Unavailable(why) => Err(why),
                Planned::Ask(part) => self.fetches(part).await?,
            };
            files.push(Fetched {
                name: name.to_owned(),
                content,
            });
        }
        Ok(PartitionFiles {
            files,
            pages,
            almost_fit,
        })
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

    /// Leaves the folders out, brings the files into their order, and looks at all bounds before the first byte of a file is asked for.
    async fn plans<'e>(
        &self,
        entries: &'e [Entry],
        names: PartitionNames,
    ) -> Result<Vec<(&'e str, Planned)>, NotFetched> {
        let mut listing = Listing::new(names);
        let mut unavailable = BTreeMap::new();
        for entry in entries {
            let (_, is_in_doubt) = listing.add(&entry.name, entry.length);
            if !is_in_doubt {
                continue;
            }
            let address = EntryAddress::of(&entry.name).ok_or(NotAsked::NoAddress)?;
            let question = KindSender::asking(self.container.clone(), address);
            match self.asks(RequestKind::ReadFile, question).await? {
                Ok(EntryKind::File) => {}
                Ok(EntryKind::Folder) => listing.is_a_folder(&entry.name),
                Err(error) => {
                    let why = unavailable_by(error).ok_or(NotFetched::Answer(error))?;
                    unavailable.insert(entry.name.as_str(), why);
                }
            }
        }
        let (mut planned, mut bytes) = (Vec::new(), 0_u64);
        for (name, place) in listing.files() {
            // Each file has its place in the list. If one hadn't, its events would be missing without a word.
            let entry = entries
                .get(place)
                .ok_or(NotFetched::Request(RequestError::SpruitIsAtFault))?;
            let what = if entry.is_archived {
                Planned::Unavailable(Unavailable::InArchiveTier)
            } else if let Some(why) = unavailable.get(name) {
                Planned::Unavailable(*why)
            } else {
                let part = FilePart::whole(entry)?;
                bytes = bytes.saturating_add(part.length);
                Planned::Ask(part)
            };
            planned.push((name, what));
        }
        if bytes > MOST_BYTES {
            return Err(NotFetched::TooManyBytes {
                bytes,
                most: MOST_BYTES,
            });
        }
        Ok(planned)
    }

    async fn fetches(&self, part: FilePart) -> Result<Result<Vec<u8>, Unavailable>, NotFetched> {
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
