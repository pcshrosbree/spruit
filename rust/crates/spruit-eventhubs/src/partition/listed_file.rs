//! A file as the listing of a partition gives it.

/// One file of a partition, with what the reader gets when it asks for its bytes.
#[derive(Clone, Copy)]
pub(crate) struct ListedFile<'f> {
    /// The blob's name, as the list has it. The reader clears it of secrets before an error gets it.
    pub(crate) name: &'f str,
    pub(crate) content: Content<'f>,
}

#[derive(Clone, Copy)]
pub(crate) enum Content<'f> {
    /// All of the file's bytes.
    Bytes(&'f [u8]),
    /// None of them can be had.
    Unavailable(Unavailable),
}

/// Why none of a file's bytes can be had (ITEM-22).
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
pub(crate) enum Unavailable {
    #[error("the file has changed since it was listed")]
    Changed,
    #[error("the file is no longer there")]
    Gone,
    #[error("the file is in the archive tier, and has to be restored before it can be read")]
    InArchiveTier,
    /// So nobody could tell the listed version from another one, and no byte is asked for (decision 0072, point 7).
    #[error("the list of files has no usable ETag for the file, so it can't be read")]
    #[cfg_attr(
        not(feature = "storage"),
        allow(dead_code, reason = "only a list from storage has ETags")
    )]
    WithoutEtag,
}
