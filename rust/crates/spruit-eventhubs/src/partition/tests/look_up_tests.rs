//! The search for a checkpoint's event. The shared lists and the random ones show the rest.

use serde_json::json;

use super::Files;
use super::made_files::FileMaker;
use crate::capture::limits::Limits;
use crate::event::position::EventPosition;
use crate::partition::FilesRead;
use crate::partition::files_error::FilesError;
use crate::partition::resume::{Reference, Resume, Side};
use crate::partition::search::Start;
use crate::{CaptureErrorKind, ReadError, Timestamp};

/// The last file begins early enough by its number and too late by its time. It holds the very event of the checkpoint, but behind a number that falls. So it doesn't count while it is looked
/// at alone, and on the way forward the fault ends the read. With a file before it, the search goes back to that one in between.
#[test]
fn a_falling_number_in_the_file_that_begins_too_late_is_not_passed_over() {
    let events = json!([[3, 101_000, "a"], [2, 101_000, "a"], [5, 100_000, "a"]]);
    for with_one_before in [false, true] {
        let before = with_one_before.then(|| json!([[1, 99_000, "a"]]));
        let blocks = before.into_iter().chain([events.clone()]);
        let files = blocks.map(|block| {
            let file = json!({ "blocks": [block], "fault": null });
            FileMaker::new().make(&file)
        });
        let files = Files::with_states(files);
        let resume = Resume {
            event: Reference {
                position: EventPosition {
                    sequence_number: 5,
                    enqueued_time: Timestamp::new(100_000),
                },
                offset: "a".to_owned(),
            },
            side: Side::At,
            past_unreadable: false,
        };
        let listed = files.listed();
        let mut read = FilesRead::new(&listed, Start::Resume(resume), Limits::default());
        let Some(Err(FilesError::Read(ReadError::Capture(error)))) = read.next() else {
            panic!("the read has gone on, {with_one_before}");
        };
        assert_eq!(error.kind(), CaptureErrorKind::SequenceNumberNotRising);
    }
}
