//! A handler with its test. The documentation site shows the region below.

// <test-your-handler>
// Before you use this in production: https://pcshrosbree.github.io/spruit/samples/test-your-handler.html
use std::collections::BTreeMap;
use std::error::Error;
use std::path::Path;

use serde_json::Value;
use spruit_eventhubs::{EventHubsEvent, LocalCaptureFile};

/// The handler: it keeps the highest temperature of each sensor.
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
