//! Where a read gets its files: those that it begins with, and those that have come since.

use std::ops::Range;
use std::pin::Pin;
use std::time::Duration;

use tokio::time::Instant;

use super::listed_file::Unavailable;
use super::new_files::FileInTheList;
use super::which_error::{Rank, Ranked, first_of};
use crate::names::partition_names::FileOrder;
use crate::storage::partition_files::{ListedEntry, NotFetched};

/// All files of the partition by one list, in their order.
pub(crate) type FileList = Vec<FileInTheList<ListedEntry>>;

/// A request that is under way. It owns what it needs, so the read can keep it over a call that the program drops.
pub(crate) type Asked<A> = Pin<Box<dyn Future<Output = Result<A, NotFetched>> + Send>>;

/// As [`Asked`], for a part of a file.
pub(crate) type AskedPart = Pin<Box<dyn Future<Output = ArrivedPart> + Send>>;

/// What has come of a request for a part of a file.
pub(crate) struct ArrivedPart {
    /// From the beginning of the part. They count, also if the request has failed.
    pub(crate) bytes: Vec<u8>,
    /// Why the rest doesn't come. `None` if the part is whole.
    pub(crate) no_more: Option<NoMoreBytes>,
}

/// Why no further bytes of a file come.
#[derive(Debug)]
pub(crate) enum NoMoreBytes {
    /// The file isn't there any more as it was listed.
    Unavailable(Unavailable),
    /// The request has failed for good, or none could be made. Somebody has to act, or another read can help.
    Failed(NotFetched),
}

impl NoMoreBytes {
    /// The failure of the request, if it goes before an error of this rank (decision 0200).
    pub(super) fn goes_before(this: &mut Option<Self>, other: Rank) -> Option<NotFetched> {
        let goes_first = |this: &mut Self| matches!(this, Self::Failed(why) if why.rank() < other);
        match this.take_if(goes_first)? {
            Self::Failed(why) => Some(why),
            Self::Unavailable(_) => None,
        }
    }

    /// For a read that ends with an error: of this and an earlier failure that waits, the one that goes first.
    pub(super) fn or_what_waits(this: Option<Self>, waits: Option<NotFetched>) -> Option<Self> {
        match (this, waits) {
            (Some(Self::Failed(why)), waits) => Some(Self::Failed(first_of(why, waits))),
            (_, Some(waits)) => Some(Self::Failed(waits)),
            (this, None) => this,
        }
    }
}

/// The files of one partition, whenever they are asked for. Storage is one, and the tests of the joined read have another.
///
/// Each try and each wait of a request is behind this. If one of these requests fails, it has failed for good, and no try of it is left. What follows is the read's own matter.
///
/// It is used through `dyn`: that costs nothing here, since each call is a request, and a type parameter would run through the code of every start.
pub(crate) trait FileSource: Send {
    /// Lists them anew.
    fn lists(&self) -> Asked<FileList>;

    /// How long a file is by the list, or why it isn't asked for.
    fn length_of(&self, file: &FileInTheList<ListedEntry>) -> Result<usize, NoMoreBytes>;

    /// How many bytes one request asks for at most.
    fn most_of_a_part(&self) -> usize;

    /// Fetches these bytes of a file, in the version that was listed. They are at least one, and none is behind its end.
    /// Whoever implements this gives no byte outside the part, and as many of its first ones as count: nobody checks that behind it.
    /// The request with all its tries may take so long, or as long as any other one if this is `None`.
    fn fetches(
        &self,
        file: FileInTheList<ListedEntry>,
        part: Range<usize>,
        limit: Option<Duration>,
    ) -> AskedPart;

    /// How long any request may take, with all its tries. `None` for no limit.
    fn limit_of_a_request(&self) -> Option<Duration>;

    /// When a request last brought what it had asked for, or bytes of a file that no earlier try of it has brought (decision 0186, point 8). `None` if none has yet.
    fn last_progress(&self) -> Option<Instant>;

    /// For an error. The list has no names, since it can have ten million files.
    fn name_of(&self, file: &FileOrder) -> String;
}
