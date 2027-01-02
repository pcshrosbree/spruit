//! From the list in storage to the events of a partition's files.

use std::ops::Range;
use std::path::Path;
use std::sync::Arc;
use std::time::Duration;

use serde_json::{Value, json};

use super::asking::{Tries, container_of};
use super::entry_tests::{answer_of as answer_of_an_entry, properties};
use super::file_part_tests::answer_with;
use super::server::{Gate, SECRET, Server, Step, answer, entry, page};
use crate::canonical_form::json_of;
use crate::capture::limits::Limits;
use crate::names::format::DEFAULT;
use crate::partition::Item;
use crate::partition::Start;
use crate::partition::fetched_files::{FilesNext, NoMoreFiles};
use crate::partition::file_source::{FileSource, NoMoreBytes};
use crate::partition::files_error::FilesError;
use crate::partition::listed_file::{Content, ListedFile, Unavailable};
use crate::partition::memory_read::MemoryRead;
use crate::partition::new_files::{FileInTheList, KnownFiles};
use crate::partition::stored_files::StoredFiles;
use crate::partition::tests::numbered;
use crate::retry::programs_own::Shared;
use crate::retry::run::RequestError;
use crate::retry::steps::EndReason;
use crate::storage::Unusable;
use crate::storage::answer_error::AnswerError;
use crate::storage::file_part::{MOST_OF_A_PART, NotAsked};
use crate::storage::first_read::{
    FirstReadCounts, FirstReadError, FirstReadItem, FirstReadSource, reads,
};
use crate::storage::partition_files::{
    FilesInStorage, ListBounds, ListedEntry, NotFetched, Storage, WhichFiles,
};

const WHICH: WhichFiles<'_> = WhichFiles {
    format: DEFAULT,
    namespace: "contoso",
    hub: "readings",
    partition: "3",
};

/// The name of the file of this second.
fn name(second: usize) -> String {
    format!("contoso/readings/3/2026/12/30/01/00/{second:02}.avro")
}

/// An entry for a file with so many bytes, as version `0x` and the number.
fn listed(name: &str, length: u64, version: usize) -> String {
    let properties = format!("<Content-Length>{length}</Content-Length><Etag>0x{version}</Etag>");
    entry(name, &properties)
}

fn of(name: &str, file: &[u8], version: usize) -> String {
    listed(name, u64::try_from(file.len()).unwrap(), version)
}

/// Gives these answers, one for each request, and refuses every further one.
async fn answering(answers: Vec<Vec<u8>>) -> Server {
    Server::with(move |number| {
        let answer = answers.get(number).cloned();
        vec![Step::Send(answer.unwrap_or_else(|| refused(403)))]
    })
    .await
}

fn refused(status: u16) -> Vec<u8> {
    answer(&format!("{status} {SECRET}"), SECRET.as_bytes())
}

fn storage_at(server: &Server) -> Storage {
    let hub = Arc::default();
    Storage {
        container: container_of(server.container(), Arc::clone(&hub)),
        hub,
        strategy: Shared::of(Tries::at_most(1)),
        limit: None,
        bounds: ListBounds::default(),
        most_of_a_part: MOST_OF_A_PART,
    }
}

/// What came of a list, and of the fetch of each of its files.
struct Fetched {
    files: Vec<(String, Result<Vec<u8>, Unavailable>)>,
    pages: usize,
    almost_fit: usize,
}

impl Fetched {
    fn listed(&self) -> Vec<ListedFile<'_>> {
        let files = self.files.iter();
        files
            .map(|(name, content)| ListedFile {
                name,
                content: match content {
                    Ok(bytes) => Content::Bytes(bytes),
                    Err(why) => Content::Unavailable(*why),
                },
            })
            .collect()
    }
}

/// All bytes of a file, by one request.
async fn whole(
    source: &FilesInStorage,
    file: FileInTheList<ListedEntry>,
) -> Result<Result<Vec<u8>, Unavailable>, NotFetched> {
    let no_more = match source.length_of(&file) {
        Ok(length) => {
            let arrived = source.fetches(file, 0..length, None).await;
            match arrived.no_more {
                None => return Ok(Ok(arrived.bytes)),
                Some(why) => why,
            }
        }
        Err(why) => why,
    };
    match no_more {
        NoMoreBytes::Unavailable(why) => Ok(Err(why)),
        NoMoreBytes::Failed(error) => Err(error),
    }
}

/// Lists the files and fetches each, one after the other.
async fn files_of(server: &Server) -> Result<Fetched, NotFetched> {
    let (storage, names) = (Arc::new(storage_at(server)), WHICH.names()?);
    let list = storage.list_of(&names).await?;
    let source = FilesInStorage::new(storage, names);
    let mut files = Vec::new();
    for file in list.files {
        let name = source.name_of(&file.order);
        files.push((name, whole(&source, file).await?));
    }
    Ok(Fetched {
        files,
        pages: list.pages,
        almost_fit: list.almost_fit,
    })
}

/// The error, without what the server wrote.
async fn error_of(server: &Server) -> NotFetched {
    let error = files_of(server).await.err().unwrap();
    let shown = format!("{error}{error:?}{error:#?}");
    assert!(!shown.contains(SECRET), "{shown}");
    error
}

/// What comes out of a read of these files, from the first event on.
fn stream(files: &[ListedFile<'_>]) -> Vec<String> {
    let written = |item| match item {
        Ok(Item::Events(events)) => {
            let events = events.events();
            let written = events.map(|event| format!("{} {event:?}", event.sequence_number()));
            written.collect::<Vec<_>>().join("\n")
        }
        Ok(Item::Gap(gap)) => format!("{gap:?}"),
        Err(error) => format!("{error:?}"),
    };
    let read = MemoryRead::from_the_earliest(files, Limits::default());
    read.map(written).collect()
}

/// Two pages, in another order than that of the files. Among them are a folder with the name of a file, another partition's file, a name that almost fits, and a
/// file that comes twice: its last entry counts.
#[tokio::test]
async fn the_events_of_the_listed_files_are_those_of_the_same_files_in_memory() {
    let files = [
        numbered(&[&[1, 2], &[3]]),
        numbered(&[&[4]]),
        // Number 5 is missing.
        numbered(&[&[6], &[7]]),
    ];
    let first = [
        of(&name(2), &files[2], 2),
        listed(&name(0), 9, 9),
        listed(&name(7), 0, 7),
        of("contoso/readings/4/2026/12/30/01/00/00.avro", &files[0], 4),
        of("contoso/readings/3/2026/12/30/01/00/00.txt", &files[0], 5),
    ];
    let second = [of(&name(1), &files[1], 1), of(&name(0), &files[0], 0)];
    let server = answering(vec![
        answer("200 OK", &page(&first.concat(), "next")),
        answer("200 OK", &page(&second.concat(), "")),
        properties("200 OK", "x-ms-resource-type: directory\r\n"),
        answer_with(&files[0], "0x0"),
        answer_with(&files[1], "0x1"),
        answer_with(&files[2], "0x2"),
    ])
    .await;
    let fetched = files_of(&server).await.unwrap();
    assert_eq!((fetched.pages, fetched.almost_fit), (2, 1));
    let names = [0, 1, 2].map(name);
    let in_memory: Vec<_> = (names.iter().zip(&files))
        .map(|(name, bytes)| ListedFile {
            name,
            content: Content::Bytes(bytes),
        })
        .collect();
    // The bytes themselves too, since the stream below shows no contents of an event.
    let listed = fetched.listed();
    assert_eq!(listed.len(), 3);
    for (file, same) in listed.iter().zip(&in_memory) {
        let (Content::Bytes(bytes), Content::Bytes(expected)) = (file.content, same.content) else {
            panic!("no bytes")
        };
        assert_eq!((file.name, bytes), (same.name, expected));
    }
    let read = stream(&fetched.listed());
    assert_eq!(read, stream(&in_memory));
    // Five blocks, and the gap before number 6.
    assert_eq!(read.len(), 6, "{read:#?}");
    assert!(read[3].starts_with("Gap"), "{read:#?}");
    let requests = server.requests();
    assert_eq!(requests.len(), 6);
    assert!(!requests[0].contains("marker=") && requests[1].contains("marker=next"));
    assert!(requests[2].starts_with("HEAD ") && requests[2].contains("07.avro"));
    for (request, second) in requests[3..].iter().zip(0..) {
        assert!(request.contains(&format!("{second:02}.avro")), "{request}");
    }
}

/// The second list has another version of the last file, one from before it, a folder that has become a file, and one that has come. Only what stands behind the
/// last file is fetched, each file on its own, and in the version of the second list.
#[tokio::test]
async fn of_a_later_list_only_what_is_new_is_fetched() {
    let [last, third, fourth] = [2, 3, 4].map(|number| numbered(&[&[number]]));
    let first = [of(&name(1), &last, 1), listed(&name(2), 0, 2)].concat();
    let second = [
        of(&name(3), &fourth, 5),
        of(&name(0), &last, 3),
        of(&name(1), &last, 4),
        of(&name(2), &third, 2),
    ];
    let folder = || properties("200 OK", "x-ms-resource-type: directory\r\n");
    let server = answering(vec![
        answer("200 OK", &page(&first, "")),
        folder(),
        answer("200 OK", &page(&second.concat(), "")),
        answer_with(&third, "0x2"),
        answer_with(&fourth, "0x5"),
    ])
    .await;
    let files = FilesInStorage::new(Arc::new(storage_at(&server)), WHICH.names().unwrap());
    let list = files.lists().await.unwrap();
    assert_eq!(list.len(), 1, "the folder is no file");
    let last = list[0].order.clone();
    let mut known = KnownFiles::of(list);
    known.gave_an_event(last);

    let list = files.lists().await.unwrap();
    assert_eq!(list.len(), 4);
    let new = known.new_ones(list).unwrap();
    let new: Vec<_> = new.iter().map(|place| &known.files()[*place]).collect();
    let names: Vec<_> = new.iter().map(|file| files.name_of(&file.order)).collect();
    assert_eq!(names, [name(2), name(3)]);
    assert_eq!(known.stay_out(), 2);
    assert_eq!(server.requests().len(), 3, "nothing is fetched yet");
    for (file, bytes) in new.into_iter().zip([third, fourth]) {
        let fetched = whole(&files, file.clone()).await.unwrap();
        assert_eq!(fetched.unwrap(), bytes);
    }
    let requests = server.requests();
    assert_eq!(requests.len(), 5);
    assert!(requests[3].contains("02.avro") && requests[4].contains("03.avro"));
}

/// The reader gives the events before such a file, and then the error for it.
#[tokio::test]
async fn a_file_whose_bytes_cannot_be_had_is_told_to_the_reader() {
    let (before, behind) = (numbered(&[&[1]]), numbered(&[&[3]]));
    let archived =
        "<Content-Length>9</Content-Length><Etag>0x1</Etag><AccessTier>Archive</AccessTier>";
    let gone = "x-ms-error-code: BlobNotFound\r\n";
    let another = "x-ms-error-code: BlobArchived\r\n";
    let refusal = |status: &str, headers: &str| {
        format!("HTTP/1.1 {status}\r\nContent-Length: 0\r\n{headers}\r\n").into_bytes()
    };
    let between = listed(&name(1), 9, 1);
    for (entry_between, its_answer, why) in [
        (
            between.clone(),
            Some(refusal("412 No", "")),
            Unavailable::Changed,
        ),
        (
            between.clone(),
            Some(refusal("404 No", gone)),
            Unavailable::Gone,
        ),
        (
            between,
            Some(refusal("409 No", another)),
            Unavailable::InArchiveTier,
        ),
        // Nobody asks for it.
        (entry(&name(1), archived), None, Unavailable::InArchiveTier),
        // Nor for one without an ETag, whatever its length is.
        (
            entry(&name(1), "<Content-Length>9</Content-Length>"),
            None,
            Unavailable::WithoutEtag,
        ),
    ] {
        let entries = [
            of(&name(0), &before, 0),
            entry_between,
            of(&name(2), &behind, 2),
        ];
        let mut answers = vec![
            answer("200 OK", &page(&entries.concat(), "")),
            answer_with(&before, "0x0"),
        ];
        answers.extend(its_answer);
        answers.push(answer_with(&behind, "0x2"));
        let count = answers.len();
        let server = answering(answers).await;
        let fetched = files_of(&server).await.unwrap();
        let files = fetched.listed();
        assert_eq!(files.len(), 3);
        assert!(matches!(files[1].content, Content::Unavailable(this) if this == why));
        let read = stream(&files);
        assert_eq!(read.len(), 2, "{read:#?}");
        assert!(read[0].starts_with("1 ") && read[1].contains(&format!("{why:?}")));
        assert_eq!(server.requests().len(), count);
    }
}

/// Storage lists it like a folder, and by the time of the question it is gone.
#[tokio::test]
async fn a_name_in_doubt_that_is_gone_is_told_to_the_reader() {
    let entries = listed(&name(0), 0, 0);
    let server = answering(vec![
        answer("200 OK", &page(&entries, "")),
        properties("404 No", ""),
    ])
    .await;
    let fetched = files_of(&server).await.unwrap();
    let files = fetched.listed();
    assert!(matches!(
        files.as_slice(),
        [ListedFile {
            content: Content::Unavailable(Unavailable::Gone),
            ..
        }]
    ));
}

/// A list may give the length 0, or leave it out. Storage is asked about both.
const WITHOUT_A_BYTE: [&str; 2] = ["<Content-Length>0</Content-Length>", ""];

/// The list says that it is in the archive tier too. If storage has nothing under the name any more, it has gone. Otherwise the list's word holds.
#[tokio::test]
async fn an_archived_file_in_doubt_can_have_gone() {
    for length in WITHOUT_A_BYTE {
        for (its_answer, why) in [
            (properties("404 No", ""), Unavailable::Gone),
            (properties("200 OK", ""), Unavailable::InArchiveTier),
        ] {
            let its_properties =
                format!("{length}<Etag>0x1</Etag><AccessTier>Archive</AccessTier>");
            let list = page(&entry(&name(0), &its_properties), "");
            let server = answering(vec![answer("200 OK", &list), its_answer]).await;
            let fetched = files_of(&server).await.unwrap();
            let files = fetched.listed();
            assert_eq!(files.len(), 1);
            assert!(
                matches!(files[0].content, Content::Unavailable(this) if this == why),
                "{length} {why:?}"
            );
            assert_eq!(server.requests().len(), 2);
        }
    }
}

/// The last entry has a length, so it is a file and counts. Nobody asks about the one before it, and so no refusal of that question can end the read.
/// The last entry can stand on a later page, so nobody asks before all pages are there.
#[tokio::test]
async fn a_file_that_is_listed_last_with_a_length_is_read_without_a_question() {
    let file = numbered(&[&[1]]);
    for length in WITHOUT_A_BYTE {
        let first = entry(&name(0), &format!("{length}<Etag>0x0</Etag>"));
        let last = of(&name(0), &file, 1);
        let on_one_page = vec![page(&[first.clone(), last.clone()].concat(), "")];
        let on_two_pages = vec![page(&first, "next"), page(&last, "")];
        for pages in [on_one_page, on_two_pages] {
            let mut answers: Vec<_> = pages.iter().map(|page| answer("200 OK", page)).collect();
            answers.push(answer_with(&file, "0x1"));
            let count = answers.len();
            let server = answering(answers).await;
            let fetched = files_of(&server).await.unwrap();
            assert_eq!(fetched.listed().len(), 1);
            let read = stream(&fetched.listed());
            assert!(read.len() == 1 && read[0].starts_with("1 "), "{read:#?}");
            let requests = server.requests();
            assert_eq!(requests.len(), count);
            assert!(
                requests.iter().all(|request| request.starts_with("GET ")),
                "{requests:?}"
            );
        }
    }
}

/// The other way round, the last entry can be a folder, and then the file before it counts. Otherwise the last one counts, with what has become of it: it is archived, or it
/// has gone.
#[tokio::test]
async fn a_name_that_is_listed_last_without_a_byte_is_asked_about() {
    let file = numbered(&[&[1]]);
    let folder = "x-ms-resource-type: directory\r\n";
    for length in WITHOUT_A_BYTE {
        let its_properties = format!("{length}<Etag>0x0</Etag><AccessTier>Archive</AccessTier>");
        let entries = [of(&name(0), &file, 1), entry(&name(0), &its_properties)];
        let list = answer("200 OK", &page(&entries.concat(), ""));
        for (its_answer, why) in [
            (properties("200 OK", folder), None),
            (properties("200 OK", ""), Some(Unavailable::InArchiveTier)),
            (properties("404 No", ""), Some(Unavailable::Gone)),
        ] {
            // Whatever else is asked for is refused, and that would end the read.
            let mut answers = vec![list.clone(), its_answer];
            if why.is_none() {
                answers.push(answer_with(&file, "0x1"));
            }
            let server = answering(answers).await;
            let fetched = files_of(&server).await.unwrap();
            let files = fetched.listed();
            assert_eq!(files.len(), 1);
            match files[0].content {
                Content::Bytes(bytes) => assert!(why.is_none() && bytes == file),
                Content::Unavailable(this) => assert_eq!(Some(this), why),
            }
            let methods: Vec<_> = (server.requests().iter())
                .filter_map(|request| request.split(' ').next().map(str::to_owned))
                .collect();
            let expected = if why.is_none() {
                &["GET", "HEAD", "GET"][..]
            } else {
                &["GET", "HEAD"]
            };
            assert_eq!(methods, expected);
        }
    }
}

/// The list itself is refused, so there is no file to read.
#[tokio::test]
async fn a_list_that_is_refused_ends_it_with_an_error() {
    let server = answering(vec![refused(403)]).await;
    let error = error_of(&server).await;
    let NotFetched::Answer(answer) = error else {
        panic!("{error:?}")
    };
    assert_eq!(answer.why, Unusable::Refused);
    assert_eq!(server.requests().len(), 1);
    // Another try could help, but the strategy allows none.
    let server = Server::always(refused(503)).await;
    assert!(matches!(error_of(&server).await, NotFetched::Request(_)));
}

/// It is a fault of that file alone, whether storage refuses its bytes or the question whether it is a folder. The other file is read. What the error says of the answer has nothing that the
/// server wrote.
#[tokio::test]
async fn a_file_that_storage_does_not_give_is_told_to_the_reader() {
    let file = numbered(&[&[1]]);
    let list = |first: String| {
        let entries = [first, of(&name(1), &file, 1)].concat();
        answer("200 OK", &page(&entries, ""))
    };
    let (whole, in_doubt) = (of(&name(0), &file, 0), listed(&name(0), 0, 0));
    let another = answer("200 OK", SECRET.as_bytes());
    for (list, answers, is_refused, status) in [
        (list(whole.clone()), refused(403), true, 403),
        (list(in_doubt.clone()), properties("403 No", ""), true, 403),
        (list(whole), another, false, 200),
        (list(in_doubt), properties("206 Part", ""), false, 206),
    ] {
        let server = answering(vec![list, answers, answer_with(&file, "0x1")]).await;
        let fetched = files_of(&server).await.unwrap();
        let [(_, Err(why)), (_, Ok(bytes))] = &fetched.files[..] else {
            panic!("the second file alone");
        };
        assert!(!format!("{why}{why:?}").contains(SECRET));
        let (found, head) = if let Unavailable::Refused(head) = why {
            (true, head)
        } else if let Unavailable::NotWhatWasAskedFor(head) = why {
            (false, head)
        } else {
            panic!("{why:?}")
        };
        assert_eq!((found, head.unwrap().status), (is_refused, status));
        assert!(*bytes == file);
        assert_eq!(server.requests().len(), 3);
    }
}

/// A name format that gives such a name is refused when it is set, so no list shows one. If it ever did, that would be a fault of the file, and nothing would be asked.
#[tokio::test]
async fn a_name_that_no_address_can_mean_is_a_fault_of_its_file() {
    let server = answering(Vec::new()).await;
    let said = storage_at(&server).what_is("a/../b.avro").await.unwrap();
    assert_eq!(said, Err(Unavailable::NoAddress));
    assert_eq!(server.requests().len(), 0);
    for (why, fault) in [
        (NotAsked::NoAddress, Unavailable::NoAddress),
        (NotAsked::NoEtag, Unavailable::WithoutEtag),
        (NotAsked::NoLength, Unavailable::LengthNotKnown),
        (
            NotAsked::TooLong { length: 9 },
            Unavailable::TooLong { length: 9 },
        ),
    ] {
        assert_eq!(Unavailable::from(why), fault);
    }
}

/// The way from storage's answer to the search: the second file is refused, and the search meets it before it finds its event in the first one.
#[tokio::test]
async fn a_start_gives_the_events_in_front_of_a_refused_file() {
    let file = numbered(&[&[1, 2]]);
    let entries = [of(&name(0), &file, 0), listed(&name(1), 9, 1)].concat();
    let server = answering(vec![
        answer("200 OK", &page(&entries, "")),
        refused(403),
        answer_with(&file, "0x0"),
        refused(403),
    ])
    .await;
    let source = FilesInStorage::new(Arc::new(storage_at(&server)), WHICH.names().unwrap());
    let list = source.lists().await.unwrap();
    let start = Start::AtNumber(1);
    let mut read = StoredFiles::alone(list.len(), start, Limits::default(), &source);
    let mut numbers = Vec::new();
    let error = loop {
        match read.next(&source, &list) {
            FilesNext::AfterAPart => read.are_there().await,
            FilesNext::Give(Item::Events(events)) => {
                numbers.extend(events.events().map(|event| event.sequence_number()));
            }
            FilesNext::Fail(NoMoreFiles::File(error)) => break error,
            FilesNext::Give(_) | FilesNext::Fail(_) | FilesNext::End => panic!("no such item"),
        }
    };
    assert_eq!(numbers, [1, 2]);
    let FilesError::Unavailable(error) = error else {
        panic!("{error}");
    };
    assert!(matches!(error.why, Unavailable::Refused(Some(head)) if head.status == 403));
    assert_eq!(
        (error.last_sequence_number, error.new_start),
        (Some(2), None)
    );
}

/// How the list shows the file of this second without a byte, or without a length.
fn without_a_byte(second: usize, length: &Value, etag: &str) -> String {
    let length = length.as_u64().map_or_else(String::new, |length| {
        format!("<Content-Length>{length}</Content-Length>")
    });
    entry(&name(second), &format!("{length}<Etag>{etag}</Etag>"))
}

/// The cases are in `testdata/answers/lengths.json`, which both languages share. Each answer goes over a real connection, behind a list that names the file.
#[tokio::test]
async fn each_answer_about_a_length_means_what_its_case_says() {
    let path = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/answers/lengths.json");
    let cases = json_of(&path).as_array().unwrap().clone();
    // So that cases cannot get lost. There can be more, and each is read.
    assert!(cases.len() >= 21);
    for case in &cases {
        let etag = case["listed"]["etag"].as_str().unwrap();
        let listed = without_a_byte(0, &case["listed"]["length"], etag);
        let server = answering(vec![
            answer("200 OK", &page(&listed, "")),
            answer_of_an_entry(case, "200"),
        ])
        .await;
        let source = FilesInStorage::new(Arc::new(storage_at(&server)), WHICH.names().unwrap());
        let files = source.lists().await.unwrap();
        assert_eq!(files.len(), 1, "{case}");
        let (result, length) = match source.length_of(&files[0]) {
            Ok(length) => ("read", Some(length)),
            Err(NoMoreBytes::Unavailable(Unavailable::Changed)) => ("file-changed", None),
            Err(NoMoreBytes::Unavailable(Unavailable::Empty)) => ("damaged", None),
            Err(NoMoreBytes::Unavailable(Unavailable::LengthNotKnown)) => {
                ("somebody-has-to-act", None)
            }
            Err(_) => ("another end", None),
        };
        assert_eq!(
            (&json!(result), &json!(length)),
            (&case["result"], &case["length"]),
            "{case}"
        );
        // From then on, it is as if the list had given it. The version that is asked for stays the listed one.
        if let Some(length) = length {
            assert_eq!(files[0].version.length, Some(length as u64));
        }
        assert_eq!(files[0].version.etag.as_deref(), Some(etag), "{case}");
        assert_eq!(server.requests().len(), 2);
    }
}

/// Storage is asked as the list comes, and what follows comes only in the file's turn: first the events of the file before it.
#[tokio::test]
async fn what_follows_from_a_length_waits_for_the_files_turn() {
    let before = numbered(&[&[1]]);
    for (said, kind) in [
        (
            "Content-Length: 0\r\nETag: \"0x1\"\r\n",
            "unavailable: Empty",
        ),
        (
            "Content-Length: 0\r\nETag: \"0x2\"\r\n",
            "unavailable: Changed",
        ),
        ("Content-Length: 0\r\n", "unavailable: LengthNotKnown"),
    ] {
        for length in [json!(0), Value::Null] {
            let entries = [
                of(&name(0), &before, 0),
                without_a_byte(1, &length, "0x1"),
                of(&name(2), &before, 2),
            ];
            let server = answering(vec![
                answer("200 OK", &page(&entries.concat(), "")),
                format!("HTTP/1.1 200 OK\r\n{said}\r\n").into_bytes(),
                answer_with(&before, "0x0"),
                // For a new start behind it.
                answer_with(&before, "0x2"),
            ])
            .await;
            let (heard, end) = first_run(&server).await;
            assert_eq!(heard, ["1 at 100"], "{kind}");
            assert_eq!(end.unwrap_err().kind, kind, "{length}");
        }
    }
}

/// The list leaves the length out. Every byte of the file is asked for by the length of the answer, and none behind it.
#[tokio::test]
async fn a_file_is_read_by_the_length_that_storage_says() {
    let file = numbered(&[&[1, 2], &[3]]);
    let said = format!("HTTP/1.1 200 OK\r\nContent-Length: {}\r\n\r\n", file.len());
    let mut answers = vec![vec![Step::Send(said.into_bytes())]];
    answers.extend(parts_of(&file).map(|part| answer_of(&file, &part, "0x0", part.len())));
    let count = answers.len();
    let entries = without_a_byte(0, &Value::Null, "0x0");
    let (heard, end, requests) = read_in_parts(&entries, answers).await;
    assert_eq!(heard, ["1 at 100", "2 at 200", "3 at 300"]);
    assert_eq!(end.unwrap().events, 3);
    assert_eq!(requests.len(), 1 + count);
    let last = format!("-{}", file.len() - 1);
    assert!(asked_of(&requests[count]).ends_with(&last));
}

/// The archive tier and a missing ETag go before what the length says, since they stand in the list itself.
#[tokio::test]
async fn what_the_list_says_goes_before_what_follows_from_the_length() {
    let another = "HTTP/1.1 200 OK\r\nContent-Length: 0\r\nETag: \"0x9\"\r\n\r\n";
    for (properties, why) in [
        (
            "<Etag>0x1</Etag><AccessTier>Archive</AccessTier>",
            Unavailable::InArchiveTier,
        ),
        ("", Unavailable::WithoutEtag),
    ] {
        for length in WITHOUT_A_BYTE {
            let list = page(&entry(&name(0), &format!("{length}{properties}")), "");
            let server =
                answering(vec![answer("200 OK", &list), another.as_bytes().to_vec()]).await;
            let fetched = files_of(&server).await.unwrap();
            assert!(
                matches!(fetched.listed()[0].content, Content::Unavailable(this) if this == why),
                "{length} {why:?}"
            );
        }
    }
}

/// The next list finds the same version again, whichever of the list and the answer says how long it is. So nothing of it is new.
#[tokio::test]
async fn a_file_without_a_listed_length_is_the_same_one_in_the_next_list() {
    let says = |length: u64| {
        format!("HTTP/1.1 200 OK\r\nContent-Length: {length}\r\nETag: \"0x1\"\r\n\r\n")
    };
    for (length, is_asked_again) in [(7, false), (0, true)] {
        let with = |listed: Value| answer("200 OK", &page(&without_a_byte(0, &listed, "0x1"), ""));
        let mut answers = vec![
            with(Value::Null),
            says(length).into_bytes(),
            with(json!(length)),
        ];
        if is_asked_again {
            answers.push(says(length).into_bytes());
        }
        let count = answers.len();
        let server = answering(answers).await;
        let source = FilesInStorage::new(Arc::new(storage_at(&server)), WHICH.names().unwrap());
        let first = source.lists().await.unwrap();
        assert_eq!(first[0].version.length, Some(length));
        let mut known = KnownFiles::of(first);
        let second = source.lists().await.unwrap();
        assert!(known.new_ones(second).unwrap().is_empty(), "{length}");
        assert_eq!(server.requests().len(), count);
    }
}

/// Storage has answered. Another try would come to the same (decision 0130, point 8).
#[test]
fn no_other_try_helps_against_an_answer() {
    let refused = NotFetched::Answer(AnswerError {
        why: Unusable::Refused,
        head: None,
    });
    assert!(!refused.another_try_could_help());
}

/// Sixty files of a tebibyte each. Of the first one, the first part is asked for, and refused.
#[cfg(target_pointer_width = "64")]
#[tokio::test]
async fn files_with_very_many_bytes_are_asked_for_in_parts() {
    let entries: String = (0..60)
        .map(|second| listed(&name(second), 1 << 40, second))
        .collect();
    let server = answering(vec![answer("200 OK", &page(&entries, ""))]).await;
    let (_, end) = first_run(&server).await;
    let error = end.unwrap_err();
    assert_eq!((error.status, error.counts.files), (Some(403), 60));
    let requests = server.requests();
    assert!(
        requests.len() == 2 && requests[1].starts_with("GET ") && requests[1].contains("00.avro"),
        "{requests:?}"
    );
    assert_eq!(asked_of(&requests[1]), "0-4194303");
}

/// Which bytes a request asks for.
fn asked_of(request: &str) -> &str {
    let lines = request.lines();
    let mut ranges = lines.filter_map(|line| line.split_once(": bytes="));
    let (name, range) = ranges.next().unwrap();
    assert!(
        ["range", "x-ms-range"].contains(&&*name.to_lowercase()),
        "{name}"
    );
    range
}

/// The answer that brings these bytes of a file, or as many as `comes` says. Then the connection breaks off.
fn answer_of(file: &[u8], part: &Range<usize>, etag: &str, comes: usize) -> Vec<Step> {
    let (first, last, length) = (part.start, part.end - 1, file.len());
    let head = format!(
        "HTTP/1.1 206 {SECRET}\r\nContent-Length: {}\r\nContent-Range: bytes {first}-{last}/{length}\r\nETag: \"{etag}\"\r\n\r\n",
        part.len()
    );
    let mut answer = head.into_bytes();
    answer.extend_from_slice(&file[part.start..part.start + comes]);
    let is_whole = comes == part.len();
    let end = (!is_whole).then_some(Step::Close);
    [Step::Send(answer)].into_iter().chain(end).collect()
}

const PART: usize = 100;

fn parts_of(file: &[u8]) -> impl Iterator<Item = Range<usize>> {
    let length = file.len();
    (0..length)
        .step_by(PART)
        .map(move |from| from..(from + PART).min(length))
}

/// The list and then these answers, for a read with small parts.
async fn read_in_parts(
    entries: &str,
    answers: Vec<Vec<Step>>,
) -> (
    Vec<String>,
    Result<FirstReadCounts, FirstReadError>,
    Vec<String>,
) {
    let list = vec![Step::Send(answer("200 OK", &page(entries, "")))];
    let answers: Vec<_> = [list].into_iter().chain(answers).collect();
    let refused = vec![Step::Send(refused(403))];
    let server = Server::with(move |number| answers.get(number).unwrap_or(&refused).clone()).await;
    let storage = Storage {
        most_of_a_part: PART,
        ..storage_at(&server)
    };
    let (heard, end) = run_over(storage).await;
    (heard, end, server.requests())
}

/// Each byte of each file is asked for once, in its order, and nothing behind the end of a file.
#[tokio::test]
async fn a_read_in_parts_asks_for_each_byte_once() {
    let files = [numbered(&[&[1, 2], &[], &[3]]), numbered(&[&[4]])];
    let entries = [of(&name(0), &files[0], 0), of(&name(1), &files[1], 1)].concat();
    let (mut answers, mut expected) = (Vec::new(), Vec::new());
    for (number, file) in files.iter().enumerate() {
        for part in parts_of(file) {
            answers.push(answer_of(file, &part, &format!("0x{number}"), part.len()));
            expected.push((number, format!("{}-{}", part.start, part.end - 1)));
        }
    }
    let (heard, end, requests) = read_in_parts(&entries, answers).await;
    assert_eq!(heard, ["1 at 100", "2 at 200", "3 at 300", "4 at 400"]);
    assert_eq!(end.unwrap().events, 4);
    assert!(expected.len() > 6, "{} parts", expected.len());
    let asked: Vec<_> = requests[1..]
        .iter()
        .map(|request| {
            let number = usize::from(request.contains("01.avro"));
            (number, asked_of(request).to_owned())
        })
        .collect();
    assert_eq!(asked, expected);
}

/// The connection breaks off in the middle of a part, and the strategy allows no other try. The events of the blocks that have come whole come out, and then the error
/// (decision 0083, point 1).
#[tokio::test]
async fn events_before_a_failed_part_come_out_first() {
    let file = numbered(&[&[1, 2], &[3], &[4]]);
    let entries = [of(&name(0), &file, 0), of(&name(1), &file, 1)].concat();
    let [second, third] =
        [&[&[1, 2][..]][..], &[&[1, 2], &[3]]].map(|blocks| numbered(blocks).len());
    // One byte of the third block is there, and nobody knows its length yet.
    for (comes, expected) in [
        (second - 1, &[][..]),
        (second, &["1 at 100", "2 at 200"]),
        (third + 1, &["1 at 100", "2 at 200", "3 at 300"]),
    ] {
        let answers = parts_of(&file)
            .filter(|part| part.start < comes)
            .map(|part| {
                let count = part.len().min(comes - part.start);
                answer_of(&file, &part, "0x0", count)
            });
        let answers: Vec<_> = answers.collect();
        let whole_ones = comes % PART == 0;
        let (heard, end, requests) = read_in_parts(&entries, answers.clone()).await;
        assert_eq!(heard, expected, "{comes} bytes");
        let error = end.unwrap_err();
        if whole_ones {
            assert_eq!(error.status, Some(403));
        } else {
            assert!(error.kind.starts_with("request: "), "{}", error.kind);
        }
        assert_eq!(error.counts.events, expected.len() as u64);
        // Nothing is asked for anew (decision 0130, point 11), and nothing of the next file.
        assert_eq!(requests.len(), 1 + answers.len() + usize::from(whole_ones));
    }
}

/// The file has another version by the time of its second part.
#[tokio::test]
async fn a_file_that_changes_between_two_parts_ends_the_read_behind_its_events() {
    let file = numbered(&[&[1, 2], &[3]]);
    let entries = of(&name(0), &file, 0);
    let first_block = numbered(&[&[1, 2]]).len();
    let mut answers = Vec::new();
    for part in parts_of(&file) {
        let is_there = part.start < first_block;
        let etag = if is_there { "0x0" } else { "0x1" };
        answers.push(answer_of(&file, &part, etag, part.len()));
        if !is_there {
            break;
        }
    }
    let count = answers.len();
    let (heard, end, requests) = read_in_parts(&entries, answers).await;
    assert_eq!(heard, ["1 at 100", "2 at 200"]);
    assert_eq!(end.unwrap_err().kind, "unavailable: Changed");
    assert_eq!(requests.len(), 1 + count);
}

/// The list of these pages, by these bounds.
async fn listed_by(
    pages: &[(String, &str)],
    bounds: ListBounds,
) -> (Result<usize, NotFetched>, usize) {
    let answers = pages.iter();
    let answers = answers.map(|(entries, next)| answer("200 OK", &page(entries, next)));
    let server = answering(answers.collect()).await;
    let storage = Storage {
        bounds,
        ..storage_at(&server)
    };
    let list = storage.list_of(&WHICH.names().unwrap()).await;
    let count = list.map(|list| list.files.len());
    (count, server.requests().len())
}

/// The bounds of records 0111, point 5, and 0130, point 1.
#[test]
fn a_list_can_have_ten_million_files() {
    const FILES: usize = 10_000_000;
    const DIGITS: usize = 200_000_000;
    const ETAGS: usize = 400_000_000;
    let bounds = ListBounds::default();
    assert!(bounds.hold(FILES, DIGITS, ETAGS).is_ok());
    assert!(matches!(
        bounds.hold(FILES + 1, 0, 0),
        Err(NotFetched::TooManyFiles { most: FILES })
    ));
    assert!(matches!(
        bounds.hold(0, DIGITS + 1, 0),
        Err(NotFetched::TooManyDigits { most: DIGITS })
    ));
    assert!(matches!(
        bounds.hold(0, 0, ETAGS + 1),
        Err(NotFetched::TooManyEtagCharacters { most: ETAGS })
    ));
    assert_eq!(bounds.pages_with_fingerprints, 100_000);
}

/// Neither so many files nor so many pages end it.
#[tokio::test]
async fn a_list_of_more_than_ten_thousand_files_on_many_pages_is_read() {
    let pages: Vec<_> = (0..1_100_usize)
        .map(|number| {
            let of_the_page = |on_it: usize| {
                let second = number * 10 + on_it;
                let (hour, minute) = (second / 3_600, second / 60 % 60);
                let second = second % 60;
                let name =
                    format!("contoso/readings/3/2026/12/30/{hour:02}/{minute:02}/{second:02}.avro");
                listed(&name, 1, 1)
            };
            let entries: String = (0..10).map(of_the_page).collect();
            (entries, format!("m{number}"))
        })
        .collect();
    let mut pages: Vec<_> = pages
        .iter()
        .map(|(entries, next)| (entries.clone(), next.as_str()))
        .collect();
    pages.last_mut().unwrap().1 = "";
    let (count, requests) = listed_by(&pages, ListBounds::default()).await;
    assert_eq!((count.unwrap(), requests), (11_000, 1_100));
}

/// Each bound by itself: what it allows, and one more. A file counts each time that it is listed, and so does a folder. Other names count for nothing.
#[tokio::test]
async fn each_bound_of_the_list_holds_by_itself() {
    const ENOUGH: usize = 1_000;
    let with = |ending: &str, etag: &str| {
        let name = format!("contoso/readings/3/2026/12/30/01/00/00{ending}.avro");
        let properties = format!("<Content-Length>1</Content-Length><Etag>{etag}</Etag>");
        entry(&name, &properties)
    };
    let others = [
        listed("other/2026", 1, 1),
        listed("contoso/readings/4/2026/12/30/01/00/00_123456.avro", 1, 1),
    ]
    .concat();
    // Three files by three names, five digits, and seven characters. The quotes don't count.
    let entries = [with("", "\"ab\""), with("_123", "abc"), with("_45", "ab")].concat();
    let pages = [
        (others, "next"),
        (entries.clone(), "last"),
        (String::new(), ""),
    ];
    type Is = fn(&NotFetched) -> bool;
    let is_files: Is = |error| matches!(error, NotFetched::TooManyFiles { most: 2 });
    let is_digits: Is = |error| matches!(error, NotFetched::TooManyDigits { most: 4 });
    let is_etags: Is = |error| matches!(error, NotFetched::TooManyEtagCharacters { most: 6 });
    for (enough, too_few, is_it) in [
        ([3, ENOUGH, ENOUGH], [2, ENOUGH, ENOUGH], is_files),
        ([ENOUGH, 5, ENOUGH], [ENOUGH, 4, ENOUGH], is_digits),
        ([ENOUGH, ENOUGH, 7], [ENOUGH, ENOUGH, 6], is_etags),
    ] {
        let bounds =
            |[files, digits, etags]: [usize; 3]| ListBounds::for_a_test(files, digits, etags);
        let (count, requests) = listed_by(&pages, bounds(enough)).await;
        assert_eq!((count.unwrap(), requests), (3, 3));
        let (error, requests) = listed_by(&pages, bounds(too_few)).await;
        let error = error.unwrap_err();
        assert!(is_it(&error), "{error:?}");
        assert_eq!(requests, 2);
    }
    // The same file on two pages: its digits and its ETag count twice.
    let once = || with("_123", "\"ab\"");
    let twice = [(once(), "next"), (once(), "")];
    let (count, _) = listed_by(&twice, ListBounds::for_a_test(2, 6, 4)).await;
    assert_eq!(count.unwrap(), 1);
    for (digits, etags) in [(5, 4), (6, 3)] {
        let (error, _) = listed_by(&twice, ListBounds::for_a_test(2, digits, etags)).await;
        let error = error.unwrap_err();
        let expected = if digits == 5 {
            matches!(error, NotFetched::TooManyDigits { most: 5 })
        } else {
            matches!(error, NotFetched::TooManyEtagCharacters { most: 3 })
        };
        assert!(expected, "{error:?}");
    }
    // The same file twice, and a folder.
    let twice = [with("", "a"), with("", "a"), listed(&name(5), 0, 1)].concat();
    let bounds = ListBounds::for_a_test(2, ENOUGH, ENOUGH);
    let (error, _) = listed_by(&[(twice, "")], bounds).await;
    assert!(is_files(&error.unwrap_err()));
}

/// The list would end after that. What should have come behind the marker is missing then. Only of the first two pages a marker is known for good here.
#[tokio::test]
async fn a_marker_that_comes_again_ends_it_with_an_error() {
    for (next, requests) in [
        (&["a", "b", "a", ""][..], 3),
        (&["a", "b", "c", "d", "b", ""], 5),
        (&["a", "b", "c", "d", "e", "d", ""], 6),
    ] {
        let pages: Vec<_> = next.iter().map(|marker| (String::new(), *marker)).collect();
        let (error, asked) = listed_by(&pages, ListBounds::for_a_test(9, 9, 9)).await;
        let error = error.unwrap_err();
        assert!(matches!(error, NotFetched::Circle), "{next:?}: {error:?}");
        assert_eq!(asked, requests, "{next:?}");
    }
}

/// Nothing is asked for then.
#[tokio::test]
async fn a_name_format_that_is_refused_ends_it_at_once() {
    let server = answering(Vec::new()).await;
    let which = WhichFiles {
        format: "{Namespace}",
        ..WHICH
    };
    let error = NotFetched::from(which.names().err().unwrap());
    assert!(matches!(error, NotFetched::Format(_)), "{error:?}");
    assert!(server.requests().is_empty());
}

/// What the trial run hears: each event, the gap item, and at the end the counts or the error with those before it.
async fn first_run(server: &Server) -> (Vec<String>, Result<FirstReadCounts, FirstReadError>) {
    run_over(storage_at(server)).await
}

async fn run_over(storage: Storage) -> (Vec<String>, Result<FirstReadCounts, FirstReadError>) {
    let source = FirstReadSource {
        container: "",
        namespace: WHICH.namespace,
        hub: WHICH.hub,
        partition: WHICH.partition,
    };
    let mut heard = Vec::new();
    let end = reads(Arc::new(storage), source, |item| {
        heard.push(match item {
            FirstReadItem::Event { event, offset } => {
                format!("{} at {offset}", event.sequence_number())
            }
            FirstReadItem::Gap(reason) => reason.to_owned(),
        });
    });
    let end = end.await;
    (heard, end)
}

#[tokio::test]
async fn the_trial_run_hears_of_each_event_and_gap_and_what_the_list_had() {
    let files = [numbered(&[&[1, 2]]), numbered(&[&[4]])];
    let entries = [
        of(&name(0), &files[0], 0),
        of(&name(1), &files[1], 1),
        of("contoso/readings/3/2026/12/30/01/00/00.txt", &files[0], 5),
    ];
    let server = answering(vec![
        answer("200 OK", &page(&entries.concat(), "")),
        answer_with(&files[0], "0x0"),
        answer_with(&files[1], "0x1"),
    ])
    .await;
    let (heard, end) = first_run(&server).await;
    assert_eq!(
        heard,
        [
            "1 at 100",
            "2 at 200",
            "files-continuity-unproven",
            "4 at 400"
        ]
    );
    let counts = FirstReadCounts {
        events: 3,
        gaps: 1,
        files: 2,
        almost_fit: 1,
        pages: 1,
    };
    assert_eq!(end, Ok(counts));
}

#[tokio::test]
async fn the_trial_run_hears_the_kind_of_an_error_and_nothing_that_storage_wrote() {
    let file = numbered(&[&[1]]);
    let entries = [of(&name(0), &file, 0), of(&name(1), &file, 1)].concat();
    let list = answer("200 OK", &page(&entries, ""));
    let refusal =
        "HTTP/1.1 403 No\r\nContent-Length: 0\r\nx-ms-error-code: AuthorizationFailure\r\n\r\n";
    let server = answering(vec![list.clone(), refusal.as_bytes().to_vec()]).await;
    let (heard, end) = first_run(&server).await;
    assert!(heard.is_empty());
    let error = end.unwrap_err();
    assert_eq!(error.kind, "unavailable: Refused");
    assert_eq!(
        (error.status, error.code.as_deref()),
        (Some(403), Some("AuthorizationFailure"))
    );
    // The same at the second file. The event before it has come out.
    let server = answering(vec![
        list.clone(),
        answer_with(&file, "0x0"),
        refusal.as_bytes().to_vec(),
    ])
    .await;
    let (heard, end) = first_run(&server).await;
    assert_eq!(heard, ["1 at 100"]);
    let error = end.unwrap_err();
    assert_eq!(
        (error.kind.as_str(), error.counts.events, error.counts.files),
        ("unavailable: Refused", 1, 2)
    );
    // An unknown code is a text of the server's.
    let server = answering(vec![list.clone()]).await;
    let (_, end) = first_run(&server).await;
    let shown = format!("{end:?}");
    assert!(end.is_err() && !shown.contains(SECRET), "{shown}");
    // The second file is damaged. The event before it has come out, and the counts say so.
    let damaged = vec![0; file.len()];
    let server = answering(vec![
        list,
        answer_with(&file, "0x0"),
        answer_with(&damaged, "0x1"),
    ])
    .await;
    let (heard, end) = first_run(&server).await;
    assert_eq!(heard, ["1 at 100"]);
    let error = end.unwrap_err();
    assert_eq!(
        (error.kind.as_str(), error.counts.events),
        ("capture: BadMagic", 1)
    );
}

/// Capture writes no such text, and the read would look like that of an empty partition.
#[tokio::test]
async fn the_trial_run_takes_no_partition_that_is_not_written_as_a_number() {
    let server = answering(Vec::new()).await;
    let storage = Arc::new(storage_at(&server));
    for partition in ["", "03", "+3", "3 ", "x"] {
        let source = FirstReadSource {
            container: "",
            namespace: WHICH.namespace,
            hub: WHICH.hub,
            partition,
        };
        let error = reads(Arc::clone(&storage), source, |_| {})
            .await
            .unwrap_err();
        assert_eq!(error.kind, "partition");
    }
    assert!(server.requests().is_empty());
}

#[test]
fn what_the_trial_run_takes_and_gives_shows_no_setting_and_no_offset() {
    let source = FirstReadSource {
        container: SECRET,
        namespace: SECRET,
        hub: SECRET,
        partition: SECRET,
    };
    let shown = format!("{source:?}{source:#?}");
    assert!(!shown.contains(SECRET), "{shown}");
    let file = numbered(&[&[1]]);
    let name = name(0);
    let files = [ListedFile {
        name: &name,
        content: Content::Bytes(&file),
    }];
    let mut read = MemoryRead::from_the_earliest(&files, Limits::default());
    let Some(Ok(Item::Events(events))) = read.next() else {
        panic!("no event")
    };
    let event = events.events().next().unwrap();
    let offset = SECRET;
    let item = FirstReadItem::Event { event, offset };
    // Only what the event shows of itself, which has no offset either.
    assert_eq!(format!("{item:?}"), format!("Event({event:?})"));
    assert!(!format!("{item:#?}").contains(SECRET));
}

/// A search whose requests share one limit gives each of them what is left of it. Without that, a request has the limit of the storage.
#[tokio::test]
async fn a_request_for_a_part_has_the_limit_that_it_is_given() {
    let file = numbered(&[&[1]]);
    let server = answering(vec![
        answer("200 OK", &page(&of(&name(0), &file, 0), "")),
        answer_with(&file, "0x0"),
    ])
    .await;
    let storage = Storage {
        limit: Some(Duration::from_secs(3_600)),
        ..storage_at(&server)
    };
    let source = FilesInStorage::new(Arc::new(storage), WHICH.names().unwrap());
    assert_eq!(
        source.limit_of_a_request(),
        Some(Duration::from_secs(3_600))
    );
    let list = source.lists().await.unwrap();
    let asks = |limit| source.fetches(list[0].clone(), 0..file.len(), limit);
    let none = asks(Some(Duration::ZERO)).await;
    let Some(NoMoreBytes::Failed(NotFetched::Request(RequestError::Ended { end, .. }))) =
        none.no_more
    else {
        panic!("no time is left");
    };
    assert_eq!(end.reason, EndReason::TimeIsUp);
    assert_eq!(server.requests().len(), 1, "nothing but the list went out");
    assert!(asks(None).await.no_more.is_none());
}

/// A page, an answer about a name, and a part of a file: each that comes whole moves it on. The server holds each answer back until the test has looked at what the one before has done. A
/// request that brings nothing changes nothing.
#[tokio::test]
async fn each_request_that_brings_what_it_asked_for_is_progress() {
    let file = numbered(&[&[1]]);
    let entries = [of(&name(0), &file, 0), listed(&name(1), 0, 1)].concat();
    let folder = properties("200 OK", "x-ms-resource-type: directory\r\n");
    let gates: [Arc<Gate>; 2] = Default::default();
    let [about_the_name, at_the_end] = gates.clone();
    let (length, last) = (file.len(), file.len() - 1);
    // All bytes of the file come, and the end of the answer only later.
    let head = format!(
        "HTTP/1.1 206 OK\r\nTransfer-Encoding: chunked\r\nContent-Range: bytes 0-{last}/{length}\r\nETag: \"0x0\"\r\n\r\n{length:x}\r\n"
    );
    let whole_part = [head.as_bytes(), &file, b"\r\n"].concat();
    let server = Server::with(move |number| match number {
        0 => vec![Step::Send(answer("200 OK", &page(&entries, "")))],
        1 => vec![
            Step::StopAt(Arc::clone(&about_the_name)),
            Step::Send(folder.clone()),
        ],
        2 => vec![
            Step::Send(whole_part.clone()),
            Step::StopAt(Arc::clone(&at_the_end)),
            Step::Send(b"0\r\n\r\n".to_vec()),
        ],
        _ => vec![Step::Send(refused(403))],
    })
    .await;
    let source = FilesInStorage::new(Arc::new(storage_at(&server)), WHICH.names().unwrap());
    assert_eq!(source.last_progress(), None);

    let lists = tokio::spawn(source.lists());
    gates[0].is_reached().await;
    let paged = source.last_progress().unwrap();
    gates[0].opens();
    let list = lists.await.unwrap().unwrap();
    let listed = source.last_progress().unwrap();
    assert!(listed > paged);

    let fetches = tokio::spawn(source.fetches(list[0].clone(), 0..length, None));
    gates[1].is_reached().await;
    let comes = async {
        while source.last_progress() == Some(listed) {
            tokio::task::yield_now().await;
        }
    };
    let soon = Duration::from_secs(20);
    let came = tokio::time::timeout(soon, comes).await;
    assert!(came.is_ok(), "the bytes count as they come");
    let came = source.last_progress().unwrap();
    gates[1].opens();
    assert!(fetches.await.unwrap().no_more.is_none());
    let fetched = source.last_progress().unwrap();
    assert!(fetched > came, "the whole part counts too");

    let refused = source.fetches(list[0].clone(), 0..length, None).await;
    assert!(refused.no_more.is_some());
    assert!(source.lists().await.is_err());
    assert_eq!(source.last_progress(), Some(fetched));
}
