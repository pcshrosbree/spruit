//! The read of a file on a local disk, with real files, as a program outside this crate uses it.

#![allow(clippy::unwrap_used, reason = "a test reports failure by panicking")]

use std::fs::{self, File, OpenOptions};
use std::io::{ErrorKind, Write};
use std::path::{Path, PathBuf};
use std::thread;

use spruit_eventhubs::{CaptureBlock, CaptureErrorKind, LocalCaptureFile, ReadError};

/// Two blocks, with two events each.
const TWO_BLOCKS: &str = "hole-between-two-blocks";
const TWO_BLOCKS_NUMBERS: [i64; 4] = [1, 2, 4, 5];

fn case(name: &str) -> Vec<u8> {
    let root = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/stream");
    fs::read(root.join(name).join("blobs/events.avro")).unwrap()
}

/// An empty folder for one test.
fn folder(test: &str) -> PathBuf {
    let folder = Path::new(env!("CARGO_TARGET_TMPDIR"))
        .join("read_a_local_file")
        .join(test);
    if folder.exists() {
        fs::remove_dir_all(&folder).unwrap();
    }
    fs::create_dir_all(&folder).unwrap();
    folder
}

/// A file for one test.
fn written(test: &str, bytes: &[u8]) -> PathBuf {
    let path = folder(test).join("events.avro");
    fs::write(&path, bytes).unwrap();
    path
}

fn numbers(block: &CaptureBlock) -> Vec<i64> {
    block
        .events()
        .map(|event| event.sequence_number())
        .collect()
}

fn all_numbers(file: &LocalCaptureFile) -> Vec<i64> {
    file.blocks()
        .flat_map(|block| numbers(&block.unwrap()))
        .collect()
}

fn refused(opened: Result<LocalCaptureFile, ReadError>) -> std::io::Error {
    let error = opened.unwrap_err();
    let ReadError::Io(error) = error else {
        panic!("{error:?}");
    };
    error
}

/// The form in the documentation: the opened file lives as long as the loop.
#[test]
fn a_file_can_be_opened_in_the_loop_itself() {
    let path = written("loop", &case(TWO_BLOCKS));
    let mut seen = Vec::new();
    for block in LocalCaptureFile::open(path).unwrap().blocks() {
        seen.extend(numbers(&block.unwrap()));
    }
    assert_eq!(seen, TWO_BLOCKS_NUMBERS);
}

#[test]
fn a_missing_file_is_an_io_error() {
    let path = folder("missing").join("events.avro");
    let error = refused(LocalCaptureFile::open(path));
    assert_eq!(error.kind(), ErrorKind::NotFound);
}

#[test]
fn a_folder_is_an_io_error() {
    let error = refused(LocalCaptureFile::open(folder("folder")));
    assert_eq!(error.kind(), ErrorKind::IsADirectory);
}

#[test]
fn an_empty_file_is_cut_short() {
    let path = written("empty", b"");
    let Err(ReadError::Capture(error)) = LocalCaptureFile::open(&path) else {
        panic!("it was read");
    };
    assert_eq!(error.kind(), CaptureErrorKind::Truncated);
}

/// As a program can be given a signed URL by mistake. The part before the query is a path like any other.
#[test]
#[cfg(unix)]
fn an_error_holds_no_query() {
    const SIGNATURE: &str = "5d0e7c41";
    let path = folder("query").join(format!("events.avro?sig={SIGNATURE}"));
    fs::write(&path, b"").unwrap();
    let Err(ReadError::Capture(error)) = LocalCaptureFile::open(&path) else {
        panic!("it was read");
    };
    assert!(!format!("{error:?} {error}").contains(SIGNATURE));
}

/// The first block is there already, and the second one is not: it starts behind the first 64 KiB, and more than that is read
/// only when it is needed.
struct Changing {
    path: PathBuf,
    /// Where the second block starts.
    second: u64,
    file: LocalCaptureFile,
}

impl Changing {
    fn new(test: &str) -> Self {
        let (bytes, second) = far_second_block();
        let path = written(test, &bytes);
        let file = LocalCaptureFile::open(&path).unwrap();
        Self { path, second, file }
    }

    /// Reads the first block, changes the file, and returns how the loop goes on.
    fn read_on(&self, change: impl FnOnce(File)) -> Option<Result<CaptureBlock, ReadError>> {
        let mut blocks = self.file.blocks();
        assert_eq!(numbers(&blocks.next().unwrap().unwrap()), [1, 2]);
        change(OpenOptions::new().write(true).open(&self.path).unwrap());
        let given = blocks.next();
        if !matches!(given, Some(Ok(_))) {
            assert!(blocks.next().is_none());
        }
        given
    }
}

/// The file of two blocks, with blocks of no events between them that take more than two reads.
fn far_second_block() -> (Vec<u8>, u64) {
    const MARKER: usize = 16;
    const BETWEEN: usize = 3 * 64 * 1024;
    let bytes = case(TWO_BLOCKS);
    let marker = &bytes[bytes.len() - MARKER..];
    let ends: Vec<usize> = (MARKER..=bytes.len())
        .filter(|end| &bytes[end - MARKER..*end] == marker)
        .collect();
    let [_, first, end] = ends[..] else {
        panic!("a header and two blocks: {ends:?}");
    };
    let empty = [&[0, 0], marker].concat();
    let between = empty.repeat(BETWEEN / empty.len());
    let second = first + between.len();
    let file = [&bytes[..first], &between, &bytes[first..end]].concat();
    (file, second as u64)
}

fn is_a_change(given: Option<Result<CaptureBlock, ReadError>>) {
    let Some(Err(ReadError::Io(error))) = given else {
        panic!("{given:?}");
    };
    assert_eq!(
        error.to_string(),
        "the file has changed since it was opened"
    );
}

/// So that the tests below can fail for their change alone.
#[test]
fn a_file_that_does_not_change_is_read_to_its_end() {
    let changing = Changing::new("no_change");
    let second = changing.read_on(drop).unwrap().unwrap();
    assert_eq!(numbers(&second), [4, 5]);
}

#[test]
fn a_file_that_gets_shorter_is_an_io_error() {
    let changing = Changing::new("shorter");
    is_a_change(changing.read_on(|file| file.set_len(changing.second).unwrap()));
}

/// The second block says that it has a negative number of events.
fn damage(path: &Path, second: u64) {
    let mut bytes = fs::read(path).unwrap();
    bytes[usize::try_from(second).unwrap()] = 1;
    let mut file = OpenOptions::new().write(true).open(path).unwrap();
    file.write_all(&bytes).unwrap();
}

#[test]
fn damage_in_a_file_that_has_grown_is_an_io_error() {
    let changing = Changing::new("grown_and_damaged");
    is_a_change(changing.read_on(|file| {
        damage(&changing.path, changing.second);
        let length = file.metadata().unwrap().len();
        file.set_len(length + 1).unwrap();
    }));
}

/// The error of an event comes out after the good events before it, and the length counts that the file has then.
#[test]
fn a_bad_event_in_a_file_that_has_grown_is_an_io_error() {
    let path = written("bad_event", &case("bad-event-before-a-damaged-block"));
    let file = LocalCaptureFile::open(&path).unwrap();
    let mut blocks = file.blocks();
    assert_eq!(numbers(&blocks.next().unwrap().unwrap()), [1]);
    let mut end = OpenOptions::new().append(true).open(&path).unwrap();
    end.write_all(b"more").unwrap();
    is_a_change(blocks.next());
    assert!(blocks.next().is_none());
}

#[test]
fn damage_in_a_file_of_the_same_length_is_an_error_about_the_file() {
    let changing = Changing::new("damaged");
    let given = changing.read_on(|_| damage(&changing.path, changing.second));
    let Some(Err(ReadError::Capture(error))) = given else {
        panic!("{given:?}");
    };
    assert_eq!(error.kind(), CaptureErrorKind::NegativeBlockCount);
    assert_eq!(error.offset(), Some(changing.second));
    assert_eq!(error.last_sequence_number(), Some(2));
}

/// What was added is no block, and would be damage.
#[test]
fn what_is_added_to_an_opened_file_is_not_read() {
    let path = written("added", &case(TWO_BLOCKS));
    let file = LocalCaptureFile::open(&path).unwrap();
    let mut end = OpenOptions::new().append(true).open(&path).unwrap();
    end.write_all(&case(TWO_BLOCKS)).unwrap();
    assert_eq!(all_numbers(&file), TWO_BLOCKS_NUMBERS);
}

#[test]
fn several_loops_have_a_place_each() {
    let file = LocalCaptureFile::open(written("loops", &case(TWO_BLOCKS))).unwrap();
    let (mut one, mut other) = (file.blocks(), file.blocks());
    assert_eq!(numbers(&one.next().unwrap().unwrap()), [1, 2]);
    assert_eq!(numbers(&one.next().unwrap().unwrap()), [4, 5]);
    assert_eq!(numbers(&other.next().unwrap().unwrap()), [1, 2]);
    assert!(one.next().is_none());
    assert_eq!(numbers(&other.next().unwrap().unwrap()), [4, 5]);
}

#[test]
fn several_threads_can_read_one_file() {
    let (bytes, _) = far_second_block();
    let file = LocalCaptureFile::open(written("threads", &bytes)).unwrap();
    thread::scope(|scope| {
        for _ in 0..4 {
            scope.spawn(|| assert_eq!(all_numbers(&file), TWO_BLOCKS_NUMBERS));
        }
    });
}

#[test]
fn the_type_can_go_to_another_thread_and_prints_no_path() {
    fn check<T: Send + Sync>() {}
    check::<LocalCaptureFile>();
    let bytes = case(TWO_BLOCKS);
    let file = LocalCaptureFile::open(written("print", &bytes)).unwrap();
    let length = bytes.len();
    assert_eq!(
        format!("{file:?}"),
        format!("LocalCaptureFile {{ len: {length}, .. }}")
    );
}

/// What only systems like Unix have a path for.
#[cfg(unix)]
mod unix {
    use std::os::unix::fs::{PermissionsExt, symlink};
    use std::os::unix::net::UnixListener;
    use std::process::Command;
    use std::sync::mpsc::sync_channel;
    use std::time::Duration;

    use super::*;

    /// Opens the path in another thread, so that an open that waits fails the test.
    fn refused_at_once(path: PathBuf) {
        const LONG_ENOUGH: Duration = Duration::from_secs(20);
        let (done, answer) = sync_channel(1);
        let shown = path.clone();
        thread::spawn(move || done.send(refused(LocalCaptureFile::open(path))));
        let error = answer.recv_timeout(LONG_ENOUGH);
        let error = error.unwrap_or_else(|_| panic!("{}: it waits", shown.display()));
        assert_eq!(error.kind(), ErrorKind::InvalidInput, "{error}");
    }

    #[test]
    fn a_pipe_is_an_io_error_and_does_not_wait() {
        let folder = folder("pipe");
        let (pipe, link) = (folder.join("pipe"), folder.join("link"));
        assert!(
            Command::new("mkfifo")
                .arg(&pipe)
                .status()
                .unwrap()
                .success()
        );
        symlink(&pipe, &link).unwrap();
        refused_at_once(pipe);
        refused_at_once(link);
    }

    #[test]
    fn a_device_is_an_io_error() {
        refused_at_once("/dev/null".into());
        refused_at_once("/dev/zero".into());
    }

    #[test]
    fn a_socket_is_an_io_error() {
        // The path of a socket can be about 100 bytes long, which this folder's can be over.
        let mut folders =
            (0..).map(|n| std::env::temp_dir().join(format!("spruit-{}-{n}", std::process::id())));
        let folder = loop {
            let folder = folders.next().unwrap();
            match fs::create_dir(&folder) {
                Err(error) if error.kind() == ErrorKind::AlreadyExists => {}
                made => break made.map(|()| folder).unwrap(),
            }
        };
        let path = folder.join("socket");
        let _listener = UnixListener::bind(&path).unwrap();
        refused_at_once(path.clone());
        fs::remove_file(path).unwrap();
        fs::remove_dir(folder).unwrap();
    }

    #[test]
    fn a_link_to_a_file_is_read() {
        let path = written("link", &case(TWO_BLOCKS));
        let link = path.with_file_name("link");
        symlink(&path, &link).unwrap();
        let file = LocalCaptureFile::open(link).unwrap();
        assert_eq!(all_numbers(&file), TWO_BLOCKS_NUMBERS);
    }

    /// An administrator can read every file, so there is nothing to see then.
    #[test]
    fn a_file_without_the_right_to_read_it_is_an_io_error() {
        let path = written("rights", &case(TWO_BLOCKS));
        fs::set_permissions(&path, fs::Permissions::from_mode(0o000)).unwrap();
        if File::open(&path).is_ok() {
            return;
        }
        let error = refused(LocalCaptureFile::open(path));
        assert_eq!(error.kind(), ErrorKind::PermissionDenied);
    }

    /// The file that was opened counts, and not the path.
    #[test]
    fn another_file_at_the_same_path_changes_nothing() {
        let changing = Changing::new("replaced");
        let other = changing.path.with_file_name("other");
        fs::write(&other, case("sequence-numbers-below-one")).unwrap();
        let second = changing.read_on(|_| fs::rename(&other, &changing.path).unwrap());
        assert_eq!(numbers(&second.unwrap().unwrap()), [4, 5]);
        // So does a loop that begins after that, and only another `open` reads the other file.
        assert_eq!(all_numbers(&changing.file), TWO_BLOCKS_NUMBERS);
        let other = LocalCaptureFile::open(&changing.path).unwrap();
        assert_ne!(all_numbers(&other), TWO_BLOCKS_NUMBERS);
    }
}
