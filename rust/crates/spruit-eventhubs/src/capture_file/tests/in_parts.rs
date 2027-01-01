//! A file that comes in parts gives what it gives as a whole, wherever its parts end (CAP-35). The expected side is a read of the whole file.

use std::fs;
use std::ops::Range;
use std::path::{Path, PathBuf};

use crate::capture::limits::Limits;
use crate::capture_file::{CaptureFile, FileInParts, Stored};
use crate::event::batch::EventBatch;
use crate::partition::tests::numbered;
use crate::{CaptureErrorKind, ReadError};

/// What came out of a file: where each block began, with its events as they are stored, and how it ended.
#[derive(Debug, PartialEq)]
struct Outcome {
    blocks: Vec<(usize, String)>,
    end: String,
}

fn shown(events: &EventBatch) -> String {
    let events = events.stored().events().map(|event| {
        let system: Vec<_> = event.system_properties().collect();
        let own: Vec<_> = event.properties().collect();
        format!(
            "{} {} {} {system:?} {own:?} {:?}",
            event.sequence_number(),
            event.offset(),
            event.enqueued_time_utc(),
            event.body()
        )
    });
    events.collect::<Vec<_>>().join("\n")
}

/// Gives the same words for the same error, its place in the file included.
fn ended(error: &ReadError) -> String {
    format!("{error:?}")
}

fn whole(file: &[u8], limits: Limits) -> Outcome {
    let mut blocks = Vec::new();
    let end = match CaptureFile::open_with(file, limits) {
        Err(error) => ended(&error),
        Ok(file) => {
            let mut file = file.events();
            loop {
                let mut events = EventBatch::new();
                match file.read_stored(&mut events) {
                    Ok(true) => blocks.push((file.block_offset(), shown(&events))),
                    Ok(false) => break "end".to_owned(),
                    Err(error) => break ended(&error),
                }
            }
        }
    };
    Outcome { blocks, end }
}

/// The same for a file in parts, and which bytes it asked for. `comes` says how many of those come.
fn by_parts(
    file: &[u8],
    part: usize,
    limits: Limits,
    mut comes: impl FnMut(&Range<usize>) -> usize,
) -> (Outcome, Vec<Range<usize>>) {
    let mut read = FileInParts::new(file.len(), part, limits);
    let (mut blocks, mut asked) = (Vec::new(), Vec::new());
    let mut there = 0;
    let end = loop {
        let mut events = EventBatch::new();
        match read.read_stored(&mut events) {
            Ok(Stored::Block) => blocks.push((read.block_offset(), shown(&events))),
            Ok(Stored::End) => break "end".to_owned(),
            Ok(Stored::Missing(missing)) => {
                // Each byte is asked for once, in the order of the file, and none behind its end.
                assert_eq!(missing.start, there);
                assert!(missing.start < missing.end && missing.end <= file.len());
                assert!(missing.len() <= part);
                assert!(shown(&events).is_empty(), "nothing has happened yet");
                let count = comes(&missing);
                read.takes(&file[there..there + count]).unwrap();
                there += count;
                asked.push(missing);
            }
            Err(error) => break ended(&error),
        }
    };
    (Outcome { blocks, end }, asked)
}

fn in_parts(file: &[u8], part: usize, limits: Limits) -> (Outcome, Vec<Range<usize>>) {
    by_parts(file, part, limits, Range::len)
}

/// All shared files: sound ones, and damaged ones.
fn shared_files() -> Vec<PathBuf> {
    let root = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata");
    let mut folders = vec![root.join("capture"), root.join("stream")];
    let mut files = Vec::new();
    while let Some(folder) = folders.pop() {
        for entry in fs::read_dir(folder).unwrap() {
            let path = entry.unwrap().path();
            if path.is_dir() {
                folders.push(path);
            } else if path
                .extension()
                .is_some_and(|extension| extension == "avro")
            {
                files.push(path);
            }
        }
    }
    files.sort();
    files
}

fn limits() -> [Limits; 3] {
    let low = Limits {
        max_block_bytes: 150,
        max_block_records: 2,
        ..Limits::default()
    };
    let low_for_the_header = Limits {
        max_metadata_entry_bytes: 20,
        ..Limits::default()
    };
    [Limits::default(), low, low_for_the_header]
}

/// Parts of one byte, of odd sizes, of the whole file, and those that end exactly where a block does, one byte before that and one behind it.
#[test]
fn a_shared_file_in_parts_of_any_size_gives_the_same_blocks_and_the_same_error() {
    let files = shared_files();
    assert!(files.len() > 200, "{} files", files.len());
    let mut faults = 0;
    for path in files {
        let file = fs::read(&path).unwrap();
        for limits in limits() {
            let expected = whole(&file, limits);
            faults += usize::from(expected.end != "end");
            let mut sizes = vec![1, 2, 7, 64, 1_000, file.len(), usize::MAX];
            for (block, _) in expected.blocks.iter().take(4) {
                sizes.extend([block - 1, *block, block + 1]);
            }
            for part in sizes.into_iter().filter(|part| *part > 0) {
                let (given, _) = in_parts(&file, part, limits);
                assert_eq!(given, expected, "{} in parts of {part}", path.display());
            }
        }
    }
    assert!(faults > 100, "{faults} faults");
}

/// Blocks without events stand one behind the other, and each is cut at each of its bytes. A missing byte is no fault, and no block is passed over.
#[test]
fn a_file_that_is_cut_at_any_byte_goes_on_there() {
    let sound = numbered(&[&[], &[], &[], &[5], &[], &[6, 7]]);
    let mut damaged = sound.clone();
    *damaged.last_mut().unwrap() ^= 1;
    for file in [sound, damaged] {
        let expected = whole(&file, Limits::default());
        assert!(expected.blocks.len() >= 5);
        for cut in 1..file.len() {
            let mut parts = [cut, file.len() - cut].into_iter();
            let (given, asked) = by_parts(&file, usize::MAX, Limits::default(), |_| {
                parts.next().unwrap()
            });
            assert_eq!(given, expected, "cut behind {cut} bytes");
            assert_eq!(asked, [0..file.len(), cut..file.len()]);
        }
    }
}

/// A block claims a megabyte, and the list says that the file has as much. Until the bytes have come, the claim takes no memory.
#[test]
fn a_claimed_length_takes_no_room_before_its_bytes_come() {
    const CLAIMED: usize = 1_000_000;
    const PART: usize = 1_000;
    let mut file = numbered(&[]);
    // One record, and the length in Avro's form.
    file.push(2);
    let mut left = CLAIMED * 2;
    while left >= 128 {
        file.push(u8::try_from(left % 128 + 128).unwrap());
        left /= 128;
    }
    file.push(u8::try_from(left).unwrap());
    let claims_from = file.len();
    file.resize(claims_from + CLAIMED + 16, 0);
    let mut read = FileInParts::new(file.len(), PART, Limits::default());
    let mut there = 0;
    while there < file.len() {
        let missing = match read.read_stored(&mut EventBatch::new()) {
            Ok(Stored::Missing(missing)) => missing,
            other => panic!("{other:?} behind {there} bytes"),
        };
        assert_eq!(missing, there..(there + PART).min(file.len()));
        there = missing.end;
        read.takes(&file[missing]).unwrap();
        assert!(read.room() <= there, "room for {} of {there}", read.room());
    }
    assert!(read.read_stored(&mut EventBatch::new()).is_err());
}

/// The bytes of blocks that are over make room for those that come. So a long file takes no more than a block and a part.
#[test]
fn the_room_does_not_grow_with_the_file() {
    const PART: usize = 300;
    let numbers: Vec<[u8; 1]> = (1..60).map(|number| [number]).collect();
    let blocks: Vec<&[u8]> = numbers.iter().map(|number| &number[..]).collect();
    let file = numbered(&blocks);
    let [header, one] = [numbered(&[]).len(), numbered(&[&[1]]).len()];
    let most = header.max(one - header) + PART;
    assert!(file.len() > 5 * most, "{} bytes", file.len());
    let mut read = FileInParts::new(file.len(), PART, Limits::default());
    loop {
        match read.read_stored(&mut EventBatch::new()).unwrap() {
            Stored::Missing(missing) => read.takes(&file[missing]).unwrap(),
            Stored::Block => {}
            Stored::End => break,
        }
        assert!(read.room() <= most, "room for {} bytes", read.room());
    }
}

/// A program that lowers the limit for a block gets smaller requests, as from a disk.
#[test]
fn nothing_is_asked_for_further_ahead_than_a_block_may_be_long() {
    let file = numbered(&[&[1], &[2], &[3], &[4], &[5], &[6]]);
    let [header, one] = [numbered(&[]).len(), numbered(&[&[1]]).len()];
    let limits = Limits {
        max_block_bytes: one - header,
        ..Limits::default()
    };
    let (given, asked) = in_parts(&file, usize::MAX, limits);
    assert_eq!(given, whole(&file, limits));
    assert_eq!(given.end, "end");
    // The header's first look needs its four bytes, and nothing more is known yet.
    assert_eq!(asked[0], 0..4 + limits.max_block_bytes);
    for missing in &asked {
        // What the decoder needs is the header's next piece at most, or a block.
        assert!(
            missing.len() <= header + limits.max_block_bytes,
            "{missing:?}"
        );
        assert!(missing.end - missing.start < file.len() / 2, "{asked:?}");
    }
}

/// The same for an entry of the header: the length of the schema is refused before one of its bytes is asked for.
#[test]
fn an_entry_of_the_header_over_the_limit_is_not_asked_for() {
    let file = numbered(&[&[1]]);
    let limits = Limits {
        max_metadata_entry_bytes: 20,
        ..Limits::default()
    };
    let (given, asked) = in_parts(&file, 1, limits);
    assert_eq!(given, whole(&file, limits));
    assert!(
        given
            .end
            .contains(&format!("{:?}", CaptureErrorKind::LimitExceeded))
    );
    // The schema is most of the header.
    let end = asked.last().unwrap().end;
    assert!(end < numbered(&[]).len() / 2, "{end} bytes");
}

/// The block's length is refused before one of its bytes is asked for (CAP-32).
#[test]
fn a_block_over_the_limit_is_not_asked_for() {
    let file = numbered(&[&[1], &[2, 3, 4, 5, 6, 7, 8, 9]]);
    let one = numbered(&[&[1]]).len();
    let limits = Limits {
        max_block_bytes: one - numbered(&[]).len(),
        ..Limits::default()
    };
    let (given, asked) = in_parts(&file, 1, limits);
    assert_eq!(given, whole(&file, limits));
    assert!(
        given
            .end
            .contains(&format!("{:?}", CaptureErrorKind::LimitExceeded))
    );
    // Its count, and the two bytes of its length.
    assert_eq!(asked.last().unwrap().end, one + 3);
}
