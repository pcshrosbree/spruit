//! What the read of a local file asks of the operating system.

use std::fs::File;
use std::io;

/// An opened file. It is a trait so that tests can have a disk that fails as they tell it to, which no real one does.
pub(crate) trait Disk {
    /// Reads bytes from `place` in the file on, and returns how many there were. 0 means that the file has none there. It
    /// uses no position that loops over the same file would share.
    fn read_at(&self, into: &mut [u8], place: u64) -> io::Result<usize>;

    /// How long the file is now.
    fn length(&self) -> io::Result<u64>;
}

impl Disk for File {
    #[cfg(unix)]
    fn read_at(&self, into: &mut [u8], place: u64) -> io::Result<usize> {
        std::os::unix::fs::FileExt::read_at(self, into, place)
    }

    /// It moves the file's own position, which nothing here uses.
    #[cfg(windows)]
    fn read_at(&self, into: &mut [u8], place: u64) -> io::Result<usize> {
        std::os::windows::fs::FileExt::seek_read(self, into, place)
    }

    /// Other systems have no such call, and no local disk that Spruit is built for. The crate still compiles there.
    #[cfg(not(any(unix, windows)))]
    fn read_at(&self, _into: &mut [u8], _place: u64) -> io::Result<usize> {
        Err(io::ErrorKind::Unsupported.into())
    }

    fn length(&self) -> io::Result<u64> {
        Ok(self.metadata()?.len())
    }
}
