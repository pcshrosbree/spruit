//! One page of the list of files in a container.

use azure_storage_blob::models::{AccessTier, BlobItem, ListBlobsResponse};

use super::Unusable;

/// Which page of a listing.
#[derive(Debug, Clone, Default)]
pub(crate) struct WhichPage {
    /// The names begin with it.
    pub(crate) prefix: String,
    /// The listing begins at this name.
    pub(crate) start_name: Option<String>,
    /// Where the page before this one said that it begins. `None` for the first one.
    pub(crate) marker: Option<String>,
}

/// One page of a listing. Folders are among its entries.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct ListPage {
    pub(crate) entries: Vec<Entry>,
    /// The marker of the next page. `None` if this is the last one.
    pub(crate) next: Option<String>,
}

/// What a listing says of a file, or of a folder.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct Entry {
    pub(crate) name: String,
    /// How many bytes it has. A folder has none.
    pub(crate) length: Option<u64>,
    /// Without its pair of quotes. `None` too if it is empty or has a character that does not belong in one.
    pub(crate) etag: Option<String>,
    /// It is in the archive tier, from which nothing can be read.
    pub(crate) is_archived: bool,
}

impl Entry {
    /// Its length does not tell a folder from a file. Then its properties have to be asked for, but only if its name is that of a file to
    /// read. This does not look at the name: whoever asks does so first (decision 0122, point 2).
    pub(crate) fn can_be_a_folder(&self) -> bool {
        self.length.is_none_or(|length| length == 0)
    }
}

impl TryFrom<ListBlobsResponse> for ListPage {
    type Error = Unusable;

    fn try_from(page: ListBlobsResponse) -> Result<Self, Unusable> {
        Ok(Self {
            entries: page
                .blob_items
                .into_iter()
                .map(Entry::try_from)
                .collect::<Result<_, _>>()?,
            next: page.next_marker.filter(|marker| !marker.is_empty()),
        })
    }
}

impl TryFrom<BlobItem> for Entry {
    type Error = Unusable;

    fn try_from(item: BlobItem) -> Result<Self, Unusable> {
        let name = item.name.ok_or(Unusable::Unexpected)?;
        let properties = item.properties.unwrap_or_default();
        // No file is longer than what fits into .NET's number, and both libraries refuse the same (decision 0121).
        if properties
            .content_length
            .is_some_and(|length| i64::try_from(length).is_err())
        {
            return Err(Unusable::Unexpected);
        }
        Ok(Self {
            name,
            length: properties.content_length,
            etag: properties
                .etag
                .and_then(|etag| without_quotes(etag.as_ref())),
            is_archived: matches!(properties.access_tier, Some(AccessTier::Archive)),
        })
    }
}

/// Storage writes an ETag with a pair of quotes or without. One with a quote anywhere else is half understood, so it guards nothing.
/// Nor does one with a character that is not a visible one of ASCII: HTTP has no place for it in an ETag, or does not say which bytes it
/// is, and an ETag is for the header of a request.
fn without_quotes(etag: &str) -> Option<String> {
    let inside = etag
        .strip_prefix('"')
        .and_then(|rest| rest.strip_suffix('"'))
        .unwrap_or(etag);
    let is_usable = !inside.is_empty()
        && inside
            .bytes()
            .all(|byte| byte.is_ascii_graphic() && byte != b'"');
    is_usable.then(|| inside.to_owned())
}
