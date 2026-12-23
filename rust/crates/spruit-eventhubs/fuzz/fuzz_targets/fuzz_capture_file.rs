//! Reads any bytes as a whole Capture file, once with each of the two schemas.
//!
//! **Crash contract:** no panic, whatever the bytes are, and reading ends. A fault comes again, with the same number
//! of events before it, when the reader is asked again. The two schemas differ only in what a property may be, and
//! what the documented one allows, the observed one allows too: so it never gives fewer events.
//!
//! The seeds are the shared Capture cases. From this package's folder, for five minutes:
//!
//! ```sh
//! mkdir -p corpus/fuzz_capture_file
//! cases=../../../../testdata/capture
//! cargo fuzz run --sanitizer none fuzz_capture_file corpus/fuzz_capture_file \
//!     $cases/valid $cases/malformed $cases/departures -- -max_total_time=300
//! ```
//!
//! The header has a target of its own, `fuzz_capture_header`, which says why there is no sanitizer.
#![no_main]

use libfuzzer_sys::fuzz_target;
use spruit_eventhubs::fuzz_capture_file;

fuzz_target!(|input: &[u8]| {
    let [documented, observed] = fuzz_capture_file(input);
    assert!(documented <= observed);
});
