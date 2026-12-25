//! Usage: `allocations calls|places FILE [--passes N] [--fresh-batch | --keep-batches] [--plant]`
//!
//! - `calls`: the allocations and reallocations of each step of a read, and the most memory in use.
//! - `places`: where the calls of one more pass come from, once everything is warm.
//! - `--fresh-batch`: a new batch for each block, and the one before is dropped.
//! - `--keep-batches`: a new batch for each block, and all of a file are kept until its end.
//! - `--plant`: allocates 24 bytes for each event, on purpose. `calls` has to find it.

#[allow(
    dead_code,
    unused_imports,
    unfulfilled_lint_expectations,
    reason = "the library's reader is not whole yet, and this uses a part"
)]
#[path = "../../../../rust/crates/spruit-eventhubs/src"]
mod library {
    pub(crate) mod capture;
    pub(crate) mod capture_file;
    pub(crate) mod event;
    pub(crate) mod read_error;
    pub(crate) mod timestamp;
}
mod counting;

// The library's files name each other from the crate's root.
#[allow(unused_imports, reason = "only the library's files use some of them")]
use {
    capture::{CaptureErrorKind, CaptureFormatError, PropertyValue},
    event::EventHubsEvent,
    library::{capture, capture_file, event, read_error, timestamp},
    read_error::ReadError,
    timestamp::Timestamp,
};

use capture::header::Header;
use capture::limits::Limits;
use capture::reader::BlockReader;
use capture::schema;
use counting::{Counts, counts};
use event::batch::{EventBatch, ReadState};
use std::hint::black_box;

/// More than a file has blocks, so that the list of kept batches does not grow.
const MOST_KEPT: usize = 64;

type Failure = Box<dyn std::error::Error>;

/// The allocator calls of the steps of one pass.
#[derive(Debug, Default, Clone, Copy)]
struct Steps {
    open: Step,
    first_block: Step,
    later_blocks: Step,
    resolve: Step,
    /// Going through the events, as a consumer does.
    consume: Step,
    blocks: u64,
    events: u64,
}

#[derive(Debug, Default, Clone, Copy)]
struct Step {
    calls: u64,
    bytes: u64,
}

impl Step {
    /// Adds what was counted since `at`, and moves `at` on.
    fn add_since(&mut self, at: &mut Counts) {
        let now = counts();
        self.calls += now.allocs + now.reallocs - at.allocs - at.reallocs;
        self.bytes += now.bytes - at.bytes;
        *at = now;
    }
}

#[derive(Debug, Clone, Copy)]
struct Options {
    fresh_batch: bool,
    keep_batches: bool,
    plant: bool,
}

fn pass(file: &[u8], batch: &mut EventBatch, options: Options) -> Result<Steps, Failure> {
    let mut steps = Steps::default();
    let mut kept = Vec::with_capacity(if options.keep_batches { MOST_KEPT } else { 0 });
    let mut at = counts();
    let limits = Limits::default();
    let header = Header::read(file, &limits).map_err(|e| format!("{e:?}"))?;
    let found =
        schema::identify(header.schema_json, header.schema_offset).map_err(|e| format!("{e:?}"))?;
    let mut reader = BlockReader::new(file, &header, found, limits);
    let mut read = ReadState::default();
    steps.open.add_since(&mut at);
    loop {
        if options.keep_batches {
            kept.push(std::mem::replace(batch, EventBatch::new()));
        } else if options.fresh_batch {
            *batch = EventBatch::new();
        }
        let more = reader
            .read_block(batch.stored_mut())
            .map_err(|e| format!("{e:?}"))?;
        let step = if steps.blocks == 0 {
            &mut steps.first_block
        } else {
            &mut steps.later_blocks
        };
        step.add_since(&mut at);
        if !more {
            return Ok(steps);
        }
        batch.resolve(&mut read).map_err(|e| format!("{e:?}"))?;
        if options.plant {
            for _ in batch.events() {
                black_box(Vec::<u8>::with_capacity(24));
            }
        }
        steps.resolve.add_since(&mut at);
        steps.blocks += 1;
        steps.events += consume(batch);
        steps.consume.add_since(&mut at);
    }
}

/// Reads every value of every event, and returns how many events there were.
fn consume(batch: &EventBatch) -> u64 {
    let mut events = 0;
    for event in batch.events() {
        events += 1;
        black_box((
            event.sequence_number(),
            event.enqueued_time(),
            event.merge_time(),
        ));
        black_box((event.offset(), event.partition_key(), event.body()));
        event.properties().iter().for_each(|entry| {
            black_box(entry);
        });
        event.annotations().iter().for_each(|entry| {
            black_box(entry);
        });
        let fields = event.fields();
        black_box((
            fields.message_id(),
            fields.content_type(),
            fields.correlation_id(),
        ));
        event.dropped().for_each(|entry| {
            black_box(entry);
        });
    }
    events
}

fn print(name: &str, step: Step) {
    println!("step {name} calls {} bytes {}", step.calls, step.bytes);
}

fn main() -> Result<(), Failure> {
    let args: Vec<String> = std::env::args().collect();
    let has = |name: &str| args.iter().any(|arg| arg == name);
    let passes = match args.iter().position(|arg| arg == "--passes") {
        Some(at) => args[at + 1].parse()?,
        None => 12_u32,
    };
    let options = Options {
        fresh_batch: has("--fresh-batch"),
        keep_batches: has("--keep-batches"),
        plant: has("--plant"),
    };
    let file = std::fs::read(&args[2])?;
    let before = counts().live;
    let mut batch = EventBatch::new();
    counting::reset_peak();
    let first = pass(&file, &mut batch, options)?;
    let mut last = first;
    for _ in 1..passes {
        last = pass(&file, &mut batch, options)?;
    }
    let now = counts();
    match args[1].as_str() {
        "calls" => {
            println!("blocks {} events {}", last.blocks, last.events);
            print("first pass, first block", first.first_block);
            print("first pass, later blocks", first.later_blocks);
            print("first pass, resolve", first.resolve);
            print("open", last.open);
            print("first block", last.first_block);
            print("later blocks", last.later_blocks);
            print("resolve", last.resolve);
            print("consume", last.consume);
            println!("most in use besides the file {}", now.peak - before);
            println!("in use after the last pass {}", now.live - before);
        }
        "places" => {
            counting::note_places(true);
            pass(&file, &mut batch, options)?;
            counting::note_places(false);
            for (place, (calls, bytes)) in counting::places() {
                println!("place calls {calls} bytes {bytes} {place}");
            }
        }
        other => return Err(format!("no mode {other}").into()),
    }
    Ok(())
}
