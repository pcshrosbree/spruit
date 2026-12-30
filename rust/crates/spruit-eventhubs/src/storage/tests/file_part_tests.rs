//! A request for the bytes of a file, beyond what the shared cases show.

use std::path::Path;
use std::sync::Arc;
use std::time::Duration;

use azure_core::credentials::AccessToken;
use azure_core::http::policies::Policy;
use azure_core::http::{Context, Method, Request, Url};
use azure_core::time::OffsetDateTime;
use tokio::time;

use super::asking::{StillClock, Tries, container_of, last_failure, question};
use super::entry_tests::asking_for;
use super::server::{Gate, SECRET, Server, Step};
use super::shown::{hears_now, shown_question};
use crate::capture_file::CaptureFile;
use crate::retry::RequestKind::ReadFile;
use crate::retry::run::RequestError;
use crate::retry::silence::Silence;
use crate::retry::{RetryFailure, StorageMemory, TryResult};
use crate::storage::Unusable;
use crate::storage::answer_error::AnswerError;
use crate::storage::container::PartSender;
use crate::storage::file_part::{FilePart, LONGEST_FILE, NotAsked, room};
use crate::storage::list_page::Entry;
use crate::storage::lookup::Lookup;
use crate::storage::token::Token;
use crate::storage::wire::{Watch, Wire, since_1970};

pub(super) fn listed(length: Option<u64>) -> Entry {
    Entry {
        name: "a/0.avro".to_owned(),
        length,
        etag: Some("0x8D".to_owned()),
        is_archived: false,
    }
}

/// The right answer for the whole of a file with this content, and a secret in its other headers.
pub(super) fn answer_with(file: &[u8], etag: &str) -> Vec<u8> {
    let (length, last) = (file.len(), file.len() - 1);
    let mut answer = format!(
        "HTTP/1.1 206 {SECRET}\r\nContent-Length: {length}\r\nContent-Range: bytes 0-{last}/{length}\r\n\
         ETag: \"{etag}\"\r\nSet-Cookie: id={SECRET}\r\n\r\n"
    )
    .into_bytes();
    answer.extend_from_slice(file);
    answer
}

fn asking(server: &Server, part: FilePart) -> PartSender {
    PartSender::asking(container_of(server.container(), Arc::default()), part)
}

/// Asks once for a file with so many bytes.
async fn bytes(
    server: &Server,
    length: usize,
) -> Result<Result<Vec<u8>, AnswerError>, RequestError> {
    let part = FilePart::whole(&listed(u64::try_from(length).ok())).unwrap();
    question(asking(server, part), &Tries::at_most(1))
        .outcome()
        .await
}

#[test]
fn a_file_is_asked_for_only_if_the_list_says_enough_of_it() {
    let whole = FilePart::whole(&listed(Some(LONGEST_FILE))).unwrap();
    assert_eq!(
        (whole.first, whole.length, whole.file_length),
        (0, LONGEST_FILE, LONGEST_FILE)
    );
    for length in [None, Some(0)] {
        assert_eq!(FilePart::whole(&listed(length)), Err(NotAsked::NoLength));
    }
    let without_an_etag = Entry {
        etag: None,
        ..listed(Some(7))
    };
    assert_eq!(FilePart::whole(&without_an_etag), Err(NotAsked::NoEtag));
    let without_an_address = Entry {
        name: "a/../b".to_owned(),
        ..listed(Some(7))
    };
    assert_eq!(
        FilePart::whole(&without_an_address),
        Err(NotAsked::NoAddress)
    );
}

#[test]
fn the_error_for_a_file_that_is_too_long_names_both_numbers() {
    let error = FilePart::whole(&listed(Some(LONGEST_FILE + 1))).unwrap_err();
    assert_eq!(
        error.to_string(),
        "the file has 67108865 bytes, and Spruit reads files of at most 67108864 bytes"
    );
}

/// A step holds the old room and the new one, also with pieces of odd sizes, as they come. For the longest file, that is 96 MiB.
#[test]
fn the_room_for_a_part_never_grows_past_it() {
    let longest = usize::try_from(LONGEST_FILE).unwrap();
    for most in [1, 1_000, 65_536, 65_537, longest / 2 + 1, longest] {
        for piece in [1_460, 16_384, 200_000] {
            let (mut held, mut has) = (0, 0);
            while has < most {
                has = most.min(has + piece);
                if has > held {
                    let new = room(has, most);
                    assert!(new >= has && new <= most, "{new} of {most}");
                    // By what has come, and not by what is still to come.
                    assert!(new <= 65_536.max(2 * has), "{new} for {has} of {most}");
                    assert!(held + new <= 2 * most && held + new <= longest / 2 * 3);
                    held = new;
                }
            }
        }
    }
}

#[tokio::test]
async fn a_part_takes_no_more_room_than_it_has_bytes() {
    let file = vec![7; 100_000];
    let server = Server::always(answer_with(&file, "0x8D")).await;
    let brought = bytes(&server, file.len()).await.unwrap().unwrap();
    assert_eq!(brought, file);
    assert_eq!(brought.capacity(), file.len());
}

/// No digits are no number, and not the number 0.
#[tokio::test]
async fn a_range_without_its_first_number_is_not_the_part() {
    let whole = String::from_utf8(answer_with(b"file", "0x8D")).unwrap();
    let without = whole.replace("bytes 0-3/4", "bytes -3/4");
    assert_ne!(without, whole);
    let server = Server::always(without.into_bytes()).await;
    let outcome = bytes(&server, 4).await.unwrap();
    assert_eq!(outcome.unwrap_err().why, Unusable::Unexpected);
}

/// The library divides a download into parts of 4 MiB unless it is told otherwise. Then a try would bring only the first of them.
#[tokio::test]
async fn a_file_of_several_mebibytes_is_asked_for_in_one_piece() {
    let file: Vec<u8> = (0..=250).cycle().take(5 * 1024 * 1024).collect();
    let server = Server::always(answer_with(&file, "0x8D")).await;
    let brought = bytes(&server, file.len()).await.unwrap().unwrap();
    assert!(brought == file, "{} bytes", brought.len());
    let requests = server.requests();
    assert_eq!(requests.len(), 1);
    let ranges: Vec<_> = requests[0]
        .lines()
        .filter(|line| line.to_lowercase().contains("range:"))
        .filter_map(|line| line.split_once(": "))
        .map(|(_, range)| range)
        .collect();
    assert_eq!(ranges, ["bytes=0-5242879"]);
}

/// Without quotes, a star would mean any version of the file.
#[tokio::test]
async fn a_listed_etag_that_is_a_star_goes_out_in_quotes() {
    let server = Server::always(answer_with(b"file", "*")).await;
    let entry = Entry {
        etag: Some("*".to_owned()),
        ..listed(Some(4))
    };
    let part = FilePart::whole(&entry).unwrap();
    let outcome = question(asking(&server, part), &Tries::at_most(1))
        .outcome()
        .await;
    assert_eq!(outcome.unwrap(), Ok(b"file".to_vec()));
    let head = server.requests()[0].to_lowercase();
    assert!(head.contains("\r\nif-match: \"*\"\r\n"), "{head}");
}

/// The same address as for the question whether an entry is a folder, which has a test for each odd name.
#[tokio::test]
async fn a_request_for_a_file_has_the_address_of_the_question_about_it() {
    let server = Server::always(answer_with(b"file", "0x8D")).await;
    for name in [
        "a/0.avro",
        "a?b#c&d=e",
        "100%",
        "a\\..\\b",
        "http://b/c",
        "ä",
    ] {
        let entry = Entry {
            name: name.to_owned(),
            ..listed(Some(4))
        };
        let part = FilePart::whole(&entry).unwrap();
        let outcome = question(asking(&server, part), &Tries::at_most(1))
            .outcome()
            .await;
        assert_eq!(outcome.unwrap(), Ok(b"file".to_vec()), "{name}");
        let asked = question(asking_for(name, &server), &Tries::at_most(1))
            .outcome()
            .await;
        drop(asked);
        let requests = server.requests();
        let [.., file, entry] = requests.as_slice() else {
            panic!("{requests:?}")
        };
        let path = |head: &str| head.split(' ').nth(1).unwrap().to_owned();
        assert!(file.starts_with("GET ") && entry.starts_with("HEAD "));
        assert_eq!(path(file), path(entry), "{name}");
    }
}

/// The bytes of the first try count for nothing: the next one asks for the whole file again.
#[tokio::test]
async fn after_an_answer_that_broke_off_the_whole_file_is_asked_for_again() {
    let whole = answer_with(b"file", "0x8D");
    let server = Server::with(move |number| {
        let sent = if number == 0 {
            // The first two bytes, and they are others.
            let head = whole.len() - 4;
            [&whole[..head], b"xx"].concat()
        } else {
            whole.clone()
        };
        vec![Step::Send(sent), Step::Close]
    })
    .await;
    let strategy = Tries::at_most(2);
    let part = FilePart::whole(&listed(Some(4))).unwrap();
    let outcome = question(asking(&server, part), &strategy).outcome().await;
    assert_eq!(outcome.unwrap(), Ok(b"file".to_vec()));
    assert_eq!(strategy.heard(), [TryResult::Failed, TryResult::Answered]);
    let requests = server.requests();
    let ranges: Vec<_> = requests
        .iter()
        .flat_map(|head| head.lines())
        .filter(|line| line.to_lowercase().contains("range:"))
        .map(|line| line.split_once(": ").unwrap().1)
        .collect();
    assert_eq!(ranges, ["bytes=0-3"; 2]);
}

/// An answer that is wrong for good ends the request without another try, and the strategy hears that the try was answered.
#[tokio::test]
async fn an_answer_that_is_wrong_is_not_asked_for_again() {
    let server = Server::always(answer_with(b"file", "0x8E")).await;
    let strategy = Tries::at_most(5);
    let part = FilePart::whole(&listed(Some(4))).unwrap();
    let outcome = question(asking(&server, part), &strategy).outcome().await;
    assert_eq!(outcome.unwrap().unwrap_err().why, Unusable::Changed);
    assert_eq!(strategy.heard(), [TryResult::Answered]);
    assert_eq!(server.requests().len(), 1);
}

#[tokio::test]
async fn nothing_that_the_server_wrote_comes_out_with_a_refused_file() {
    for status in ["403", "404", "412", "416", "200", "503"] {
        let answer = format!(
            "HTTP/1.1 {status} {SECRET}\r\nContent-Length: 11\r\nETag: \"{SECRET}\"\r\nContent-Range: {SECRET}\r\n\
             x-ms-error-code: {SECRET}\r\nx-ms-request-id: {SECRET}\r\n\r\n{SECRET}"
        );
        let server = Server::always(answer.into_bytes()).await;
        let outcome = bytes(&server, 4).await;
        let shown = format!("{outcome:?}{outcome:#?}");
        assert!(!matches!(outcome, Ok(Ok(_))), "{shown}");
        assert!(!shown.contains(SECRET), "{shown}");
    }
}

/// The library has a way of its own to ask once more. Whatever it does, a try is one request, and nothing prints the bytes that this one has brought.
#[tokio::test]
async fn a_try_sends_one_request_even_if_the_library_sends_two() {
    let server = Server::always(answer_with(b"file", "0x8D")).await;
    let lookup = Lookup::of_the_system(Arc::<StorageMemory>::default());
    let wire = Wire::new(&server.container(), lookup, since_1970).unwrap();
    let watch = Watch::telling(Silence::of(ReadFile).hearing());
    let until = OffsetDateTime::UNIX_EPOCH + Duration::from_secs(1);
    let token = Token::of(&AccessToken::new("text", until)).unwrap();
    let context = Context::new()
        .with_value(watch.clone())
        .with_value(token)
        .with_value(FilePart::whole(&listed(Some(4))).unwrap());
    let url: Url = format!("{}/a", server.container()).parse().unwrap();
    for _ in 0..2 {
        let mut request = Request::new(url.clone(), Method::Get);
        // The library hears of no success, so it looks for no more parts.
        wire.send(&context, &mut request, &[]).await.unwrap_err();
    }
    assert_eq!(server.requests().len(), 1);
    assert_eq!(watch.fault(), None);
    let shown = format!("{watch:?}{watch:#?}");
    assert!(!shown.contains("102") && !shown.contains("file"), "{shown}");
    assert_eq!(watch.takes_bytes(), Some(b"file".to_vec()));
}

#[tokio::test(start_paused = true)]
async fn each_piece_of_a_file_begins_the_silence_anew_and_the_end_ends_it() {
    let still = StillClock::new();
    let whole = answer_with(b"0123456789", "0x8D");
    let head = whole.len() - 10;
    let gates: [Arc<Gate>; 3] = Default::default();
    let mut steps = Vec::new();
    for (piece, gate) in [&whole[..head], &whole[head..head + 1], &whole[head + 1..]]
        .into_iter()
        .zip(&gates)
    {
        steps.push(Step::StopAt(Arc::clone(gate)));
        steps.push(Step::Send(piece.to_vec()));
    }
    let server = Server::with(move |_| steps.clone()).await;
    let part = FilePart::whole(&listed(Some(10))).unwrap();
    let (mut asked, hearing) = shown_question(asking(&server, part), &Tries::at_most(1));
    for (number, gate) in gates.iter().enumerate() {
        gate.is_reached().await;
        time::advance(Duration::from_secs(29)).await;
        gate.opens();
        if number < 2 {
            hears_now(&hearing, &still).await;
        }
    }
    assert_eq!(asked.outcome().await.unwrap(), Ok(b"0123456789".to_vec()));
    // The file is whole. What is done with it now is no silence of storage.
    assert_eq!(hearing.get().unwrap().heard_at(), None);
}

/// The end of the answer has to come too. Until then, it is silence.
#[tokio::test(start_paused = true)]
async fn a_file_whose_answer_never_ends_has_no_answer() {
    let still = StillClock::new();
    // One byte comes in one piece.
    let whole = answer_with(b"f", "0x8D");
    // Without a length, only the end of the connection ends the answer.
    let text = String::from_utf8(whole).unwrap();
    let sent = text.replace("Content-Length: 1\r\n", "").into_bytes();
    let (body, head) = (&sent[sent.len() - 1..], &sent[..sent.len() - 1]);
    let gates: [Arc<Gate>; 2] = Default::default();
    let steps = vec![
        Step::StopAt(Arc::clone(&gates[0])),
        Step::Send(head.to_vec()),
        Step::StopAt(Arc::clone(&gates[1])),
        Step::Send(body.to_vec()),
        Step::UntilClosed(Arc::default()),
    ];
    let server = Server::with(move |_| steps.clone()).await;
    let part = FilePart::whole(&listed(Some(1))).unwrap();
    let (mut asked, hearing) = shown_question(asking(&server, part), &Tries::at_most(1));
    for gate in &gates {
        gate.is_reached().await;
        time::advance(Duration::from_secs(1)).await;
        gate.opens();
        // First the headers, and then the one byte of the file.
        hears_now(&hearing, &still).await;
    }
    time::advance(Duration::from_secs(30)).await;
    let outcome = asked.outcome().await;
    assert_eq!(last_failure(&outcome), Some(RetryFailure::NoAnswer));
    assert!(still.is_still());
}

/// From the server to the events, with a file that Azure's own form has.
#[tokio::test]
async fn the_events_of_a_file_from_storage_are_those_of_the_same_file_in_memory() {
    let path =
        Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/samples/readings.avro");
    let file = std::fs::read(path).unwrap();
    let server = Server::always(answer_with(&file, "0x8D")).await;
    let brought = bytes(&server, file.len()).await.unwrap().unwrap();
    let events = |file: &[u8]| {
        let file = CaptureFile::open(file).unwrap();
        let blocks = file.blocks().map(|block| format!("{:?}", block.unwrap()));
        blocks.collect::<Vec<_>>()
    };
    let read = events(&brought);
    assert!(!read.is_empty());
    assert_eq!(read, events(&file));
}
