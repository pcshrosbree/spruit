//! Reads any bytes as the header of a Capture file, and compares its schema with the two expected ones.
//!
//! **Crash contract:** no panic, whatever the bytes are. A header that is read ends inside the input, and it is
//! read again, with the same end, from its own bytes alone. One byte fewer is not a header.
//!
//! The seeds are the shared Capture cases. From this package's folder, for five minutes:
//!
//! ```sh
//! mkdir -p corpus/fuzz_capture_header
//! cases=../../../../testdata/capture
//! cargo fuzz run --sanitizer none fuzz_capture_header corpus/fuzz_capture_header \
//!     $cases/valid $cases/malformed $cases/departures $cases/schemas -- -max_total_time=300
//! ```
//!
//! The address sanitizer needs a nightly toolchain. This leaves it out: the crate forbids unsafe code, and
//! the repository's own stable toolchain is then enough.
#![no_main]

use libfuzzer_sys::fuzz_target;
use spruit_eventhubs::fuzz_capture_header;

fuzz_target!(|input: &[u8]| {
    if let Some(end) = fuzz_capture_header(input) {
        let header = input.get(..end).expect("a header ends inside its input");
        assert_eq!(fuzz_capture_header(header), Some(end));
        assert_eq!(fuzz_capture_header(&header[..end - 1]), None);
    }
});
