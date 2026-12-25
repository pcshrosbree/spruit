//! How far the decoder has to see to read a header.

use super::header::{self, CODEC_KEY, Entry, MAGIC, SCHEMA_KEY, SYNC_BYTES};
use super::limits::Limits;
use super::map_blocks::MIN_ENTRY_BYTES;
use super::window::{Stop, Window};

/// Goes through a header that arrives in pieces, item by item, and says up to where the next one needs the file.
///
/// It refuses nothing. At the first thing that [`Header::read`](header::Header::read) will refuse, it says that the bytes are
/// enough, and that function then gives the error. So it makes the same checks in the same order (CAP-2), and asks for the
/// bytes of a value only after the checks of its length (CAP-35). It goes on from where it stopped: a header in many small
/// pieces is not read again from its start each time.
#[derive(Debug)]
pub(crate) struct HeaderNeeds {
    max_entries: u64,
    max_entry_bytes: usize,
    next: Item,
    /// Where that item starts.
    place: usize,
    /// The entries of the current map block that are still to come.
    entries_left: u64,
    /// The entries that all map blocks up to here claim.
    total: u64,
    /// Where the current map block ends, if it gives its size.
    block_end: Option<usize>,
    schema: Option<Place>,
    codec: Option<Place>,
}

/// Where a value starts and ends.
type Place = (usize, usize);

#[derive(Debug, Clone, Copy)]
enum Item {
    Magic,
    /// A map block's count, and its size if it gives one.
    MapBlock,
    Key,
    Value(Key),
    SyncMarker,
}

#[derive(Debug, Clone, Copy)]
enum Key {
    Schema,
    Codec,
    Other,
}

impl HeaderNeeds {
    pub(crate) fn new(limits: &Limits) -> Self {
        Self {
            max_entries: limits.max_metadata_entries,
            max_entry_bytes: limits.max_metadata_entry_bytes,
            next: Item::Magic,
            place: 0,
            entries_left: 0,
            total: 0,
            block_end: None,
            schema: None,
            codec: None,
        }
    }

    /// Up to where the file's bytes are needed next, or `None` if [`Header::read`](header::Header::read) can be called.
    /// The window has to hold the file from its first byte.
    pub(crate) fn next(&mut self, window: Window<'_>) -> Option<usize> {
        loop {
            match self.pass(&window) {
                Ok(()) => {}
                Err(Stop::Needs(end)) => return Some(end),
                Err(Stop::Enough) => return None,
            }
        }
    }

    /// Passes over the next item.
    fn pass(&mut self, window: &Window<'_>) -> Result<(), Stop> {
        match self.next {
            Item::Magic => {
                let magic = window.bytes(self.place, MAGIC.len(), window.file_length())?;
                if magic != MAGIC {
                    return Err(Stop::Enough);
                }
                self.go_on(MAGIC.len(), Item::MapBlock);
                Ok(())
            }
            Item::MapBlock => self.pass_map_block(window),
            Item::Key => {
                let (start, end) = self.entry(window)?;
                let key = window.get(start, end).ok_or(Stop::Enough)?;
                let key = match std::str::from_utf8(key).map_err(|_| Stop::Enough)? {
                    SCHEMA_KEY => Key::Schema,
                    CODEC_KEY => Key::Codec,
                    _ => Key::Other,
                };
                self.go_on(end, Item::Value(key));
                Ok(())
            }
            Item::Value(key) => self.pass_value(window, key),
            Item::SyncMarker => {
                window.bytes(self.place, SYNC_BYTES, window.file_length())?;
                Err(Stop::Enough)
            }
        }
    }

    fn go_on(&mut self, place: usize, next: Item) {
        self.place = place;
        self.next = next;
    }

    fn pass_map_block(&mut self, window: &Window<'_>) -> Result<(), Stop> {
        if self.block_end.is_some_and(|end| end != self.place) {
            return Err(Stop::Enough);
        }
        let (count, mut start) = window.long(self.place, window.file_length())?;
        if count == 0 {
            self.check_metadata(window)?;
            self.go_on(start, Item::SyncMarker);
            return Ok(());
        }
        let mut block_end = None;
        let mut entries = count;
        if count < 0 {
            entries = count.checked_neg().ok_or(Stop::Enough)?;
            let (size, after) = window.length(start, window.file_length())?;
            start = after;
            block_end = Some(after.saturating_add(size));
        }
        let entries = entries.cast_unsigned();
        let total = self.total.saturating_add(entries);
        let room = block_end
            .unwrap_or(window.file_length())
            .saturating_sub(start);
        let fits = u64::try_from(room / MIN_ENTRY_BYTES).unwrap_or(u64::MAX);
        if total > self.max_entries || entries > fits {
            return Err(Stop::Enough);
        }
        self.total = total;
        self.entries_left = entries;
        self.block_end = block_end;
        self.go_on(start, Item::Key);
        Ok(())
    }

    fn pass_value(&mut self, window: &Window<'_>, key: Key) -> Result<(), Stop> {
        let value = self.entry(window)?;
        let slot = match key {
            Key::Schema => Some(&mut self.schema),
            Key::Codec => Some(&mut self.codec),
            Key::Other => None,
        };
        if slot.is_some_and(|slot| slot.replace(value).is_some()) {
            return Err(Stop::Enough);
        }
        self.entries_left = self.entries_left.saturating_sub(1);
        let next = if self.entries_left == 0 {
            Item::MapBlock
        } else {
            Item::Key
        };
        self.go_on(value.1, next);
        Ok(())
    }

    /// Where the key or value starts and ends whose length is next, once its bytes are there.
    fn entry(&self, window: &Window<'_>) -> Result<Place, Stop> {
        let input_end = self.block_end.unwrap_or(window.file_length());
        let (length, start) = window.length(self.place, input_end)?;
        if length > self.max_entry_bytes {
            return Err(Stop::Enough);
        }
        window.bytes(start, length, input_end)?;
        Ok((start, start.saturating_add(length)))
    }

    /// What is checked at the metadata's end comes before the sync marker, so nothing of that is asked for if it fails.
    fn check_metadata(&self, window: &Window<'_>) -> Result<(), Stop> {
        let entry = |place: Option<Place>| -> Option<Entry<'_>> {
            let (start, end) = place?;
            Some((start, window.get(start, end)?))
        };
        match header::check_metadata(entry(self.schema), entry(self.codec)) {
            Ok(_) => Ok(()),
            Err(_) => Err(Stop::Enough),
        }
    }
}
