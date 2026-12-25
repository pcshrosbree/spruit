//! An allocator that counts, and hands every call to the system's.

use std::alloc::{GlobalAlloc, Layout, System};
use std::backtrace::Backtrace;
use std::cell::{Cell, RefCell};
use std::collections::BTreeMap;

/// What has been counted so far on this thread.
#[derive(Debug, Clone, Copy, Default)]
pub struct Counts {
    /// New allocations, zeroed ones included.
    pub allocs: u64,
    /// Allocations that were asked to change their size.
    pub reallocs: u64,
    pub frees: u64,
    /// Bytes asked for: the whole size of a new allocation, and the new size of a changed one.
    pub bytes: u64,
    /// Bytes in use.
    pub live: i64,
    /// The most bytes in use since the last [`reset_peak`].
    pub peak: i64,
}

thread_local! {
    static COUNTS: Cell<Counts> = const { Cell::new(Counts {
        allocs: 0, reallocs: 0, frees: 0, bytes: 0, live: 0, peak: 0,
    }) };
    /// Whether each call's place is noted. Off while a place is being noted, which allocates too.
    static NOTING: Cell<bool> = const { Cell::new(false) };
    static PLACES: RefCell<BTreeMap<String, (u64, u64)>> = const { RefCell::new(BTreeMap::new()) };
}

pub struct Counting;

#[global_allocator]
static ALLOCATOR: Counting = Counting;

fn change(update: impl FnOnce(&mut Counts)) {
    COUNTS.with(|cell| {
        let mut counts = cell.get();
        update(&mut counts);
        counts.peak = counts.peak.max(counts.live);
        cell.set(counts);
    });
}

fn asked_for(size: usize) {
    if NOTING.replace(false) {
        let place = place();
        PLACES.with_borrow_mut(|places| {
            let entry = places.entry(place).or_default();
            entry.0 += 1;
            entry.1 += size as u64;
        });
        NOTING.set(true);
    }
}

/// The two innermost lines of the library's source in the call that allocates. The names of functions don't do: one that is
/// inlined comes without its module.
fn place() -> String {
    const LIBRARY: &str = "spruit-eventhubs/src/";
    let trace = Backtrace::force_capture().to_string();
    let ours: Vec<&str> = trace
        .lines()
        .filter_map(|line| line.trim().strip_prefix("at "))
        .filter_map(|line| line.split_once(LIBRARY).map(|(_, place)| place))
        .take(2)
        .collect();
    if ours.is_empty() {
        "outside the library".to_owned()
    } else {
        ours.join(" < ")
    }
}

// SAFETY: every call goes to the system's allocator with the same arguments, and its answer is returned as it is.
unsafe impl GlobalAlloc for Counting {
    unsafe fn alloc(&self, layout: Layout) -> *mut u8 {
        change(|counts| {
            counts.allocs += 1;
            counts.bytes += layout.size() as u64;
            counts.live += layout.size() as i64;
        });
        asked_for(layout.size());
        // SAFETY: the caller keeps the rules of `GlobalAlloc::alloc`, which are the same.
        unsafe { System.alloc(layout) }
    }

    unsafe fn alloc_zeroed(&self, layout: Layout) -> *mut u8 {
        change(|counts| {
            counts.allocs += 1;
            counts.bytes += layout.size() as u64;
            counts.live += layout.size() as i64;
        });
        asked_for(layout.size());
        // SAFETY: as above.
        unsafe { System.alloc_zeroed(layout) }
    }

    unsafe fn realloc(&self, old: *mut u8, layout: Layout, size: usize) -> *mut u8 {
        change(|counts| {
            counts.reallocs += 1;
            counts.bytes += size as u64;
            counts.live += size as i64 - layout.size() as i64;
        });
        asked_for(size);
        // SAFETY: as above.
        unsafe { System.realloc(old, layout, size) }
    }

    unsafe fn dealloc(&self, old: *mut u8, layout: Layout) {
        change(|counts| {
            counts.frees += 1;
            counts.live -= layout.size() as i64;
        });
        // SAFETY: as above.
        unsafe { System.dealloc(old, layout) }
    }
}

pub fn counts() -> Counts {
    COUNTS.get()
}

/// Makes what is in use now the largest so far.
pub fn reset_peak() {
    COUNTS.with(|cell| {
        let mut counts = cell.get();
        counts.peak = counts.live;
        cell.set(counts);
    });
}

/// Turns the noting of places on or off.
pub fn note_places(on: bool) {
    NOTING.set(on);
}

/// Each place, with its number of calls and the bytes it asked for.
pub fn places() -> Vec<(String, (u64, u64))> {
    PLACES.with_borrow(|places| places.iter().map(|(k, v)| (k.clone(), *v)).collect())
}
