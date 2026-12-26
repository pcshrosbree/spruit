//! Reads the properties of events with Apache's Avro library. The documentation site shows the region below.
//!
//! Usage: `cargo run --bin read_properties -- PATH`

#![expect(clippy::print_stdout, reason = "a sample shows its result")]
#![expect(
    clippy::wildcard_enum_match_arm,
    reason = "the library has many more kinds of value than a Capture file"
)]

use std::error::Error;

// <properties>
use std::collections::BTreeMap;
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

fn print_properties(path: &Path) -> Result<(), Box<dyn Error>> {
    for record in Reader::new(BufReader::new(File::open(path)?))? {
        let Value::Record(record) = record? else {
            return Err("not a record".into());
        };
        let (Some(Value::Long(number)), Some(Value::Map(system)), Some(Value::Map(properties))) = (
            field(&record, "SequenceNumber"),
            field(&record, "SystemProperties"),
            field(&record, "Properties"),
        ) else {
            return Err("not an event of a Capture file".into());
        };

        // Fields of the message are among the system properties, by the names that AMQP gives them.
        let text = |name: &str| {
            if let Some(Value::String(text)) = system.get(name).map(plain) {
                text.as_str()
            } else {
                "-"
            }
        };
        println!(
            "{number} id: {}, content type: {}",
            text("message-id"),
            text("content-type")
        );

        // The library gives a map without an order, so this sorts by key.
        for (key, value) in BTreeMap::from_iter(properties) {
            match plain(value) {
                Value::Long(number) => println!("  {key} (Long): {number}"),
                Value::Double(number) => println!("  {key} (Double): {number}"),
                Value::String(text) => println!("  {key} (String): {text}"),
                Value::Bytes(bytes) => println!("  {key} (Bytes): {} bytes", bytes.len()),
                Value::Null => println!("  {key} (Null): null"),
                other => println!("  {key}: {other:?}"),
            }
        }

        if let Some(Value::Double(charge)) = properties.get("battery").map(plain) {
            println!("  the battery is {:.0} % full", charge * 100.0);
        }
    }
    Ok(())
}
// </properties>

fn main() -> Result<(), Box<dyn Error>> {
    let path = std::env::args_os()
        .nth(1)
        .ok_or("give the path of a Capture file")?;
    print_properties(Path::new(&path))?;
    Ok(())
}
