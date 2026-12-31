//! Plays any row of steps against the rules for a connection to a hub: bytes that come, time that passes, a program that asks for messages, and
//! tokens. The first byte says how far a sound hub has come before, so that the fuzzer doesn't have to find an opening first.
//!
//! **Crash contract:** no panic, and no more messages than were asked for. Once the connection can't go on, nothing goes out but one `close`. At each
//! look, the frames to write come to an end.
//!
//! From this package's folder, for five minutes:
//!
//! ```sh
//! mkdir -p corpus/fuzz_hub_talk
//! cargo fuzz run --sanitizer none fuzz_hub_talk corpus/fuzz_hub_talk -- -dict=amqp_frames.dict -max_total_time=300
//! ```
//!
//! `fuzz_capture_header` says why there is no sanitizer.
#![no_main]

use libfuzzer_sys::fuzz_target;
use spruit_eventhubs::fuzz_hub_talk;

/// A sound opening, a program that asks for two events, and one of them.
const SOUND: &[u8] = b"\x08\x05\x02\x07\x01";

fuzz_target!(
    init: {
        // Otherwise no row could ever get as far as an event, and nobody would see that.
        let played = fuzz_hub_talk(SOUND);
        assert!(played.was_open);
        assert_eq!(played.messages, 1);
    },
    |input: &[u8]| {
        let _ = fuzz_hub_talk(input);
    }
);
