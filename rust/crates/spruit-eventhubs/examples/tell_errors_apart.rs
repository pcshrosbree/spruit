//! Tells a damaged file from a sound one that Spruit does not read, and both from a fault of the disk. The documentation site
//! shows the region below.
//!
//! Usage: `cargo run --example tell_errors_apart -- PATH`

#![expect(clippy::print_stdout, reason = "a sample shows its result")]
#![expect(
    clippy::wildcard_enum_match_arm,
    reason = "every other kind that there is means damage"
)]

use std::error::Error;

// <tell-errors-apart>
// Before you use this in production: https://pcshrosbree.github.io/spruit/samples/tell-errors-apart.html
use std::path::Path;
use std::process::ExitCode;

use spruit_eventhubs::{CaptureErrorKind, LocalCaptureFile, ReadError};

fn count_events(path: &Path) -> Result<usize, ReadError> {
    let file = LocalCaptureFile::open(path)?;
    file.blocks().map(|block| Ok(block?.events().count())).sum()
}

fn print_what_helps(path: &Path) -> ExitCode {
    match count_events(path) {
        Ok(count) => {
            println!("{count} events");
            return ExitCode::SUCCESS;
        }
        Err(ReadError::Capture(error)) => match error.kind() {
            CaptureErrorKind::LimitExceeded => {
                if let Some((limit, value)) = error.limit() {
                    println!("over a limit: {limit:?}, {value}");
                }
                println!("The file can be sound. Spruit does not read it.");
            }
            kind @ (CaptureErrorKind::BadMagic
            | CaptureErrorKind::UnexpectedSchema
            | CaptureErrorKind::UnsupportedCodec) => {
                println!("not a kind of file that Spruit reads: {kind:?}");
                println!("Look at where the file comes from. It can be sound.");
            }
            kind @ (CaptureErrorKind::SequenceNumberNotRising
            | CaptureErrorKind::EnqueuedTimeUnusable
            | CaptureErrorKind::OffsetUnusable) => {
                println!("an event that Spruit cannot use: {kind:?}");
                println!("Look at where the file comes from. The events before this one are good.");
            }
            // Every other kind means damage today. A later version of Spruit can add kinds that don't.
            kind => {
                println!("damaged: {kind:?}");
                println!("Get another copy. The same bytes fail again.");
            }
        },
        Err(ReadError::Io(error)) => {
            println!("the disk or the path: {:?}", error.kind());
            println!("Look at the path and the rights. Another try can succeed.");
        }
        Err(error) => println!("{error}"),
    }
    ExitCode::FAILURE
}
// </tell-errors-apart>

fn main() -> Result<ExitCode, Box<dyn Error>> {
    let path = std::env::args_os()
        .nth(1)
        .ok_or("give the path of a Capture file")?;
    Ok(print_what_helps(Path::new(&path)))
}
