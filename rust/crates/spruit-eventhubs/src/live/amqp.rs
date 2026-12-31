//! The frames and commands of AMQP 1.0, as far as a receiver of one partition needs them: reading what a hub sends, and writing what we
//! send. The names and numbers are those of the standard, parts 2, 3 and 5.
//!
//! Nothing here knows of a connection or of time, and nothing says what follows from a command. What comes in is untrusted: every length
//! is held against its bound and against the bytes that are there before anything is done with it, and what goes deeper than a command
//! needs is passed over by its length. Reading takes no memory at all.

pub(crate) mod fields;
pub(crate) mod frame;
pub(crate) mod read;
pub(crate) mod write;

/// The numbers by which a command, or a value inside one, says what it is.
mod code {
    pub(super) const OPEN: u64 = 0x10;
    pub(super) const BEGIN: u64 = 0x11;
    pub(super) const ATTACH: u64 = 0x12;
    pub(super) const FLOW: u64 = 0x13;
    pub(super) const TRANSFER: u64 = 0x14;
    pub(super) const DISPOSITION: u64 = 0x15;
    pub(super) const DETACH: u64 = 0x16;
    pub(super) const END: u64 = 0x17;
    pub(super) const CLOSE: u64 = 0x18;
    pub(super) const ERROR: u64 = 0x1d;
    pub(super) const ACCEPTED: u64 = 0x24;
    pub(super) const SOURCE: u64 = 0x28;
    pub(super) const TARGET: u64 = 0x29;
    pub(super) const SASL_MECHANISMS: u64 = 0x40;
    pub(super) const SASL_INIT: u64 = 0x41;
    pub(super) const SASL_OUTCOME: u64 = 0x44;
    pub(super) const PROPERTIES: u64 = 0x73;
    pub(super) const APPLICATION_PROPERTIES: u64 = 0x74;
    pub(super) const VALUE: u64 = 0x77;
    /// A filter by an expression. The number is Apache's.
    pub(super) const SELECTOR: u64 = 0x0000_468c_0000_0004;
}

/// The name of the filter by an expression, in the map of filters and as its descriptor.
const SELECTOR_NAME: &str = "apache.org:selector-filter:string";

/// The names that can stand in place of the numbers.
const NAMES: [(&str, u64); 15] = [
    ("amqp:open:list", code::OPEN),
    ("amqp:begin:list", code::BEGIN),
    ("amqp:attach:list", code::ATTACH),
    ("amqp:flow:list", code::FLOW),
    ("amqp:transfer:list", code::TRANSFER),
    ("amqp:disposition:list", code::DISPOSITION),
    ("amqp:detach:list", code::DETACH),
    ("amqp:end:list", code::END),
    ("amqp:close:list", code::CLOSE),
    ("amqp:error:list", code::ERROR),
    ("amqp:source:list", code::SOURCE),
    ("amqp:target:list", code::TARGET),
    ("amqp:sasl-mechanisms:list", code::SASL_MECHANISMS),
    ("amqp:sasl-outcome:list", code::SASL_OUTCOME),
    (SELECTOR_NAME, code::SELECTOR),
];

/// Reads `input` as the frames that a hub sends one after another, for the fuzz target. Returns how many commands there were.
#[cfg(fuzzing)]
pub(super) fn check_frames(input: &[u8]) -> usize {
    use frame::{FrameKind, first_frame};
    use read::{Command, Login};

    /// So few that the fuzzer comes to larger ones.
    const MOST: usize = 4_096;

    let mut rest = input;
    let mut commands = 0;
    while let Ok(Some((frame, size))) = first_frame(rest, MOST) {
        assert!((frame::HEADER_LENGTH..=MOST).contains(&size));
        for length in [0, size / 2, size - 1] {
            assert!(matches!(first_frame(&rest[..length], MOST), Ok(None)));
        }
        let longer = [frame.contents, b"\x40"].concat();
        let is_read = match frame.kind {
            FrameKind::Sasl => {
                let login = Login::read(frame.contents);
                assert!(login.is_err() || Login::read(&longer).is_err());
                login.is_ok()
            }
            FrameKind::Amqp => match Command::read(frame.contents) {
                Ok(Command::Transfer(transfer)) => {
                    assert!(frame.contents.ends_with(transfer.payload));
                    let Ok(Command::Transfer(again)) = Command::read(&longer) else {
                        panic!("a byte of the message spoils its transfer");
                    };
                    assert_eq!(again.payload.len(), transfer.payload.len() + 1);
                    true
                }
                Ok(_) => {
                    assert!(Command::read(&longer).is_err());
                    true
                }
                Err(_) => false,
            },
        };
        commands += usize::from(is_read);
        rest = &rest[size..];
    }
    commands
}
