//! All files of one partition, from the list in storage, each fetched whole, for the reader that goes over several files.
//!
//! This only joins the parts that are there: the requests, the rules for names, and the reader's own input. **All files that a read begins with are in memory together,** so
//! if they have more than [`MOST_BYTES`], that ends with an error before the first one is asked for. This goes once files are read in parts. The list has the bounds of the
//! specification ([`ListBounds`]).

use std::collections::TryReserveError;
use std::sync::Arc;
use std::time::Duration;

use super::Unusable;
use super::answer_error::AnswerError;
use super::container::{Container, KindSender, PageSender, PartSender};
use super::entry_address::EntryAddress;
use super::entry_kind::EntryKind;
use super::file_part::{FilePart, NotAsked};
use super::list_page::{Entry, WhichPage};
use super::markers::Markers;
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

/// What a list may have at most. They are Spruit's own bounds, and there is no setting for them (decisions 0111, point 5, and 0130, point 1). A file counts each time that it
/// is listed, and so does a folder with the name of one.
#[derive(Debug, Clone, Copy)]
pub(crate) struct ListBounds {
    /// Entries with the name of a file of the partition.
    files: usize,
    /// Of the numbers at the end of those names together.
    digits: usize,
    /// Of their ETags together, without the quotes.
    etag_characters: usize,
    /// Of so many pages, each marker is remembered (decision 0135, point 1). This ends no list.
    pub(super) pages_with_fingerprints: usize,
}

impl Default for ListBounds {
    fn default() -> Self {
        Self {
            files: 10_000_000,
            digits: 200_000_000,
            etag_characters: 400_000_000,
            pages_with_fingerprints: 100_000,
        }
    }
}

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

impl WhichFiles<'_> {
    pub(super) fn names(self) -> Result<Arc<PartitionNames>, FormatFault> {
        let format = NameFormat::new(self.format, self.namespace, self.hub)?;
        Ok(Arc::new(PartitionNames::new(format, self.partition)))
    }
}

/// The files of one partition in storage.
pub(crate) struct FilesInStorage {
    storage: Arc<Storage>,
    names: Arc<PartitionNames>,
}

/// What the requests for them share.
pub(crate) struct Storage {
    pub(crate) container: Container,
    pub(crate) hub: Arc<StorageMemory>,
    pub(crate) strategy: Shared<dyn RetryStrategy>,
    /// For each request, with all its tries.
    pub(crate) limit: Option<Duration>,
    pub(crate) bounds: ListBounds,
}

/// The files, in the order in which they are read.
pub(crate) struct PartitionFiles {
    files: Vec<Fetched>,
    /// The list that they are from.
    pub(crate) list: FileList,
    /// The names of this partition, for a read that goes on and asks again later.
    pub(crate) names: Arc<PartitionNames>,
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
    /// Storage has named the same next page twice (decision 0111, point 4).
    #[error("the pages of the list of files lead round in a circle")]
    Circle,
    #[error("the list has more than {most} entries with the name of a file of the partition")]
    TooManyFiles { most: usize },
    #[error(
        "the numbers at the end of the names of the partition's files have more than {most} digits together"
    )]
    TooManyDigits { most: usize },
    #[error("the ETags of the partition's files have more than {most} characters together")]
    TooManyEtagCharacters { most: usize },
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
    #[error("there is no memory for the list of files")]
    NoMemory(#[from] TryReserveError),
}

/// The entries with the name of a file of the partition.
struct Listed {
    files: Listing<Kept>,
    pages: usize,
    almost_fit: usize,
}

/// What the list says of a file, beside its name.
struct Kept {
    version: FileVersion,
    file: ListedEntry,
}

/// What a fetch has to know of a listed file, beside its name and its version.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub(crate) struct ListedEntry {
    is_archived: bool,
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

impl Planned {
    fn of(file: &FileInTheList<ListedEntry>, names: &PartitionNames) -> Result<Self, NotFetched> {
        // If there is nothing under the name any more, the list's tier says nothing.
        Ok(if let Some(why) = file.file.unavailable {
            Self::Unavailable(why)
        } else if file.file.is_archived {
            Self::Unavailable(Unavailable::InArchiveTier)
        } else {
            Self::Ask(FilePart::whole(&Entry {
                name: names.name_of(&file.order)?,
                length: file.version.length,
                etag: file.version.etag.as_deref().map(str::to_owned),
                is_archived: false,
            })?)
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
    pub(crate) fn new(storage: Arc<Storage>, names: Arc<PartitionNames>) -> Self {
        Self { storage, names }
    }
}

impl FileSource for FilesInStorage {
    fn lists(&self) -> Asked<FileList> {
        let (storage, names) = (Arc::clone(&self.storage), Arc::clone(&self.names));
        Box::pin(async move { Ok(storage.list_of(&names).await?.files) })
    }

    fn fetches(&self, file: FileInTheList<ListedEntry>) -> Asked<Result<Vec<u8>, Unavailable>> {
        let (storage, names) = (Arc::clone(&self.storage), Arc::clone(&self.names));
        Box::pin(async move { storage.fetches(Planned::of(&file, &names)?).await })
    }

    fn name_of(&self, file: &FileOrder) -> String {
        // Somebody who reads the error has to see that the name is missing, and not that it is empty.
        let name = self.names.name_of(file);
        name.unwrap_or_else(|_| "(no memory for the name)".to_owned())
    }
}

impl Storage {
    /// Lists the files and fetches each, one after the other. A file that has changed since, is gone or is in the archive tier is there without its bytes: the
    /// reader has the rules for it. Every other failure ends this with an error, and then no event comes out, also none of the files before it.
    pub(crate) async fn files_of(
        &self,
        which: WhichFiles<'_>,
    ) -> Result<PartitionFiles, NotFetched> {
        let names = which.names()?;
        let list = self.list_of(&names).await?;
        // All bounds come before the first byte of a file is asked for. No plan is kept, since there can be ten million.
        let mut bytes = 0_u64;
        for file in &list.files {
            if let Planned::Ask(part) = Planned::of(file, &names)? {
                bytes = bytes.saturating_add(part.length);
            }
        }
        if bytes > MOST_BYTES {
            return Err(NotFetched::TooManyBytes {
                bytes,
                most: MOST_BYTES,
            });
        }
        let mut files = Vec::new();
        files.try_reserve_exact(list.files.len())?;
        for file in &list.files {
            let content = self.fetches(Planned::of(file, &names)?).await?;
            let name = names.name_of(&file.order)?;
            files.push(Fetched { name, content });
        }
        Ok(PartitionFiles {
            files,
            names,
            list: list.files,
            pages: list.pages,
            almost_fit: list.almost_fit,
        })
    }

    /// Lists the files, and fetches none. It asks storage about each name whose last entry can be a folder, at every list anew.
    pub(crate) async fn list_of(
        &self,
        names: &Arc<PartitionNames>,
    ) -> Result<WholeList, NotFetched> {
        let Listed {
            files,
            pages,
            almost_fit,
        } = self.lists(names).await?;
        let files = self.sorts_out(files).await?;
        Ok(WholeList {
            files,
            pages,
            almost_fit,
        })
    }

    /// Asks for all names in the container.
    async fn lists(&self, names: &Arc<PartitionNames>) -> Result<Listed, NotFetched> {
        let mut listed = Listed {
            files: Listing::new(Arc::clone(names)),
            pages: 0,
            almost_fit: 0,
        };
        let mut markers = Markers::new(self.bounds.pages_with_fingerprints);
        let (mut digits, mut etag_characters) = (0_usize, 0_usize);
        let mut which = WhichPage::default();
        loop {
            listed.pages = listed.pages.saturating_add(1);
            let page = PageSender::asking(self.container.clone(), which.clone());
            let page = self.asks(RequestKind::ListFiles, page).await?;
            let page = page.map_err(NotFetched::Answer)?;
            for entry in page.entries {
                let of_its_etag = entry.etag.as_ref().map_or(0, String::len);
                let kept = || Kept {
                    version: FileVersion {
                        etag: entry.etag.map(String::into_boxed_str),
                        length: entry.length,
                    },
                    file: ListedEntry {
                        is_archived: entry.is_archived,
                        unavailable: None,
                    },
                };
                match listed.files.add(&entry.name, entry.length, kept)? {
                    NameKind::File(file) => {
                        digits = digits.saturating_add(file.digits());
                        etag_characters = etag_characters.saturating_add(of_its_etag);
                        self.bounds
                            .hold(listed.files.len(), digits, etag_characters)?;
                    }
                    NameKind::AlmostFits => {
                        listed.almost_fit = listed.almost_fit.saturating_add(1);
                    }
                    NameKind::Other => {}
                }
            }
            let Some(marker) = page.next else {
                return Ok(listed);
            };
            if markers.comes_again(&marker) {
                return Err(NotFetched::Circle);
            }
            which.marker = Some(marker);
        }
    }

    /// Leaves the folders out, and brings the files into their order.
    async fn sorts_out(&self, files: Listing<Kept>) -> Result<FileList, NotFetched> {
        let mut files = files.in_order();
        while let Some(name) = files.next_in_doubt()? {
            let address = EntryAddress::of(&name).ok_or(NotAsked::NoAddress)?;
            let question = KindSender::asking(self.container.clone(), address);
            let unavailable = match self.asks(RequestKind::ReadFile, question).await? {
                Ok(EntryKind::File) => None,
                Ok(EntryKind::Folder) => {
                    files.is_a_folder();
                    continue;
                }
                Err(error) => Some(unavailable_by(error).ok_or(NotFetched::Answer(error))?),
            };
            if let Some(kept) = files.is_a_file() {
                kept.file.unavailable = unavailable;
            }
        }
        let files = files.files().map(|(order, kept)| FileInTheList {
            order,
            version: kept.version,
            file: kept.file,
        });
        // This takes no other memory, since the standard library uses that of the entries again. Nothing promises that it always will. If it didn't, a lack of memory here
        // would end the program.
        Ok(files.collect())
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

impl ListBounds {
    /// Whether a list may have so much so far.
    pub(super) fn hold(
        self,
        files: usize,
        digits: usize,
        etag_characters: usize,
    ) -> Result<(), NotFetched> {
        if files > self.files {
            return Err(NotFetched::TooManyFiles { most: self.files });
        }
        if digits > self.digits {
            return Err(NotFetched::TooManyDigits { most: self.digits });
        }
        if etag_characters > self.etag_characters {
            let most = self.etag_characters;
            return Err(NotFetched::TooManyEtagCharacters { most });
        }
        Ok(())
    }

    /// Small ones, so that a test can reach each.
    #[cfg(test)]
    pub(super) fn for_a_test(files: usize, digits: usize, etag_characters: usize) -> Self {
        Self {
            files,
            digits,
            etag_characters,
            pages_with_fingerprints: 2,
        }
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
