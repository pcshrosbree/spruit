//! The way in for the project's own trial runs against a real storage account, until there is a public reader.
//!
//! Beside the crate's own tests, only a build with `--cfg spruit_first_read` has this. It can change or go at any time.

use std::fmt;
use std::sync::Arc;
use std::time::Duration;

use azure_core::credentials::TokenCredential;

use super::answer_head::AnswerHead;
use super::container::{Container, NoContainer};
use super::file_part::MOST_OF_A_PART;
use super::partition_files::{
    FilesInStorage, ListBounds, NotFetched, Storage, WhichFiles, WholeList,
};
use super::token_keeper::TokenKeeper;
use crate::capture::limits::Limits;
use crate::date_clock::since_1970;
use crate::event::EventHubsEvent;
use crate::names::format::DEFAULT;
use crate::names::partition_names::PartitionNames;
use crate::partition::Item;
use crate::partition::fetched_files::{FetchedFiles, FilesNext, NoMoreFiles};
use crate::partition::files_error::FilesError;
use crate::partition::listed_file::Unavailable;
use crate::read_error::ReadError;
use crate::retry::StorageMemory;
use crate::retry::backoff::Backoff;
use crate::retry::programs_own::Shared;
use crate::retry::run::RequestError;
use crate::retry::strategy::RetryStrategy;
use crate::setting::{SettingFault, check_hub, check_namespace};

/// The time for each request with all its tries, as a program gets it if it chooses none (decision 0093).
const LIMIT: Duration = Duration::from_secs(300);

/// Which files to read.
#[derive(Clone, Copy)]
pub struct FirstReadSource<'s> {
    /// The address of the container, with `https`. Its host is a name, or an IPv4 address, and can have a port.
    ///
    /// Its path has letters, digits and hyphens, and perhaps a `$` in front of a part. No slash stands at its end.
    pub container: &'s str,
    /// The name of the Event Hubs namespace, as it stands in the names of the files: letters, digits and hyphens. It is not the
    /// namespace's host name.
    pub namespace: &'s str,
    /// The name of the hub: letters, digits, periods, hyphens and underscores.
    pub hub: &'s str,
    /// The number of the partition, without a zero in front.
    pub partition: &'s str,
}

/// Without the settings: one can hold a secret by mistake, and none is checked yet.
impl fmt::Debug for FirstReadSource<'_> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("FirstReadSource").finish_non_exhaustive()
    }
}

/// What the read gives, in its order.
pub enum FirstReadItem<'i> {
    /// An event.
    Event {
        /// The event with its body and properties.
        event: EventHubsEvent<'i>,
        /// Its offset, which the event doesn't show.
        offset: &'i str,
    },
    /// Events may be missing here. The reason is the word that the specification has for it.
    Gap(&'static str),
}

/// Without the offset, which is the event's contents (see the event's own).
impl fmt::Debug for FirstReadItem<'_> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::Event { event, .. } => f.debug_tuple("Event").field(event).finish(),
            Self::Gap(reason) => f.debug_tuple("Gap").field(reason).finish(),
        }
    }
}

/// What the read has met.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct FirstReadCounts {
    /// Events that came out.
    pub events: u64,
    /// Gap items that came out.
    pub gaps: u64,
    /// Files of the partition in the list.
    pub files: usize,
    /// Names in the list that are almost those of the partition's files.
    pub almost_fit: usize,
    /// Pages of the list.
    pub pages: usize,
}

/// Why the read ended before the end of the files. It has no text of storage's or of the library's, and no name.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct FirstReadError {
    /// What kind of error it is, in Spruit's own words.
    pub kind: String,
    /// The status of the answer that ended the read, if one did. `None` too for a file that has changed, is gone or is in the archive tier: there, the kind says it.
    pub status: Option<u16>,
    /// Storage's error code, if Spruit knows it.
    pub code: Option<String>,
    /// What had come before it. All are zero if the files could not be listed.
    pub counts: FirstReadCounts,
}

impl FirstReadError {
    fn of(kind: &str, head: Option<AnswerHead>) -> Self {
        let code = head.and_then(|head| head.code);
        Self {
            kind: kind.to_owned(),
            status: head.map(|head| head.status),
            code: code.map(|code| format!("{code:?}")),
            counts: FirstReadCounts::default(),
        }
    }

    /// Names the setting and what is wrong with it, and never what it is (decision 0059, point 5).
    fn of_setting(name: &str, fault: SettingFault) -> Self {
        Self::of(&format!("{name}: {fault:?}"), None)
    }
}

/// Reads all Capture files of one partition, with Capture's own name format, from the first event to the end of the last file.
///
/// # Errors
///
/// If the files can't be listed, fetched or read.
pub async fn first_read(
    source: FirstReadSource<'_>,
    credential: Arc<dyn TokenCredential>,
    each: impl FnMut(FirstReadItem<'_>),
) -> Result<FirstReadCounts, FirstReadError> {
    let storage = Arc::new(storage_of(source.container, credential)?);
    reads(storage, source, each).await
}

/// Storage as a program gets it that chooses nothing.
pub(crate) fn storage_of(
    container: &str,
    credential: Arc<dyn TokenCredential>,
) -> Result<Storage, FirstReadError> {
    let hub = Arc::<StorageMemory>::default();
    let strategy: Arc<dyn RetryStrategy> = Arc::<Backoff>::default();
    let keeper = TokenKeeper::new(
        credential,
        Arc::clone(&strategy),
        Arc::clone(&hub),
        since_1970,
    );
    let container = Container::at(container, Arc::new(keeper)).map_err(|why| match why {
        NoContainer::Address(fault) => FirstReadError::of_setting("address", fault),
        NoContainer::Client => FirstReadError::of("no-client", None),
    })?;
    Ok(Storage {
        container,
        hub,
        strategy: Shared::of(strategy),
        limit: Some(LIMIT),
        bounds: ListBounds::default(),
        most_of_a_part: MOST_OF_A_PART,
    })
}

/// The same for a server in a test.
pub(super) async fn reads(
    storage: Arc<Storage>,
    source: FirstReadSource<'_>,
    mut each: impl FnMut(FirstReadItem<'_>),
) -> Result<FirstReadCounts, FirstReadError> {
    let (list, names) = list_of(&storage, source).await?;
    let mut counts = FirstReadCounts {
        files: list.files.len(),
        almost_fit: list.almost_fit,
        pages: list.pages,
        ..FirstReadCounts::default()
    };
    let source = FilesInStorage::new(storage, names);
    let mut files = FetchedFiles::from_the_earliest(list.files.len(), Limits::default());
    loop {
        files.are_there().await;
        match files.next(&source, &list.files) {
            FilesNext::AfterAPart => {}
            FilesNext::Give(Item::Events(events)) => {
                for event in events.events() {
                    counts.events = counts.events.saturating_add(1);
                    let offset = event.offset();
                    each(FirstReadItem::Event { event, offset });
                }
            }
            FilesNext::Give(Item::Gap(gap)) => {
                counts.gaps = counts.gaps.saturating_add(1);
                each(FirstReadItem::Gap(gap.reason.word()));
            }
            FilesNext::Fail(why) => {
                let mut told = match why {
                    NoMoreFiles::File(error) => of_a_file(&error),
                    NoMoreFiles::Request(error) => of(&error),
                };
                told.counts = counts;
                return Err(told);
            }
            FilesNext::End => return Ok(counts),
        }
    }
}

/// Lists the files of the partition. The names are those by which they are fetched.
pub(crate) async fn list_of(
    storage: &Storage,
    source: FirstReadSource<'_>,
) -> Result<(WholeList, Arc<PartitionNames>), FirstReadError> {
    // With another name, the read would look like that of an empty partition.
    check_namespace(source.namespace)
        .map_err(|fault| FirstReadError::of_setting("namespace", fault))?;
    check_hub(source.hub).map_err(|fault| FirstReadError::of_setting("hub", fault))?;
    // The same holds for the partition: Capture writes no zero in front.
    let number = source
        .partition
        .parse::<u32>()
        .map(|number| number.to_string());
    if number.as_deref() != Ok(source.partition) {
        return Err(FirstReadError::of("partition", None));
    }
    let which = WhichFiles {
        format: DEFAULT,
        namespace: source.namespace,
        hub: source.hub,
        partition: source.partition,
    };
    let names = which.names().map_err(|error| of(&error.into()))?;
    let list = storage.list_of(&names).await.map_err(|error| of(&error))?;
    Ok((list, names))
}

fn of(error: &NotFetched) -> FirstReadError {
    match error {
        NotFetched::Format(_) => FirstReadError::of("name-format", None),
        NotFetched::Circle => FirstReadError::of("list-in-a-circle", None),
        NotFetched::NoMemory(_) => FirstReadError::of("out-of-memory", None),
        NotFetched::TooManyFiles { .. } => FirstReadError::of("too-many-files", None),
        NotFetched::TooManyDigits { .. } => FirstReadError::of("too-many-digits", None),
        NotFetched::TooManyEtagCharacters { .. } => {
            FirstReadError::of("too-many-etag-characters", None)
        }
        NotFetched::Answer(answer) => {
            FirstReadError::of(&format!("answer: {:?}", answer.why), answer.head)
        }
        NotFetched::Request(request) => match request {
            RequestError::Ended { end, head } => {
                let kind = format!("request: {:?}, after {:?}", end.reason, end.last_failure);
                FirstReadError::of(&kind, *head)
            }
            // What it panicked with is the program's own, and isn't looked at.
            RequestError::StrategyPanicked(_) => FirstReadError::of("strategy-panicked", None),
            RequestError::TaskIsGone => FirstReadError::of("runtime-ended", None),
            RequestError::SpruitIsAtFault => FirstReadError::of("spruit-is-at-fault", None),
        },
        NotFetched::Runtime(_) => FirstReadError::of("no-tokio-runtime", None),
    }
}

fn of_a_file(error: &FilesError) -> FirstReadError {
    let head = if let FilesError::Unavailable(file) = error {
        match file.why {
            Unavailable::Refused(head) | Unavailable::NotWhatWasAskedFor(head) => head,
            Unavailable::Changed
            | Unavailable::Gone
            | Unavailable::InArchiveTier
            | Unavailable::WithoutEtag
            | Unavailable::Empty
            | Unavailable::LengthNotKnown
            | Unavailable::NoAddress
            | Unavailable::TooLong { .. } => None,
        }
    } else {
        None
    };
    FirstReadError::of(&kind_of(error), head)
}

pub(crate) fn kind_of(error: &FilesError) -> String {
    match error {
        FilesError::Read(ReadError::Capture(error)) => format!("capture: {:?}", error.kind()),
        FilesError::Read(ReadError::OutOfMemory) => "out-of-memory".to_owned(),
        FilesError::Read(ReadError::Io(_)) => "io".to_owned(),
        // What an error says of an answer stands beside the kind.
        FilesError::Unavailable(file) if matches!(file.why, Unavailable::Refused(_)) => {
            "unavailable: Refused".to_owned()
        }
        FilesError::Unavailable(file) if matches!(file.why, Unavailable::NotWhatWasAskedFor(_)) => {
            "unavailable: NotWhatWasAskedFor".to_owned()
        }
        FilesError::Unavailable(file) => format!("unavailable: {:?}", file.why),
        FilesError::OffsetNotFound { .. } => "offset-not-found".to_owned(),
        FilesError::PositionMismatch(_) => "position-mismatch".to_owned(),
    }
}
