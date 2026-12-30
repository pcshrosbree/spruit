//! Reads any bytes as what a hub sends on a connection: once as frames, and once as the contents of one frame, so that the fuzzer does
//! not have to find a frame's beginning first.
//!
//! **Crash contract:** no panic, whatever the bytes are, and reading ends. A frame that has not come whole is none yet, however much of
//! it is there. A byte behind a sound command makes it unreadable, but behind a `transfer` it belongs to the message. Nothing is said to
//! be there that the input doesn't have.
//!
//! The dictionary has pieces that a fuzzer hardly ever puts together by itself. From this package's folder, for five minutes:
//!
//! ```sh
//! mkdir -p corpus/fuzz_amqp_frames
//! cargo fuzz run --sanitizer none fuzz_amqp_frames corpus/fuzz_amqp_frames -- -dict=amqp_frames.dict -max_total_time=300
//! ```
//!
//! `fuzz_capture_header` says why there is no sanitizer.
#![no_main]

use libfuzzer_sys::fuzz_target;
use spruit_eventhubs::fuzz_amqp_frames;

/// A sign of life, a `transfer` with one byte of a message, and the ways to log in.
const SOUND: &[u8] = b"\x00\x00\x00\x08\x02\x00\x00\x00\
    \x00\x00\x00\x10\x02\x00\x00\x01\x00\x53\x14\xc0\x02\x01\x43\xff\
    \x00\x00\x00\x1a\x02\x01\x00\x00\x00\x53\x40\xc0\x0d\x01\xe0\x0a\x01\xa3\x07MSSBCBS";

fuzz_target!(
    init: {
        // Otherwise no command could ever be read, and nobody would see that.
        assert_eq!(fuzz_amqp_frames(SOUND), 2);
    },
    |input: &[u8]| {
        let _ = fuzz_amqp_frames(input);
        let size = u32::try_from(input.len() + 8).unwrap();
        for kind in [0, 1] {
            let _ = fuzz_amqp_frames(&[&size.to_be_bytes()[..], &[2, kind, 0, 0], input].concat());
        }
    }
);
