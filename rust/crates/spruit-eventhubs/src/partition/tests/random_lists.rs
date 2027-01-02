//! Random lists of files and starts for the searches, with files that are damaged, changed, gone or without events, offsets that come again, and two histories.

use proptest::collection::vec;
use proptest::option;
use proptest::prelude::*;
use serde_json::{Value, json};

use super::at_millisecond;
use crate::Timestamp;
use crate::event::position::EventPosition;
use crate::partition::resume::{Reference, Resume, Side};
use crate::partition::search::Start;

/// More than ten seconds behind another event's is another history's.
const TIMES: [i64; 4] = [100_000, 101_000, 120_000, 90_000];
const OFFSETS: [&str; 3] = ["a", "b", "c"];
const FAULTS: [&str; 6] = [
    "file-gone",
    "file-changed",
    "file-in-archive-tier",
    "bad-sync-marker",
    "limit-exceeded",
    "unsupported-codec",
];

/// By how much its number is higher than the one before, its time and its offset.
type Made = (i64, usize, usize);

pub(super) fn a_file() -> impl Strategy<Value = (Vec<Vec<Made>>, Option<usize>)> {
    // Most numbers rise. Time and offset are the first ones more often than not.
    let step = prop_oneof![6 => 1_i64..3, 1 => -3_i64..1];
    let time = prop_oneof![4 => Just(0_usize), 3 => 1_usize..5];
    let offset = prop_oneof![3 => Just(0_usize), 2 => 1_usize..3];
    let block = vec((step, time, offset), 0..4);
    let fault = prop_oneof![3 => Just(None), 2 => (0..FAULTS.len()).prop_map(Some)];
    (vec(block, 0..4), fault)
}

/// The numbers go on from file to file.
pub(super) fn made(files: &[(Vec<Vec<Made>>, Option<usize>)]) -> Vec<Value> {
    let mut number = 0;
    let mut event = |(step, time, offset): &Made| {
        number += step;
        json!([number, TIMES.get(*time), OFFSETS[*offset]])
    };
    let mut made = Vec::new();
    for (blocks, fault) in files {
        let fault = fault.map(|fault| FAULTS[fault]);
        let has_none = matches!(
            fault,
            Some("file-gone" | "file-changed" | "file-in-archive-tier" | "unsupported-codec")
        );
        let blocks: Vec<Vec<_>> = (blocks.iter().filter(|_| !has_none))
            .map(|block| block.iter().map(&mut event).collect())
            .collect();
        made.push(json!({ "blocks": blocks, "fault": fault }));
    }
    made
}

/// Each kind of start that searches.
pub(super) fn a_start() -> impl Strategy<Value = Start> {
    let number = || 0_i64..16;
    let offset = || (0..OFFSETS.len()).prop_map(|offset| OFFSETS[offset].to_owned());
    // At the event, or behind it with the checkpoint's merge time.
    let side = prop_oneof![
        Just(Side::At),
        option::of(95_000_i64..125_000).prop_map(|merge_time| Side::After { merge_time }),
    ];
    let resume = (number(), 0..TIMES.len(), offset(), any::<bool>(), side).prop_map(
        |(sequence_number, time, offset, past_unreadable, side)| {
            Start::Resume(Resume {
                event: Reference {
                    position: EventPosition {
                        sequence_number,
                        enqueued_time: Timestamp::new(TIMES[time]),
                    },
                    offset,
                },
                side,
                past_unreadable,
            })
        },
    );
    let times = [89_000, 90_000, 100_500, 120_000, 120_001].map(at_millisecond);
    let at_offset = (offset(), option::of(number()), any::<bool>()).prop_map(
        |(offset, sequence_number, is_behind)| {
            if is_behind {
                Start::AfterOffset {
                    offset,
                    sequence_number,
                }
            } else {
                Start::AtOffset {
                    offset,
                    sequence_number,
                }
            }
        },
    );
    prop_oneof![
        6 => resume,
        2 => number().prop_map(Start::AtNumber),
        2 => proptest::sample::select(times.to_vec()).prop_map(Start::AtTime),
        2 => at_offset,
        1 => Just(Start::Newest),
    ]
}
