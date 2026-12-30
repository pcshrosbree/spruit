//! One use of each call that a clippy.toml in rust/ forbids, under a comment that names it as the clippy.toml does.
//! `tests/proof.rs` checks that Clippy reports each.

use azure_storage_blob::{BlobClient, BlobContainerClient};

/// The calls that rust/clippy.toml forbids in every crate.
pub fn in_every_crate() {
    // std::time::Instant::now
    let _ = std::time::Instant::now();
    // std::time::Instant::elapsed
    let _ = |x: std::time::Instant| x.elapsed();
    // std::time::SystemTime::now
    let _ = std::time::SystemTime::now();
    // std::time::SystemTime::elapsed
    let _ = |x: std::time::SystemTime| x.elapsed();
    // std::thread::sleep
    std::thread::sleep(std::time::Duration::ZERO);
    // std::sync::mpsc::channel
    drop(std::sync::mpsc::channel::<u8>());
    // std::collections::HashMap::iter
    let _ = |x: &std::collections::HashMap<u8, u8>| x.iter().count();
    // std::collections::HashMap::iter_mut
    let _ = |x: &mut std::collections::HashMap<u8, u8>| x.iter_mut().count();
    // std::collections::HashMap::keys
    let _ = |x: &std::collections::HashMap<u8, u8>| x.keys().count();
    // std::collections::HashMap::into_keys
    let _ = |x: std::collections::HashMap<u8, u8>| x.into_keys().count();
    // std::collections::HashMap::values
    let _ = |x: &std::collections::HashMap<u8, u8>| x.values().count();
    // std::collections::HashMap::values_mut
    let _ = |x: &mut std::collections::HashMap<u8, u8>| x.values_mut().count();
    // std::collections::HashMap::into_values
    let _ = |x: std::collections::HashMap<u8, u8>| x.into_values().count();
    // std::collections::HashMap::drain
    let _ = |x: &mut std::collections::HashMap<u8, u8>| x.drain().count();
    // std::collections::HashMap::extract_if
    let _ = |x: &mut std::collections::HashMap<u8, u8>| x.extract_if(|_, _| true).count();
    // std::collections::HashSet::iter
    let _ = |x: &std::collections::HashSet<u8>| x.iter().count();
    // std::collections::HashSet::drain
    let _ = |x: &mut std::collections::HashSet<u8>| x.drain().count();
    // std::collections::HashSet::extract_if
    let _ = |x: &mut std::collections::HashSet<u8>| x.extract_if(|_| true).count();
    // std::collections::HashSet::difference
    let _ = |x: &std::collections::HashSet<u8>, y: &std::collections::HashSet<u8>| {
        x.difference(y).count()
    };
    // std::collections::HashSet::symmetric_difference
    let _ = |x: &std::collections::HashSet<u8>, y: &std::collections::HashSet<u8>| {
        x.symmetric_difference(y).count()
    };
    // std::collections::HashSet::intersection
    let _ = |x: &std::collections::HashSet<u8>, y: &std::collections::HashSet<u8>| {
        x.intersection(y).count()
    };
    // std::collections::HashSet::union
    let _ =
        |x: &std::collections::HashSet<u8>, y: &std::collections::HashSet<u8>| x.union(y).count();
}

/// Additional calls forbidden in `spruit-envelopes` and `spruit-eventhubs`. They panic on a wrong place, range, length or size.
pub fn in_crates_that_read_outside_bytes() {
    // slice::split_at
    let _ = |x: &[u8]| x.split_at(1).0.len();
    // slice::split_at_mut
    let _ = |x: &mut [u8]| x.split_at_mut(1).0.len();
    // str::split_at
    let _ = |x: &str| x.split_at(1).0.len();
    // str::split_at_mut
    let _ = |x: &mut str| x.split_at_mut(1).0.len();
    // slice::copy_from_slice
    let _ = |x: &mut [u8], y: &[u8]| x.copy_from_slice(y);
    // slice::clone_from_slice
    let _ = |x: &mut [u8], y: &[u8]| x.clone_from_slice(y);
    // slice::swap_with_slice
    let _ = |x: &mut [u8], y: &mut [u8]| x.swap_with_slice(y);
    // slice::chunks
    let _ = |x: &[u8]| x.chunks(1).count();
    // slice::chunks_mut
    let _ = |x: &mut [u8]| x.chunks_mut(1).count();
    // slice::chunks_exact
    let _ = |x: &[u8]| x.chunks_exact(1).count();
    // slice::chunks_exact_mut
    let _ = |x: &mut [u8]| x.chunks_exact_mut(1).count();
    // slice::rchunks
    let _ = |x: &[u8]| x.rchunks(1).count();
    // slice::rchunks_mut
    let _ = |x: &mut [u8]| x.rchunks_mut(1).count();
    // slice::rchunks_exact
    let _ = |x: &[u8]| x.rchunks_exact(1).count();
    // slice::rchunks_exact_mut
    let _ = |x: &mut [u8]| x.rchunks_exact_mut(1).count();
    // slice::windows
    let _ = |x: &[u8]| x.windows(1).count();
    // slice::swap
    let _ = |x: &mut [u8]| x.swap(0, 1);
    // slice::rotate_left
    let _ = |x: &mut [u8]| x.rotate_left(1);
    // slice::rotate_right
    let _ = |x: &mut [u8]| x.rotate_right(1);
    // slice::copy_within
    let _ = |x: &mut [u8]| x.copy_within(1.., 0);
    // std::vec::Vec::drain
    let _ = |x: &mut Vec<u8>| x.drain(..1).count();
    // std::vec::Vec::splice
    let _ = |x: &mut Vec<u8>| x.splice(..1, [0]).count();
    // std::vec::Vec::extend_from_within
    let _ = |x: &mut Vec<u8>| x.extend_from_within(..1);
    // std::vec::Vec::split_off
    let _ = |x: &mut Vec<u8>| x.split_off(1);
    // std::vec::Vec::insert
    let _ = |x: &mut Vec<u8>| x.insert(1, 1);
    // std::vec::Vec::remove
    let _ = |x: &mut Vec<u8>| x.remove(1);
    // std::vec::Vec::swap_remove
    let _ = |x: &mut Vec<u8>| x.swap_remove(1);
}

/// Additional calls forbidden in `spruit-eventhubs` alone.
pub fn in_spruit_eventhubs() {
    // azure_storage_blob::clients::BlobContainerClient::list_blobs
    let _ = |x: &BlobContainerClient| x.list_blobs(None).is_ok();
    // azure_storage_blob::clients::BlobContainerClient::get_properties
    let _ = |x: &BlobContainerClient| drop(x.get_properties(None));
    // azure_storage_blob::clients::BlobContainerClient::exists
    let _ = |x: &BlobContainerClient| drop(x.exists());
    // azure_storage_blob::clients::BlobClient::download
    let _ = |x: &BlobClient| drop(x.download(None));
    // azure_storage_blob::clients::BlobClient::download_into
    let _ = |x: &BlobClient, y: &mut [u8]| drop(x.download_into(y, None));
    // azure_storage_blob::clients::BlobClient::get_properties
    let _ = |x: &BlobClient| drop(x.get_properties(None));
    // azure_storage_blob::clients::BlobClient::exists
    let _ = |x: &BlobClient| drop(x.exists());
}
