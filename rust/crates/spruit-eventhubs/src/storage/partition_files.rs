//! The files of one partition in storage: their list, and each one fetched in parts when its turn comes.
//!
//! This only joins the parts that are there: the requests and the rules for names. The list has the bounds of the specification ([`ListBounds`]).

use std::collections::TryReserveError;
use std::ops::Range;
use std::sync::Arc;
use std::time::Duration;

use super::Unusable;
use super::answer_error::AnswerError;
use super::container::{Container, KindSender, PageSender, PartSender};
use super::entry_address::EntryAddress;
use super::entry_kind::EntryKind;
use super::file_part::{FilePart, NotAsked, listed_length};
use super::list_page::{Entry, WhichPage};
use super::markers::Markers;
use super::progress::Progress;
use tokio::time::Instant;

use crate::capture::limits::to_u64;
use crate::names::format::{FormatFault, NameFormat};
use crate::names::listing::Listing;
use crate::names::partition_names::{FileOrder, NameKind, PartitionNames};
use crate::partition::file_source::{
    ArrivedPart, Asked, AskedPart, FileList, FileSource, NoMoreBytes,
};
use crate::partition::listed_file::Unavailable;
use crate::partition::new_files::{FileInTheList, FileVersion};
use crate::partition::which_error::{Rank, Ranked};
use crate::retry::programs_own::Shared;
use crate::retry::run::{NoRuntime, Request, RequestError, Sender, next_request_number, start};
use crate::retry::steps::{EndReason, WhyNoToken};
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
    progress: Progress,
}

/// What the requests for them share.
pub(crate) struct Storage {
    pub(crate) container: Container,
    pub(crate) hub: Arc<StorageMemory>,
    pub(crate) strategy: Shared<dyn RetryStrategy>,
    /// For each request, with all its tries.
    pub(crate) limit: Option<Duration>,
    pub(crate) bounds: ListBounds,
    /// How many bytes of a file one request asks for at most.
    pub(crate) most_of_a_part: usize,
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
    #[error("storage did not give what was asked for")]
    Answer(AnswerError),
    #[error("a request to storage failed")]
    Request(RequestError),
    #[error(transparent)]
    Runtime(#[from] NoRuntime),
    #[error("there is no memory for the list of files")]
    NoMemory(#[from] TryReserveError),
}

impl NotFetched {
    /// Whether a search for a start goes on without what the request was to bring (decision 0130, point 8). If not, somebody has to act.
    pub(crate) fn another_try_could_help(&self) -> bool {
        match self {
            Self::Request(RequestError::Ended { end, .. }) => end.reason.another_try_could_help(),
            Self::Request(
                RequestError::StrategyPanicked(_)
                | RequestError::TaskIsGone
                | RequestError::SpruitIsAtFault,
            )
            | Self::Format(_)
            | Self::Circle
            | Self::TooManyFiles { .. }
            | Self::TooManyDigits { .. }
            | Self::TooManyEtagCharacters { .. }
            | Self::Answer(_)
            | Self::Runtime(_)
            | Self::NoMemory(_) => false,
        }
    }
}

impl NotFetched {
    /// Whether the program has to hear of this one, whatever else has failed or run out before: its strategy has panicked, there is no memory, or Spruit has made a mistake (decision
    /// 0104, point 1). Storage isn't at fault then, and a later request need not show it again.
    pub(crate) fn must_be_heard(&self) -> bool {
        let is_spruits_mistake = match self {
            Self::Request(RequestError::TaskIsGone | RequestError::SpruitIsAtFault) => true,
            Self::Request(RequestError::Ended { end, .. }) => {
                end.reason == EndReason::NoToken(WhyNoToken::SpruitIsAtFault)
            }
            Self::Request(RequestError::StrategyPanicked(_))
            | Self::Format(_)
            | Self::Circle
            | Self::TooManyFiles { .. }
            | Self::TooManyDigits { .. }
            | Self::TooManyEtagCharacters { .. }
            | Self::Answer(_)
            | Self::Runtime(_)
            | Self::NoMemory(_) => false,
        };
        is_spruits_mistake || self.rank() < Rank::Other
    }
}

impl Ranked for NotFetched {
    /// What storage answers is never a sign.
    fn rank(&self) -> Rank {
        match self {
            Self::Request(RequestError::StrategyPanicked(_)) => Rank::Strategy,
            Self::Request(RequestError::Ended { end, .. }) => match end.reason {
                // Another request that waited for the same token passes the panic on, and this one has failed of it too.
                EndReason::StrategyPanicked | EndReason::NoToken(WhyNoToken::StrategyPanicked) => {
                    Rank::Strategy
                }
                EndReason::Answered
                | EndReason::Failed
                | EndReason::Refused
                | EndReason::GivenUp
                | EndReason::TimeIsUp
                | EndReason::WaitTooLong
                | EndReason::NoToken(
                    WhyNoToken::Refused
                    | WhyNoToken::GivenUp
                    | WhyNoToken::Failed
                    | WhyNoToken::SpruitIsAtFault,
                )
                | EndReason::Cancelled => Rank::Other,
            },
            Self::NoMemory(_) => Rank::Memory,
            Self::Answer(error) if error.why == Unusable::NoMemory => Rank::Memory,
            Self::Request(RequestError::TaskIsGone | RequestError::SpruitIsAtFault)
            | Self::Answer(_)
            | Self::Format(_)
            | Self::Circle
            | Self::TooManyFiles { .. }
            | Self::TooManyDigits { .. }
            | Self::TooManyEtagCharacters { .. }
            | Self::Runtime(_) => Rank::Other,
        }
    }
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
    /// The same for a file that it has, and whose length settles nothing. Otherwise the length stands in the version, as if the list had given it.
    length_fault: Option<Unavailable>,
}

/// The files of the partition by one list.
pub(crate) struct WholeList {
    /// In the order in which they are read, without the folders.
    pub(crate) files: FileList,
    /// How many pages the list had.
    pub(crate) pages: usize,
    /// How many names in the list are almost those of the partition's files.
    pub(crate) almost_fit: usize,
}

/// What a request for these bytes of a listed file asks for.
fn part_of(
    file: FileInTheList<ListedEntry>,
    names: &PartitionNames,
    part: &Range<usize>,
) -> Result<FilePart, NoMoreBytes> {
    let name = names.name_of(&file.order);
    let entry = Entry {
        name: name.map_err(|error| NoMoreBytes::Failed(error.into()))?,
        length: file.version.length,
        etag: file.version.etag.map(str::into_string),
        is_archived: false,
    };
    FilePart::of(&entry, to_u64(part.start)..to_u64(part.end))
        .map_err(|why| NoMoreBytes::Unavailable(why.into()))
}

impl FilesInStorage {
    pub(crate) fn new(storage: Arc<Storage>, names: Arc<PartitionNames>) -> Self {
        Self {
            storage,
            names,
            progress: Progress::default(),
        }
    }
}

impl FileSource for FilesInStorage {
    fn lists(&self) -> Asked<FileList> {
        let (storage, names) = (Arc::clone(&self.storage), Arc::clone(&self.names));
        let progress = self.progress.clone();
        Box::pin(async move { Ok(storage.list_noting(&names, &progress).await?.files) })
    }

    fn length_of(&self, file: &FileInTheList<ListedEntry>) -> Result<usize, NoMoreBytes> {
        // If there is nothing under the name any more, the list's tier says nothing.
        if let Some(why) = file.file.unavailable {
            return Err(NoMoreBytes::Unavailable(why));
        }
        if file.file.is_archived {
            return Err(NoMoreBytes::Unavailable(Unavailable::InArchiveTier));
        }
        if file.version.etag.is_none() {
            return Err(NoMoreBytes::Unavailable(Unavailable::WithoutEtag));
        }
        if let Some(why) = file.file.length_fault {
            return Err(NoMoreBytes::Unavailable(why));
        }
        let length = listed_length(file.version.length)
            .and_then(|length| usize::try_from(length).map_err(|_| NotAsked::TooLong { length }));
        length.map_err(|why| NoMoreBytes::Unavailable(why.into()))
    }

    fn most_of_a_part(&self) -> usize {
        self.storage.most_of_a_part
    }

    fn limit_of_a_request(&self) -> Option<Duration> {
        self.storage.limit
    }

    fn fetches(
        &self,
        file: FileInTheList<ListedEntry>,
        part: Range<usize>,
        limit: Option<Duration>,
    ) -> AskedPart {
        let (storage, names) = (Arc::clone(&self.storage), Arc::clone(&self.names));
        let progress = self.progress.clone();
        Box::pin(async move {
            match part_of(file, &names, &part) {
                Ok(part) => storage.fetches(part, limit, progress).await,
                Err(why) => ArrivedPart {
                    bytes: Vec::new(),
                    no_more: Some(why),
                },
            }
        })
    }

    fn last_progress(&self) -> Option<Instant> {
        self.progress.last()
    }

    fn name_of(&self, file: &FileOrder) -> String {
        // Somebody who reads the error has to see that the name is missing, and not that it is empty.
        let name = self.names.name_of(file);
        name.unwrap_or_else(|_| "(no memory for the name)".to_owned())
    }
}

impl Storage {
    /// Lists the files, and fetches none. It asks storage about each name whose last entry can be a folder, at every list anew.
    pub(crate) async fn list_of(
        &self,
        names: &Arc<PartitionNames>,
    ) -> Result<WholeList, NotFetched> {
        self.list_noting(names, &Progress::default()).await
    }

    /// The same. `progress` hears of each page, and of each answer about a name.
    async fn list_noting(
        &self,
        names: &Arc<PartitionNames>,
        progress: &Progress,
    ) -> Result<WholeList, NotFetched> {
        let Listed {
            files,
            pages,
            almost_fit,
        } = self.lists(names, progress).await?;
        let files = self.sorts_out(files, progress).await?;
        Ok(WholeList {
            files,
            pages,
            almost_fit,
        })
    }

    /// Asks for all names in the container.
    async fn lists(
        &self,
        names: &Arc<PartitionNames>,
        progress: &Progress,
    ) -> Result<Listed, NotFetched> {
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
            progress.is_made();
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
                        length_fault: None,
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
    async fn sorts_out(
        &self,
        files: Listing<Kept>,
        progress: &Progress,
    ) -> Result<FileList, NotFetched> {
        let mut files = files.in_order();
        while let Some(name) = files.next_in_doubt()? {
            let answer = self.what_is(&name).await?;
            progress.is_made();
            let said = match answer {
                Ok(EntryKind::Folder) => {
                    files.is_a_folder();
                    continue;
                }
                Ok(EntryKind::File(said)) => Ok(said),
                Err(why) => Err(why),
            };
            let Some(kept) = files.is_a_file() else {
                continue;
            };
            match said {
                Ok(said) => kept.file.length_fault = said.completes(&mut kept.version).err(),
                Err(why) => kept.file.unavailable = Some(why),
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

    /// Asks for the properties of an entry. If storage refuses them, or answers with something else, that is a fault of this file alone. If the request fails for good after its tries, nobody knows yet what the entry is.
    pub(super) async fn what_is(
        &self,
        name: &str,
    ) -> Result<Result<EntryKind, Unavailable>, NotFetched> {
        let Some(address) = EntryAddress::of(name) else {
            return Ok(Err(Unavailable::NoAddress));
        };
        let question = KindSender::asking(self.container.clone(), address);
        let said = self.asks(RequestKind::ReadFile, question).await?;
        said.map_or_else(
            |error| (unavailable_by(error).map(Err)).ok_or(NotFetched::Answer(error)),
            |kind| Ok(Ok(kind)),
        )
    }

    async fn fetches(
        &self,
        part: FilePart,
        limit: Option<Duration>,
        progress: Progress,
    ) -> ArrivedPart {
        let sender = PartSender::asking(self.container.clone(), part, progress.clone());
        let arrived = sender.arrived();
        let limit = limit.or(self.limit);
        let no_more = match self.asks_within(limit, RequestKind::ReadFile, sender).await {
            Ok(Ok(bytes)) => {
                progress.is_made();
                return ArrivedPart {
                    bytes,
                    no_more: None,
                };
            }
            Ok(Err(error)) => unavailable_by(error).map_or(
                NoMoreBytes::Failed(NotFetched::Answer(error)),
                NoMoreBytes::Unavailable,
            ),
            Err(error) => NoMoreBytes::Failed(error),
        };
        ArrivedPart {
            bytes: arrived.takes_what_counts(),
            no_more: Some(no_more),
        }
    }

    async fn asks<S: Sender>(&self, kind: RequestKind, sender: S) -> Result<S::Answer, NotFetched> {
        self.asks_within(self.limit, kind, sender).await
    }

    async fn asks_within<S: Sender>(
        &self,
        limit: Option<Duration>,
        kind: RequestKind,
        sender: S,
    ) -> Result<S::Answer, NotFetched> {
        let request = Request {
            number: next_request_number(),
            kind,
            limit,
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

/// What the reader is told if an answer says that no more of a file's bytes can be had. The bytes of the file that came before still count. `None` if the failure is no fault of the file.
pub(super) fn unavailable_by(error: AnswerError) -> Option<Unavailable> {
    match error.why {
        Unusable::Changed => Some(Unavailable::Changed),
        Unusable::Gone => Some(Unavailable::Gone),
        Unusable::Archived => Some(Unavailable::InArchiveTier),
        Unusable::Refused => Some(Unavailable::Refused(error.head)),
        Unusable::Unexpected => Some(Unavailable::NotWhatWasAskedFor(error.head)),
        Unusable::TooLarge | Unusable::NoMemory | Unusable::NoRequest => None,
    }
}
