//! Reads one Capture file in an asynchronous program, on another thread. The documentation site shows the region below.
//!
//! Usage: `cargo run --example read_on_another_thread -- PATH`

#![expect(clippy::print_stdout, reason = "a sample shows its result")]

// <read-on-another-thread>
// Before you use this in production: https://pcshrosbree.github.io/spruit/samples/read-on-another-thread.html
use std::error::Error;
use std::path::PathBuf;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};

use spruit_eventhubs::LocalCaptureFile;

type AnyError = Box<dyn Error + Send + Sync>;

async fn print_count(path: PathBuf, stop: Arc<AtomicBool>) -> Result<(), AnyError> {
    // The opening and the whole loop run on another thread.
    let count = tokio::task::spawn_blocking(move || {
        let file = LocalCaptureFile::open(&path)?;
        let mut blocks = file.blocks();
        let mut events = 0;
        // The program can stop before each block, but not while it waits for the disk.
        while !stop.load(Ordering::Relaxed) {
            let Some(block) = blocks.next() else {
                return Ok::<usize, AnyError>(events);
            };
            events += block?.events().count();
        }
        Err("stopped".into())
    })
    .await??;

    println!("{count} events");
    Ok(())
}
// </read-on-another-thread>

fn main() -> Result<(), AnyError> {
    let path = std::env::args_os()
        .nth(1)
        .ok_or("give the path of a Capture file")?;
    // Another task of the program would set it, for example when the program is to end.
    let stop = Arc::new(AtomicBool::new(false));
    tokio::runtime::Builder::new_current_thread()
        .build()?
        .block_on(print_count(path.into(), stop))
}
