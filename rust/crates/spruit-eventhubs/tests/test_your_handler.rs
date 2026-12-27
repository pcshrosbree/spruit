//! A handler with its test. The documentation site shows the region below.

// <test-your-handler>
// Before you use this in production: https://pcshrosbree.github.io/spruit/samples/test-your-handler.html
use std::collections::BTreeMap;
use std::error::Error;
use std::path::Path;

use serde_json::Value;
use spruit_eventhubs::{EventHubsEvent, LocalCaptureFile};

/// The handler: it keeps the highest temperature of each sensor.
/// The map has one entry for each name, and the sender chooses the names.
fn keep_highest(
    highest: &mut BTreeMap<String, f64>,
    event: &EventHubsEvent,
) -> Result<(), Box<dyn Error>> {
    // A heartbeat has an empty body, or none.
    let bytes = event.body().unwrap_or_default();
    if bytes.is_empty() {
        return Ok(());
    }
    let body: Value = serde_json::from_slice(bytes)?;
    let sensor = body["sensor"].as_str().ok_or("no sensor")?;
    let celsius = body["celsius"].as_f64().ok_or("no temperature")?;
    highest
        .entry(sensor.to_owned())
        .and_modify(|known| *known = known.max(celsius))
        .or_insert(celsius);
    Ok(())
}

#[test]
fn the_highest_temperature_of_each_sensor_is_kept() -> Result<(), Box<dyn Error>> {
    let path =
        Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/samples/readings.avro");
    let mut highest = BTreeMap::new();

    for block in LocalCaptureFile::open(&path)?.blocks() {
        for event in block?.events() {
            keep_highest(&mut highest, &event)?;
        }
    }

    let expected = BTreeMap::from([("north".to_owned(), 22.0), ("south".to_owned(), 19.25)]);
    assert_eq!(highest, expected);
    Ok(())
}
// </test-your-handler>

/// What the page says of the handler, and does not show: here the JSON library refuses such a number.
#[test]
fn a_temperature_that_is_not_finite_is_refused() -> Result<(), Box<dyn Error>> {
    let path =
        Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/samples/readings.avro");
    let mut file = std::fs::read(path)?;
    // The file holds the bodies as they are, so a value of the same length can take the place of another.
    let at = file
        .array_windows()
        .position(|bytes| bytes == b": 21.5")
        .ok_or("no such temperature")?;
    for (place, new) in file.iter_mut().skip(at).zip(b":1e400") {
        *place = *new;
    }
    let mut highest = BTreeMap::new();
    let block = spruit_eventhubs::CaptureFile::open(&file)?
        .blocks()
        .next()
        .ok_or("no block")??;
    let event = block.events().next().ok_or("no event")?;

    let refused = keep_highest(&mut highest, &event);

    assert!(refused.is_err_and(|error| error.to_string().contains("out of range")));
    assert!(highest.is_empty());
    Ok(())
}
