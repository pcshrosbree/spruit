//! Keeps the events before the first fault of a damaged file, with Apache's Avro library. The documentation site shows the region below.
//!
//! Usage: `cargo run --bin keep_good_events -- PATH`

#![expect(clippy::print_stdout, reason = "a sample shows its result")]

use std::error::Error;

// <keep-good-events>
use std::fs::File;
use std::io::BufReader;
use std::path::Path;
use std::process::ExitCode;

use apache_avro::Reader;
use apache_avro::types::Value;

/// The value of one field of a record.
fn field<'r>(record: &'r [(String, Value)], name: &str) -> Option<&'r Value> {
    record
        .iter()
        .find(|(key, _)| key == name)
        .map(|(_, value)| value)
}

fn print_good_events(path: &Path) -> Result<ExitCode, Box<dyn Error>> {
    let mut good = Vec::new();
    let mut fault = None;
    for record in Reader::new(BufReader::new(File::open(path)?))? {
        match record {
            Ok(record) => good.push(record),
            Err(error) => {
                fault = Some(error);
                break;
            }
        }
    }

    println!("{} good events", good.len());
    if let Some(error) = fault {
        println!("fault: {error}");
        if let Some(Value::Record(last)) = good.last()
            && let Some(Value::Long(number)) = field(last, "SequenceNumber")
        {
            println!("last good event: {number}");
        }
        return Ok(ExitCode::FAILURE); // Events are missing.
    }
    Ok(ExitCode::SUCCESS)
}
// </keep-good-events>

fn main() -> Result<ExitCode, Box<dyn Error>> {
    let path = std::env::args_os()
        .nth(1)
        .ok_or("give the path of a Capture file")?;
    print_good_events(Path::new(&path))
}
