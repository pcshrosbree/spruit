//! Where a read gets its files: those that it begins with, and those that have come since.

use std::pin::Pin;

use super::listed_file::Unavailable;
use super::new_files::FileInTheList;
use crate::names::partition_names::FileOrder;
use crate::storage::partition_files::{ListedEntry, NotFetched};

/// All files of the partition by one list, in their order.
pub(crate) type FileList = Vec<FileInTheList<ListedEntry>>;

/// A request that is under way. It owns what it needs, so the read can keep it over a call that the program drops.
pub(crate) type Asked<A> = Pin<Box<dyn Future<Output = Result<A, NotFetched>> + Send>>;

/// The files of one partition, whenever they are asked for. Storage is one, and the tests of the joined read have another.
///
/// Each try and each wait of a request is behind this. If one of these fails, it has failed for good, and the read ends.
///
/// It is used through `dyn`: that costs nothing here, since each call is a request, and a type parameter would run through the code of every start.
pub(crate) trait FileSource: Send {
    /// Lists them anew.
    fn lists(&self) -> Asked<FileList>;

    /// Fetches one, whole, in the version that was listed.
    fn fetches(&self, file: FileInTheList<ListedEntry>) -> Asked<Result<Vec<u8>, Unavailable>>;

    /// For an error. The list has no names, since it can have ten million files.
    fn name_of(&self, file: &FileOrder) -> String;
}
