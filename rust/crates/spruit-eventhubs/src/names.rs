//! Which names in a listing are those of a partition's files, their order, and which name formats are refused (ITEM-23). No file is
//! opened for it, and a name from storage can be anything.

mod characters;
pub(crate) mod format;
pub(crate) mod listing;
mod machine;
pub(crate) mod partition_names;
#[cfg(test)]
#[allow(
    clippy::unwrap_used,
    clippy::panic,
    clippy::indexing_slicing,
    clippy::arithmetic_side_effects,
    reason = "a test reports failure by panicking"
)]
mod tests;
