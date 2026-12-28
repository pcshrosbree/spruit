//! Reads any bytes as a live message: once as they are, and once behind sound annotations of the hub, so that the fuzzer does not
//! have to find those first.
//!
//! **Crash contract:** no panic, whatever the bytes are, and reading ends. A byte that begins no section, put behind a message
//! that gives an event, makes the same event unreadable. What the reader read before makes no difference. A run that is short of
//! memory can panic too.
//!
//! The recorded messages are among the seeds, and the dictionary has pieces that a fuzzer hardly ever puts together by itself. From
//! this package's folder, for five minutes:
//!
//! ```sh
//! mkdir -p corpus/fuzz_live_message
//! cargo fuzz run --sanitizer none fuzz_live_message corpus/fuzz_live_message \
//!     ../../../../testdata/pairs -- -dict=live_message.dict -max_total_time=300
//! ```
//!
//! `fuzz_capture_header` says why there is no sanitizer.
#![no_main]

use libfuzzer_sys::fuzz_target;
use spruit_eventhubs::{FuzzedMessage, fuzz_live_message};

/// The annotations section with the number 7, the offset "1" and the time 0. It is a whole message.
const HUBS: &[u8] = b"\x00\x53\x72\xd1\x00\x00\x00\x53\x00\x00\x00\x06\
    \xa3\x15x-opt-sequence-number\x81\x00\x00\x00\x00\x00\x00\x00\x07\
    \xa3\x0cx-opt-offset\xa1\x011\
    \xa3\x13x-opt-enqueued-time\x83\x00\x00\x00\x00\x00\x00\x00\x00";

fuzz_target!(
    init: {
        // Otherwise nothing behind it could ever become an event, and nobody would see that.
        assert_eq!(fuzz_live_message(HUBS), FuzzedMessage::Event);
    },
    |input: &[u8]| {
        let _ = fuzz_live_message(input);
        // The hub's three can be used, whatever follows.
        assert_ne!(
            fuzz_live_message(&[HUBS, input].concat()),
            FuzzedMessage::Error
        );
    }
);
