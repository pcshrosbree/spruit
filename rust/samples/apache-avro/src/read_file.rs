//! Reads one Capture file with Apache's Avro library. The documentation site shows the region below.
//!
//! Usage: `cargo run --bin read_file -- PATH`

#![expect(clippy::print_stdout, reason = "a sample shows its result")]

use std::error::Error;

// <print-events>
use std::fs::File;
use std::io::BufReader;
use std::path::Path;

use apache_avro::Reader;
use apache_avro::types::Value;

/// The value of one field of a record.
fn field<'r>(record: &'r [(String, Value)], name: &str) -> Option<&'r Value> {
    record
        .iter()
        .find(|(key, _)| key == name)
        .map(|(_, value)| value)
}

/// The value inside a union.
fn plain(value: &Value) -> &Value {
    if let Value::Union(_, inner) = value {
        inner
    } else {
        value
    }
}

fn print_events(path: &Path) -> Result<(), Box<dyn Error>> {
    for record in Reader::new(BufReader::new(File::open(path)?))? {
        let Value::Record(record) = record? else {
            return Err("not a record".into());
        };
        let Some(Value::Long(number)) = field(&record, "SequenceNumber") else {
            return Err("no sequence number".into());
        };
        // The time with its milliseconds is among the system properties. EnqueuedTimeUtc is a text, here with whole seconds.
        let Some(Value::Map(system)) = field(&record, "SystemProperties") else {
            return Err("no system properties".into());
        };
        let Some(Value::Long(enqueued)) = system.get("x-opt-enqueued-time").map(plain) else {
            return Err("no enqueued time".into());
        };
        println!("{number} {enqueued} ms after 1970");
    }
    Ok(())
}
// </print-events>

fn main() -> Result<(), Box<dyn Error>> {
    let path = std::env::args_os()
        .nth(1)
        .ok_or("give the path of a Capture file")?;
    print_events(Path::new(&path))?;
    Ok(())
}
