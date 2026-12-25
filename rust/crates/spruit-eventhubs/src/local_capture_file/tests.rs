//! The read of a local file from a disk that does as it is told. What real files, folders and pipes give is in
//! `tests/read_a_local_file.rs`.

use std::cell::{Cell, RefCell};
use std::fmt::Debug;
use std::fs;
use std::io::{self, Read};
use std::path::{Path, PathBuf};

use proptest::prelude::*;
use serde_json::Value;

use super::LocalCaptureFile;
use super::disk::Disk;
use super::disk_source::DiskSource;
use super::opened_file::OpenedFile;
use crate::canonical_form::written;
use crate::capture::blocks::Blocks;
use crate::capture::header::Header;
use crate::capture::header_needs::HeaderNeeds;
use crate::capture::limits::{Limits, to_u64};
use crate::capture::tests::stored::{MapForm, sample};
use crate::capture::tests::{CODEC_KEY, SCHEMA_KEY, block, count, deflate, entry, header};
use crate::capture::window::Window;
use crate::event::batch::ReadState;
use crate::{CaptureErrorKind, CaptureFile, CaptureFormatError, EventHubsEvent, ReadError};

/// What one read asks for at least.
const READ_BYTES: usize = 64 * 1024;
const NAME: &str = "events.avro";

/// A disk with one file on it. It writes down every call.
struct Told {
    file: Vec<u8>,
    /// How long it says that the file is, in place of the truth. `None` if that call fails.
    length: Cell<Option<usize>>,
    /// The most bytes that one read brings.
    at_most: usize,
    /// A read that asks for bytes from here on fails.
    fails_from: usize,
    /// The number of the read that a signal breaks off, counted from 0.
    broken_off: Option<usize>,
    /// Where each read started, and how much it asked for.
    reads: RefCell<Vec<(usize, usize)>>,
    /// How often it was asked for the length.
    lengths: Cell<usize>,
}

impl Told {
    /// One that does everything right.
    fn new(file: Vec<u8>) -> Self {
        Self {
            length: Cell::new(Some(file.len())),
            file,
            at_most: usize::MAX,
            fails_from: usize::MAX,
            broken_off: None,
            reads: RefCell::default(),
            lengths: Cell::new(0),
        }
    }
}

impl Disk for &Told {
    fn read_at(&self, into: &mut [u8], place: u64) -> io::Result<usize> {
        let place = usize::try_from(place).unwrap();
        self.reads.borrow_mut().push((place, into.len()));
        if self.broken_off == Some(self.reads.borrow().len() - 1) {
            return Err(io::ErrorKind::Interrupted.into());
        }
        if place + into.len() > self.fails_from {
            return Err(io::Error::other(FAILS));
        }
        let there = self.file.get(place..).unwrap_or_default();
        let length = there.len().min(into.len()).min(self.at_most);
        (&there[..length]).read(into)
    }

    fn length(&self) -> io::Result<u64> {
        self.lengths.set(self.lengths.get() + 1);
        let length = self.length.get();
        length
            .map(|length| length as u64)
            .ok_or_else(|| io::Error::other("the length fails"))
    }
}

fn opened(disk: &Told) -> OpenedFile<&Told> {
    OpenedFile::new(disk, NAME.into()).unwrap()
}

/// A file with a schema that Spruit reads.
fn file(codec: &[u8], blocks: &[Vec<u8>]) -> Vec<u8> {
    let root = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/stream");
    let known = fs::read(root.join("hole-between-two-blocks/blobs/events.avro")).unwrap();
    let known = Header::read(Window::whole(&known), &Limits::default()).unwrap();
    let schema = entry(SCHEMA_KEY, known.schema_json.as_bytes());
    [header(&[schema, entry(CODEC_KEY, codec)]), blocks.concat()].concat()
}

/// An event whose body has so many bytes. They differ from their neighbours, and from those of other events.
fn record(sequence_number: i64, body: usize) -> Vec<u8> {
    let first = usize::try_from(sequence_number).unwrap();
    let mut event = sample(sequence_number);
    event.body = Some((first..first + body).map(any_byte).collect());
    event.record(MapForm::Plain)
}

fn any_byte(place: usize) -> u8 {
    u8::try_from(place % 251).unwrap()
}

/// A block of one event.
fn event(sequence_number: i64, body: usize) -> Vec<u8> {
    block(1, &record(sequence_number, body))
}

fn small_events(numbers: std::ops::RangeInclusive<i64>) -> Vec<Vec<u8>> {
    numbers.map(|number| event(number, 5)).collect()
}

/// The events of a read, and how it ended.
type Seen<T> = (Vec<T>, Result<(), ReadError>);

/// The numbers of the events.
fn read(disk: &Told, limits: Limits) -> Seen<i64> {
    read_as(disk, limits, |event| event.sequence_number())
}

/// Reads the file as `LocalCaptureFile` and its loop do.
fn read_as<T>(disk: &Told, limits: Limits, form: fn(EventHubsEvent<'_>) -> T) -> Seen<T> {
    let file = opened(disk);
    let (framing, schema) = match file.read_header(&limits) {
        Ok(read) => read,
        Err(error) => return (Vec::new(), Err(error)),
    };
    let mut events = file.events(framing, schema, limits);
    let mut state = ReadState::default();
    let mut found = Vec::new();
    loop {
        match events.read_block(&mut state) {
            Ok(Some(block)) => {
                found.extend(block.events.events().map(form));
                if let Some(fault) = block.fault {
                    let error = events.unusable(&fault, state.last_sequence_number());
                    return (found, Err(events.confirm(error)));
                }
            }
            Ok(None) => return (found, Ok(())),
            Err(error) => return (found, Err(events.confirm(error))),
        }
    }
}

fn read_from_memory(file: &[u8], limits: Limits) -> Seen<Value> {
    let mut found = Vec::new();
    let end = CaptureFile::open_with(file, limits).and_then(|file| {
        file.blocks().try_for_each(|block| {
            found.extend(block?.events().map(all_of));
            Ok(())
        })
    });
    (found, end)
}

fn read_from_disk(path: &Path) -> Seen<Value> {
    let mut found = Vec::new();
    let end = LocalCaptureFile::open(path).and_then(|file| {
        file.blocks().try_for_each(|block| {
            found.extend(block?.events().map(all_of));
            Ok(())
        })
    });
    (found, end)
}

/// All that an event has, in the form of the shared cases.
fn all_of(event: EventHubsEvent<'_>) -> Value {
    written(event, true)
}

/// The error as it prints, without the file's name.
fn words(error: &CaptureFormatError) -> String {
    let words = error.to_string();
    let named = error.file_name().map(|name| format!("{name}: "));
    match named.and_then(|name| words.strip_prefix(&name)) {
        Some(rest) => rest.to_owned(),
        None => words,
    }
}

/// All that an error about the file says but the file's name, which the bytes in memory do not have.
fn fault(end: Result<(), ReadError>) -> Option<impl PartialEq + Debug> {
    match end {
        Ok(()) => None,
        Err(ReadError::Capture(error)) => Some((
            words(&error),
            error.kind(),
            error.offset(),
            error.record(),
            error.data_offset(),
            error.limit(),
            error.sequence_number(),
            error.last_sequence_number(),
        )),
        Err(error @ (ReadError::OutOfMemory | ReadError::Io(_))) => panic!("{error}"),
    }
}

fn is_io(end: &Result<(), ReadError>, words: &str) -> bool {
    matches!(end, Err(ReadError::Io(error)) if error.to_string() == words)
}

const CHANGED: &str = "the file has changed since it was opened";
const FAILS: &str = "the disk fails";

/// So that a file of many small blocks does not cost a call each.
#[test]
fn small_blocks_come_with_one_read() {
    let disk = Told::new(file(b"null", &small_events(1..=9)));
    let (numbers, end) = read(&disk, Limits::default());

    assert!(end.is_ok(), "{end:?}");
    assert_eq!(numbers, Vec::from_iter(1..=9));
    // One for `open`, and one for the loop.
    let blocks = disk.file.len() - file(b"null", &[]).len();
    let first = file(b"null", &[]).len();
    assert_eq!(
        *disk.reads.borrow(),
        [(0, disk.file.len()), (first, blocks)]
    );
}

/// Its end shows that no block can come, and the bytes before it have been read.
#[test]
fn a_file_that_ends_with_its_header_is_not_read_again() {
    let disk = Told::new(file(b"null", &[]));
    let (numbers, end) = read(&disk, Limits::default());

    assert_eq!(numbers, [0; 0]);
    assert!(matches!(end, Err(ReadError::Capture(_))), "{end:?}");
    assert_eq!(*disk.reads.borrow(), [(0, disk.file.len())]);
}

/// A block larger than a read is asked for in full once its size is known, and the next one starts a new read.
#[test]
fn a_large_block_comes_with_a_read_of_its_own() {
    let large = event(1, 2 * READ_BYTES);
    let next = event(2, 2 * READ_BYTES);
    let start = file(b"null", &[]).len();
    let (second, end) = (start + large.len(), start + large.len() + next.len());
    let disk = Told::new(file(b"null", &[large, next]));

    let (numbers, result) = read(&disk, Limits::default());

    assert!(result.is_ok(), "{result:?}");
    assert_eq!(numbers, [1, 2]);
    let ahead = start + READ_BYTES;
    let later = second + READ_BYTES;
    assert_eq!(
        *disk.reads.borrow(),
        [
            (0, READ_BYTES),
            (start, READ_BYTES),
            (ahead, second - ahead),
            (second, READ_BYTES),
            (later, end - later),
        ]
    );
}

/// CAP-35: what is read ahead is never more than the limit for one stored block.
#[test]
fn no_more_than_one_block_is_read_ahead() {
    let limits = Limits {
        max_block_bytes: 200,
        ..Limits::default()
    };
    let disk = Told::new(file(b"null", &small_events(1..=9)));

    let (numbers, end) = read(&disk, limits);

    assert!(end.is_ok(), "{end:?}");
    assert_eq!(numbers.len(), 9);
    // The first look at a block is for one byte.
    let start = file(b"null", &[]).len();
    let first = disk
        .reads
        .borrow()
        .iter()
        .find(|read| read.0 == start)
        .copied();
    assert_eq!(first, Some((start, 201)));
    // The first look at the file is for the four bytes that it starts with.
    assert_eq!(disk.reads.borrow()[0], (0, 204));
}

/// CAP-35: the memory does not grow with the file. The bytes of the last step are there, and those of the first one are gone
/// after the second read.
#[test]
fn bytes_that_have_been_passed_are_let_go() {
    const STEP: usize = 1000;
    let bytes: Vec<u8> = (0..4 * READ_BYTES)
        .map(|place| u8::try_from(place % 251).unwrap())
        .collect();
    let disk = Told::new(bytes.clone());
    let file = opened(&disk);
    let mut source = DiskSource::new(&file, 0, &Limits::default());
    for place in (0..bytes.len() - STEP).step_by(STEP) {
        let end = place + STEP;
        let step = |window: Window<'_>| window.get(place, end).is_none().then_some(end);
        let window = source.bring(place, step).unwrap();
        assert_eq!(window.get(place, end), Some(&bytes[place..end]), "{place}");
        if place > READ_BYTES {
            assert_eq!(window.get(0, 1), None, "{place}");
        }
    }
    assert_eq!(disk.reads.borrow().len(), 4);
    assert!(source.room() < 2 * READ_BYTES, "{}", source.room());
}

/// Its bytes come behind those that are kept from the read before, in a buffer that has to grow for them.
#[test]
fn a_block_larger_than_all_before_it_keeps_its_bytes() {
    let mut blocks = small_events(1..=5);
    blocks.push(event(6, 3 * READ_BYTES));
    blocks.push(event(7, 5 * READ_BYTES));
    blocks.push(event(8, 5));
    let disk = Told::new(file(b"null", &blocks));

    let (given, end) = read_as(&disk, Limits::default(), all_of);

    assert!(end.is_ok(), "{end:?}");
    let (events, _) = read_from_memory(&disk.file, Limits::default());
    assert_eq!(events.len(), 8);
    assert!(given == events, "other events");
}

/// CAP-37: the length is the one that the file had when it was opened.
#[test]
fn nothing_is_asked_for_beyond_the_length_that_the_file_had() {
    let whole = file(b"null", &small_events(1..=3));
    let length = whole.len();
    let disk = Told::new([whole, vec![1; 99]].concat());
    disk.length.set(Some(length));

    let (numbers, end) = read(&disk, Limits::default());

    assert!(end.is_ok(), "{end:?}");
    assert_eq!(numbers, [1, 2, 3]);
    let ends = disk.reads.borrow().iter().map(|read| read.0 + read.1).max();
    assert_eq!(ends, Some(length));
}

#[test]
fn a_read_that_brings_fewer_bytes_goes_on() {
    let mut disk = Told::new(file(b"null", &small_events(1..=3)));
    disk.at_most = 7;
    let (numbers, end) = read(&disk, Limits::default());

    assert!(end.is_ok(), "{end:?}");
    assert_eq!(numbers, [1, 2, 3]);
}

/// The file has lost its last two bytes since it was opened.
#[test]
fn a_read_without_bytes_before_the_files_length_is_a_change() {
    let mut disk = Told::new(file(b"null", &small_events(1..=3)));
    disk.file.truncate(disk.file.len() - 2);
    let (numbers, end) = read(&disk, Limits::default());

    assert_eq!(numbers, [1, 2]);
    assert!(is_io(&end, CHANGED), "{end:?}");
}

/// The blocks before the failure are read without the bytes behind it.
#[test]
fn a_failure_ahead_waits_until_its_bytes_are_needed() {
    let blocks = small_events(1..=3);
    let whole = file(b"null", &blocks);
    let third = whole.len() - blocks[2].len();
    let mut disk = Told::new(whole);
    disk.fails_from = third;

    let (numbers, end) = read(&disk, Limits::default());

    assert_eq!(numbers, [1, 2]);
    assert!(is_io(&end, FAILS), "{end:?}");
    // The third block's bytes have not been asked for alone, so its first one is, and once.
    let reads = disk.reads.borrow();
    let last: Vec<_> = reads.iter().filter(|read| read.0 == third).collect();
    assert_eq!(last, [&(third, 1)]);
}

/// CAP-36: a failed read is not tried again. Each one can take a disk seconds, and there can be many small blocks before the
/// bad place. So after the first failure the loop asks for what it needs and for nothing ahead.
#[test]
fn a_loop_reads_nothing_ahead_after_a_failure() {
    /// A block's count, and its size in two bytes. Each byte is asked for alone, since only it says whether another follows.
    const NUMBERS: usize = 3;
    let blocks = small_events(1..=6);
    let whole = file(b"null", &blocks);
    let start = file(b"null", &[]).len();
    let mut disk = Told::new(whole);
    disk.fails_from = disk.file.len() - blocks[5].len();

    let (numbers, end) = read(&disk, Limits::default());

    assert_eq!(numbers, [1, 2, 3, 4, 5]);
    assert!(is_io(&end, FAILS), "{end:?}");
    let mut expected = vec![(start, disk.file.len() - start)];
    let mut place = start;
    for block in &blocks[..5] {
        expected.extend((0..NUMBERS).map(|number| (place + number, 1)));
        expected.push((place + NUMBERS, block.len() - NUMBERS));
        place += block.len();
    }
    // What is needed fails now, and that ends the read.
    expected.push((place, 1));
    let reads = disk.reads.borrow();
    let from_the_loop = reads.iter().position(|read| *read == expected[0]).unwrap();
    assert_eq!(reads[from_the_loop..], expected);
}

/// A damaged block that is there in full counts, and not the failure behind it.
#[test]
fn a_fault_before_the_failure_is_the_error() {
    let mut blocks = small_events(1..=3);
    *blocks[1].last_mut().unwrap() ^= 1;
    let whole = file(b"null", &blocks);
    let third = whole.len() - blocks[2].len();
    let mut disk = Told::new(whole);
    disk.fails_from = third;

    let (numbers, end) = read(&disk, Limits::default());

    assert_eq!(numbers, [1]);
    let Err(ReadError::Capture(error)) = end else {
        panic!("{end:?}");
    };
    assert_eq!(error.kind(), CaptureErrorKind::BadSyncMarker);
}

/// The block ends with the file, so nothing is ahead of it.
#[test]
fn a_failure_of_what_is_needed_is_not_tried_again() {
    let large = event(1, 2 * READ_BYTES);
    let whole = file(b"null", &[large]);
    let start = file(b"null", &[]).len();
    let ahead = start + READ_BYTES;
    let mut disk = Told::new(whole);
    disk.fails_from = disk.file.len() - 1;

    let (numbers, end) = read(&disk, Limits::default());

    assert_eq!(numbers, [0; 0]);
    assert!(is_io(&end, FAILS), "{end:?}");
    assert_eq!(
        disk.reads.borrow()[1..],
        [(start, READ_BYTES), (ahead, disk.file.len() - ahead)]
    );
}

/// One byte earlier, it fails in the header.
#[test]
fn the_header_is_read_also_if_the_disk_fails_behind_it() {
    let whole = file(b"null", &small_events(1..=1));
    let start = file(b"null", &[]).len();
    let mut disk = Told::new(whole);

    disk.fails_from = start;
    assert!(opened(&disk).read_header(&Limits::default()).is_ok());

    disk.fails_from = start - 1;
    let end = opened(&disk).read_header(&Limits::default());
    assert!(is_io(&end.map(|_| ()), FAILS));
}

/// Nothing has failed, so the reader still reads ahead after it.
#[test]
fn a_read_that_a_signal_breaks_off_is_made_again() {
    let blocks = [event(1, 2 * READ_BYTES), event(2, 2 * READ_BYTES)];
    let start = file(b"null", &[]).len();
    let second = start + blocks[0].len();
    let mut disk = Told::new(file(b"null", &blocks));
    // The first read is the header's, and the second one is the loop's first.
    disk.broken_off = Some(1);

    let (numbers, end) = read(&disk, Limits::default());

    assert!(end.is_ok(), "{end:?}");
    assert_eq!(numbers, [1, 2]);
    let ahead = start + READ_BYTES;
    assert_eq!(
        disk.reads.borrow()[1..5],
        [
            (start, READ_BYTES),
            (start, READ_BYTES),
            (ahead, second - ahead),
            (second, READ_BYTES),
        ]
    );
}

fn damaged() -> Vec<u8> {
    let mut blocks = small_events(1..=2);
    *blocks[1].last_mut().unwrap() ^= 1;
    file(b"null", &blocks)
}

#[test]
fn a_fault_is_reported_with_the_files_name_if_the_length_is_the_same() {
    let disk = Told::new(damaged());
    let (numbers, end) = read(&disk, Limits::default());

    assert_eq!(numbers, [1]);
    let Err(ReadError::Capture(error)) = end else {
        panic!("{end:?}");
    };
    assert_eq!(error.file_name(), Some(NAME));
    assert_eq!(error.last_sequence_number(), Some(1));
    // Once as it was opened, and once for the fault.
    assert_eq!(disk.lengths.get(), 2);
}

/// The length is another one, or cannot be had, when the fault is found.
#[test]
fn a_fault_in_a_file_of_another_length_is_an_io_error() {
    for (length, words) in [
        (Some(damaged().len() + 1), CHANGED),
        (Some(damaged().len() - 1), CHANGED),
        (None, "the length fails"),
    ] {
        let disk = Told::new(damaged());
        let file = opened(&disk);
        disk.length.set(length);
        let error = CaptureFile::open(b"").map(|_| ()).unwrap_err();
        let given = Err(file.confirm(error));
        assert!(is_io(&given, words), "{given:?}");
    }
}

/// Its length can be another one by then, or cannot be had. The error says what went wrong first.
#[test]
fn an_error_that_is_not_about_the_file_needs_no_length() {
    let disk = Told::new(damaged());
    let file = opened(&disk);
    disk.length.set(None);

    let given = file.confirm(ReadError::OutOfMemory);
    assert!(matches!(given, ReadError::OutOfMemory), "{given:?}");
    let given = Err(file.confirm(ReadError::Io(io::Error::other(FAILS))));
    assert!(is_io(&given, FAILS), "{given:?}");
    assert_eq!(disk.lengths.get(), 1);
}

/// The path is looked at before, and a device can take the file's place in between.
#[test]
#[cfg(unix)]
fn an_opened_file_that_is_not_regular_is_an_io_error() {
    let regular = Path::new("Cargo.toml");
    assert!(super::open_regular(regular, |path| fs::File::open(path)).is_ok());
    let error = super::open_regular(regular, |_| fs::File::open("/dev/null")).unwrap_err();
    assert_eq!(error.kind(), io::ErrorKind::InvalidInput);
}

/// CAP-35, with every file that the two languages share. The cases themselves say what is right.
#[test]
fn every_shared_file_gives_from_disk_what_it_gives_from_memory() {
    const AT_LEAST: usize = 200;
    // Relative, so that the folder that the repository is in has no part in the error's name for the file.
    let mut files = Vec::new();
    files_below(Path::new("../../../testdata"), &mut files);
    assert!(files.len() >= AT_LEAST, "{} files", files.len());
    for path in &files {
        let name = path.display();
        let (events, end) = read_from_memory(&fs::read(path).unwrap(), Limits::default());
        let (given, given_end) = read_from_disk(path);
        assert_eq!(given, events, "{name}");
        if let Err(ReadError::Capture(error)) = &given_end {
            assert_eq!(error.file_name(), path.to_str());
        }
        assert_eq!(fault(given_end), fault(end), "{name}");
    }
}

/// Every Capture file in the folder and below it.
fn files_below(folder: &Path, found: &mut Vec<PathBuf>) {
    for entry in fs::read_dir(folder).unwrap() {
        let path = entry.unwrap().path();
        if path.is_dir() {
            files_below(&path, found);
        } else if path
            .extension()
            .is_some_and(|extension| extension == "avro")
        {
            found.push(path);
        }
    }
}

/// `open` meets such a fault too.
#[test]
fn a_fault_in_the_header_of_a_file_of_another_length_is_an_io_error() {
    let disk = Told::new(vec![b'x'; 9]);
    let file = opened(&disk);
    disk.length.set(Some(10));
    let end = file.read_header(&Limits::default()).map(|_| ());
    assert!(is_io(&end, CHANGED), "{end:?}");
}

#[test]
fn the_length_is_asked_for_once_if_there_is_no_fault() {
    let disk = Told::new(file(b"null", &small_events(1..=3)));
    let (_, end) = read(&disk, Limits::default());

    assert!(end.is_ok(), "{end:?}");
    assert_eq!(disk.lengths.get(), 1);
}

/// More than a buffer can have on any system, so nothing is tried.
#[test]
fn memory_that_cannot_be_had_is_an_error() {
    const LENGTH: usize = usize::MAX;
    let disk = Told::new(Vec::new());
    disk.length.set(Some(LENGTH));
    let file = opened(&disk);
    let mut source = DiskSource::new(&file, 0, &Limits::default());

    let given = source.bring(0, |_| Some(LENGTH)).map(|_| ());

    assert!(matches!(given, Err(ReadError::OutOfMemory)), "{given:?}");
    assert!(disk.reads.borrow().is_empty());
}

/// An opened file knows its length as the system's own size type, which is too small there.
#[test]
#[cfg(target_pointer_width = "32")]
fn a_file_too_long_for_the_system_is_an_io_error() {
    #[derive(Debug)]
    struct Long;
    impl Disk for Long {
        fn read_at(&self, _: &mut [u8], _: u64) -> io::Result<usize> {
            panic!("nothing is read");
        }
        fn length(&self) -> io::Result<u64> {
            Ok(1 << 32)
        }
    }
    let error = OpenedFile::new(Long, NAME.into()).unwrap_err();
    assert_eq!(error.to_string(), "the file is too long for this system");
}

/// Blocks of two events, which can be packed.
fn blocks(packed: bool, bodies: &[usize]) -> Vec<Vec<u8>> {
    let two = |(number, body): (usize, &usize)| {
        let records = [2 * number, 2 * number + 1].map(|number| record(count(number), *body));
        let data = records.concat();
        block(2, &if packed { deflate(&data) } else { data })
    };
    bodies.iter().enumerate().map(two).collect()
}

/// What has to come from a disk that fails from a place on: the events, and whether the failure ends the read. The source has no
/// part in it. The decoder is asked, with the whole file at hand, how far it would have to see.
fn due(input: &[u8], limits: Limits, fails_from: usize) -> (Vec<Value>, bool) {
    let there = |end: usize| Window::part(&input[..end], 0, input.len());
    let (mut found, mut end) = (Vec::new(), 0);
    let mut needs = HeaderNeeds::new(&limits);
    while let Some(next) = needs.next(there(end)) {
        if next > fails_from {
            return (found, true);
        }
        end = next;
    }
    let Ok(file) = CaptureFile::open_with(input, limits) else {
        return (found, false);
    };
    let header = Header::read(Window::whole(input), &limits).unwrap();
    let mut blocks = Blocks::new(header.framing, limits);
    let mut given = file.blocks().peekable();
    loop {
        while let Some(next) = blocks.needs(there(end)) {
            if next > fails_from {
                return (found, true);
            }
            end = next;
        }
        let Ok(Some(block)) = blocks.read(Window::whole(input)) else {
            return (found, false);
        };
        let (offset, is_empty, after) = (block.offset, block.count == 0, block.after);
        blocks.pass(after);
        if is_empty {
            continue;
        }
        let Some(Ok(events)) = given.next() else {
            return (found, false);
        };
        found.extend(events.events().map(all_of));
        // The error of an event at fault comes before another block is asked for.
        if let Some(Err(ReadError::Capture(error))) = given.peek()
            && error.offset() == Some(to_u64(offset))
        {
            return (found, false);
        }
    }
}

proptest! {
    /// How the disk brings a file changes nothing, and a failure ends the read where its bytes are needed.
    ///
    /// **What this checks:** the events and the error are those of the same bytes in memory. If the disk fails from a place on,
    /// all events come out whose blocks end before that place, and the end is the disk's error if the decoder needs more.
    ///
    /// **Why random inputs matter:** the bytes that are kept are moved, added to and passed over at places that depend on the
    /// sizes of the blocks, of the reads and of what each read brings. A wrong byte shows only in some of them.
    ///
    /// **Parameters:** `packed`: the codec. `bodies`: the size of the two bodies in each block. `changes`: up to 2 bytes that
    /// are set to another value. `ahead`: the limit for one stored block, which is how far it reads ahead. It is lower than some
    /// of the blocks are long. `at_most`: how much a read brings. `fails_from`: where the disk begins to fail; it does in half of
    /// the cases.
    #[test]
    fn a_file_on_a_disk_gives_what_it_gives_in_memory(
        packed in any::<bool>(),
        bodies in prop::collection::vec(0..400_usize, 0..=6),
        changes in prop::collection::vec((any::<prop::sample::Index>(), any::<u8>()), 0..=2),
        ahead in 300..1200_usize,
        at_most in prop_oneof![Just(usize::MAX), 1..600_usize],
        fails_from in prop::option::of(any::<prop::sample::Index>()),
    ) {
        let limits = Limits { max_block_bytes: ahead, ..Limits::default() };
        let mut input = file(if packed { b"deflate" } else { b"null" }, &blocks(packed, &bodies));
        for (place, byte) in changes {
            let place = place.index(input.len());
            input[place] = byte;
        }
        let (events, end) = read_from_memory(&input, limits);
        let mut disk = Told::new(input);
        disk.at_most = at_most;
        if let Some(place) = fails_from {
            disk.fails_from = place.index(disk.file.len());
        }

        let (given, given_end) = read_as(&disk, limits, all_of);

        let (expected, fails) = due(&disk.file, limits, disk.fails_from);
        prop_assert_eq!(&given, &expected);
        prop_assert_eq!(is_io(&given_end, FAILS), fails, "{:?}", given_end);
        if !fails {
            prop_assert_eq!(given, events);
            prop_assert_eq!(fault(given_end), fault(end));
        }
    }
}
