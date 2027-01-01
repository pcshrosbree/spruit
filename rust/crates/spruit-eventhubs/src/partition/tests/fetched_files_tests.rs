//! Files that come in parts, one of which can break off. What comes out is held against a read from memory of the bytes that came.

use std::task::{Context, Waker};

use proptest::prelude::*;

use super::memory_read_tests::shown;
use super::numbered;
use super::shelf::{Break, Shelf};
use crate::capture::limits::Limits;
use crate::partition::Item;
use crate::partition::fetched_files::{FetchedFiles, FilesNext, NoMoreFiles};
use crate::partition::file_source::NoMoreBytes;
use crate::partition::files_error::FilesError;
use crate::partition::listed_file::{Content, ListedFile, Unavailable};
use crate::partition::memory_read::MemoryRead;
use crate::storage::partition_files::NotFetched;

/// How a read ended.
#[derive(Debug, PartialEq, Eq)]
enum End {
    /// Also behind the error of a file, which is among the items.
    Over,
    TheRequestFailed,
}

/// Reads the whole shelf from the earliest event on.
async fn read(shelf: &Shelf) -> (Vec<Result<Item, FilesError>>, End) {
    let list = shelf.list();
    let mut files = FetchedFiles::from_the_earliest(list.len(), Limits::default());
    let mut items = Vec::new();
    loop {
        files.are_there().await;
        match files.next(shelf, &list) {
            FilesNext::AfterAPart => {}
            FilesNext::Give(item) => items.push(Ok(item)),
            FilesNext::Fail(NoMoreFiles::File(error)) => items.push(Err(error)),
            FilesNext::Fail(NoMoreFiles::Request(_)) => return (items, End::TheRequestFailed),
            FilesNext::End => return (items, End::Over),
        }
    }
}

/// The name that the shelf gives the file at this place.
fn name(place: usize) -> String {
    format!("{}.avro", (place + 1) * 10)
}

fn listed<'f>(name: &'f str, content: &'f Result<Vec<u8>, Unavailable>) -> ListedFile<'f> {
    ListedFile {
        name,
        content: match content {
            Ok(bytes) => Content::Bytes(bytes),
            Err(why) => Content::Unavailable(*why),
        },
    }
}

fn from_memory(files: &[(String, Result<Vec<u8>, Unavailable>)]) -> Vec<Result<Item, FilesError>> {
    let files: Vec<_> = files
        .iter()
        .map(|(name, content)| listed(name, content))
        .collect();
    MemoryRead::from_the_earliest(&files, Limits::default()).collect()
}

/// The files of a list, each with the numbers of its blocks. The numbers go up by one or two, so there are gaps too.
fn files_of(steps: &[Vec<Vec<bool>>]) -> Vec<Vec<Vec<u8>>> {
    let mut last = 0;
    let mut next = |skips: &bool| {
        last += 1 + u8::from(*skips);
        last
    };
    steps
        .iter()
        .map(|file| {
            file.iter()
                .map(|block| block.iter().map(&mut next).collect())
                .collect()
        })
        .collect()
}

fn bytes_of(blocks: &[Vec<u8>]) -> Vec<u8> {
    numbered(&blocks.iter().map(Vec::as_slice).collect::<Vec<_>>())
}

fn run<F: Future>(future: F) -> F::Output {
    let runtime = tokio::runtime::Builder::new_current_thread().build();
    runtime.unwrap().block_on(future)
}

proptest! {
    /// Files in parts give what the same files give from memory, up to the byte where one breaks off.
    ///
    /// **What this checks:** without a break, the items are the same. With one, the events of all blocks come out that have come whole, and then the failure: the one of the
    /// request, or that the file has changed, with the place where a new read can start.
    ///
    /// **Why random inputs matter:** whether a byte is missing depends on where the parts and the blocks end, and on where the file breaks off in both.
    ///
    /// **Parameters:** `steps`: the files, their blocks, and whether a number is left out before an event. `part`: how much a request asks for. `broken`: which file breaks off,
    /// and where. `with`: what the request meets there.
    #[test]
    fn a_read_in_parts_gives_what_the_read_from_memory_gives(
        steps in prop::collection::vec(
            prop::collection::vec(prop::collection::vec(any::<bool>(), 0..3), 1..4),
            1..4,
        ),
        part in prop_oneof![1..40_usize, 40..900_usize],
        broken in prop::option::of((any::<prop::sample::Index>(), any::<prop::sample::Index>())),
        with in prop_oneof![Just(Break::Fails), Just(Break::Changed)],
    ) {
        let files = files_of(&steps);
        let shelf = Shelf::default();
        let mut expected: Vec<_> = Vec::new();
        let broken = broken.map(|(file, place)| (file.index(files.len()), place));
        for (number, blocks) in files.iter().enumerate() {
            let bytes = bytes_of(blocks);
            if let Some((_, place)) = broken.filter(|(file, _)| *file == number) {
                let place = place.index(bytes.len());
                shelf.breaks(u64::try_from((number + 1) * 10).unwrap(), place, with);
                // The blocks that have come whole are a file of their own. Behind them stands one without any byte.
                let whole = (0..blocks.len())
                    .filter(|count| bytes_of(&blocks[..*count + 1]).len() <= place)
                    .count();
                if whole > 0 {
                    expected.push((name(number), Ok(bytes_of(&blocks[..whole]))));
                }
                expected.push((name(number), Err(Unavailable::Changed)));
            } else {
                expected.push((name(number), Ok(bytes.clone())));
            }
            shelf.puts(u64::try_from((number + 1) * 10).unwrap(), 0, Ok(bytes));
        }
        shelf.gives_parts_of(part);
        let mut expected = from_memory(&expected);
        let mut end = End::Over;
        if broken.is_some() && with == Break::Fails {
            // The same events, but the request's failure in place of the file's, and no look at the files behind it.
            expected.retain(Result::is_ok);
            end = End::TheRequestFailed;
        }

        let (items, given_end) = run(read(&shelf));

        prop_assert_eq!(given_end, end);
        prop_assert_eq!(shown(items.into_iter()), shown(expected.into_iter()));
    }
}

/// The second block has a wrong marker, and all of it has come. The third one breaks off. The fault stands, and the failure behind it isn't told (decision 0083, point 1).
#[tokio::test]
async fn a_fault_goes_before_a_failure_behind_it() {
    let first = numbered(&[&[1]]).len();
    let second = numbered(&[&[1], &[2]]).len();
    let mut file = numbered(&[&[1], &[2], &[3]]);
    file[second - 1] ^= 1;
    for with in [Break::Fails, Break::Changed] {
        for part in [1, 50, usize::MAX] {
            let shelf = Shelf::default();
            shelf.puts(10, 0, Ok(file.clone()));
            shelf.puts(20, 0, Ok(numbered(&[&[4]])));
            shelf.breaks(10, second + 1, with);
            shelf.gives_parts_of(part);
            let (items, end) = read(&shelf).await;
            assert_eq!(end, End::Over);
            let [
                Ok(Item::Events(_)),
                Err(FilesError::Read(crate::ReadError::Capture(error))),
            ] = items.as_slice()
            else {
                panic!("{items:?}");
            };
            assert_eq!(error.kind(), crate::CaptureErrorKind::BadSyncMarker);
            // The failure is over with its file, so the next one is looked at.
            assert_eq!(error.new_start(), Some(4));
            assert!(error.offset().unwrap() >= u64::try_from(first).unwrap());
        }
    }
}

/// The first file has changed. The read looks for a new start in the second one, and the request for that fails. The first error stands, without a new start.
#[tokio::test]
async fn a_failure_in_the_search_for_a_new_start_leaves_the_first_error() {
    let shelf = Shelf::default();
    shelf.puts(10, 0, Err(Unavailable::Changed));
    shelf.puts(20, 0, Ok(numbered(&[&[1], &[2]])));
    let first_block = numbered(&[&[1]]).len();
    shelf.gives_parts_of(50);
    for (place, new_start) in [(first_block - 1, None), (first_block, Some(1))] {
        shelf.breaks(20, place, Break::Fails);
        let (items, end) = read(&shelf).await;
        assert_eq!(end, End::Over);
        let [Err(FilesError::Unavailable(file))] = items.as_slice() else {
            panic!("{items:?}");
        };
        assert_eq!(
            (file.why, file.new_start),
            (Unavailable::Changed, new_start)
        );
    }
}

/// The list says that the second file is in the archive tier, or something for which the read fails, as it does without a length. The event of the first one comes out, and no
/// request goes out for the second. Nor does one for the third: behind an archived file, the read looks for no new start.
#[tokio::test]
async fn a_file_that_the_list_rules_out_is_not_asked_for() {
    let archived = || NoMoreBytes::Unavailable(Unavailable::InArchiveTier);
    // Which failure it is makes no difference to the read.
    let fails = || NoMoreBytes::Failed(NotFetched::Circle);
    let reasons: [(fn() -> NoMoreBytes, _); 2] =
        [(archived, End::Over), (fails, End::TheRequestFailed)];
    for (why, expected) in reasons {
        let shelf = Shelf::default();
        for (second, number) in [(10, 1), (20, 2), (30, 3)] {
            shelf.puts(second, 0, Ok(numbered(&[&[number]])));
        }
        shelf.rules_out(20, why);
        let (items, end) = read(&shelf).await;
        let [Ok(Item::Events(events)), behind @ ..] = items.as_slice() else {
            panic!("{items:?}");
        };
        let numbers: Vec<_> = (events.events())
            .map(|event| event.sequence_number())
            .collect();
        assert_eq!(numbers, [1]);
        match (&expected, behind) {
            (End::TheRequestFailed, []) => {}
            (End::Over, [Err(FilesError::Unavailable(file))]) => {
                assert_eq!(
                    (file.why, file.new_start),
                    (Unavailable::InArchiveTier, None)
                );
            }
            _ => panic!("{behind:?}"),
        }
        assert_eq!(end, expected);
        assert_eq!(shelf.fetched(), ["10.avro"]);
    }
}

/// Once a request has failed for good, no other one goes out for the rest of the file, however often the program asks (decision 0130, point 11).
#[tokio::test]
async fn nothing_is_asked_for_anew_behind_a_failed_part() {
    let shelf = Shelf::default();
    shelf.puts(10, 0, Ok(numbered(&[&[1], &[2], &[3]])));
    shelf.breaks(10, numbered(&[&[1], &[2]]).len() + 1, Break::Fails);
    let list = shelf.list();
    let mut files = FetchedFiles::from_the_earliest(list.len(), Limits::default());
    let mut events = 0;
    loop {
        files.are_there().await;
        match files.next(&shelf, &list) {
            FilesNext::AfterAPart => {}
            FilesNext::Give(_) => events += 1,
            FilesNext::Fail(NoMoreFiles::Request(_)) => break,
            FilesNext::Fail(NoMoreFiles::File(_)) | FilesNext::End => panic!("another end"),
        }
    }
    assert_eq!(events, 2);
    for _ in 0..3 {
        files.are_there().await;
        assert!(matches!(files.next(&shelf, &list), FilesNext::End));
    }
    assert_eq!(shelf.fetched(), ["10.avro"]);
}

/// A program that gives up each of its waits after one look gets the same events, and no part is asked for twice.
#[tokio::test]
async fn a_dropped_wait_loses_and_doubles_no_part() {
    let shelf = Shelf::default();
    let file = numbered(&[&[1, 2], &[3]]);
    shelf.puts(10, 0, Ok(file.clone()));
    shelf.gives_parts_of(100);
    let list = shelf.list();
    let mut files = FetchedFiles::from_the_earliest(list.len(), Limits::default());
    let mut numbers = Vec::new();
    loop {
        shelf.is_silent(true);
        {
            let mut wait = std::pin::pin!(files.are_there());
            let mut once = Context::from_waker(Waker::noop());
            let _is_there = wait.as_mut().poll(&mut once).is_ready();
        }
        shelf.is_silent(false);
        files.are_there().await;
        match files.next(&shelf, &list) {
            FilesNext::AfterAPart => {}
            FilesNext::Give(Item::Events(events)) => {
                numbers.extend(events.events().map(|event| event.sequence_number()));
            }
            FilesNext::End => break,
            FilesNext::Give(Item::Gap(_)) | FilesNext::Fail(_) => panic!("an item too many"),
        }
    }
    assert_eq!(numbers, [1, 2, 3]);
    assert_eq!(shelf.fetched().len(), file.len().div_ceil(100));
}
