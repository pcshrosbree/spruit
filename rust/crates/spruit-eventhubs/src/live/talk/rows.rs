//! Plays rows of frames against the rules, for the fuzz target. Most faults of a receiver lie in the order of frames, and not in one of them.

use azure_core::credentials::Secret;

use super::*;
use crate::live::hub::{MOST_BYTES_OF_A_MESSAGE, Place};

/// What a sound hub says, step by step, until the receiver is open.
const OPENING: [&[u8]; 8] = [
    // Its header, and the ways to log in.
    b"AMQP\x03\x01\x00\x00\x00\x00\x00)\x02\x01\x00\x00\x00S@\xd0\x00\x00\x00\x19\x00\x00\x00\x01\xe0\x13\x02\xa3\
        \x08EXTERNAL\x07MSSBCBS",
    // The login is good.
    b"\x00\x00\x00\x16\x02\x01\x00\x00\x00SD\xd0\x00\x00\x00\x06\x00\x00\x00\x01P\x00",
    // The second header, and its `open`.
    b"AMQP\x00\x01\x00\x00\x00\x00\x002\x02\x00\x00\x00\x00S\x10\xd0\x00\x00\x00\x22\x00\x00\x00\x05\xa1\x0emade-up-\
        secret@p\x00\x01\x00\x00`\x00\x01p\x00\x01\xd4\xc0",
    // The session of the tokens.
    b"\x00\x00\x00+\x02\x00\x00\x01\x00S\x11\xd0\x00\x00\x00\x1b\x00\x00\x00\x05`\x00\x00p\xff\xff\xff\xffp\x00\x00\
        \x00dp\x00\x00\x13\x88p\x00\x00\x00\xff",
    // Its two links, with credit for tokens.
    b"\x00\x00\x00>\x02\x00\x00\x01\x00S\x12\xd0\x00\x00\x00.\x00\x00\x00\x0a\xa1\x0ac-tokens-0p\x00\x00\x00\x01A@@@\
        \x00S)\xd0\x00\x00\x00\x0a\x00\x00\x00\x01\xa1\x04$cbs@@@\x00\x00\x00C\x02\x00\x00\x01\x00S\x12\xd0\x00\x00\
        \x003\x00\x00\x00\x0a\xa1\x0bc-answers-0p\x00\x00\x00\x00B@@\x00S(\xd0\x00\x00\x00\x0a\x00\x00\x00\x01\xa1\x04\
        $cbs@@@p\xff\xff\xff\xff\x00\x00\x00:\x02\x00\x00\x01\x00S\x13\xd0\x00\x00\x00*\x00\x00\x00\x0ap\x00\x00\x00\
        \x00p\x00\x00\x00dp\x00\x00\x00\x00p\x00\x00\x13\x88p\x00\x00\x00\x01p\x00\x00\x00\x00p\x00\x00\x00\x0a@BB",
    // It takes the first token.
    b"\x00\x00\x00~\x02\x00\x00\x01\x00S\x14\xd0\x00\x00\x00\x18\x00\x00\x00\x06p\x00\x00\x00\x00p\x00\x00\x00\x09\
        \xa0\x01\x01p\x00\x00\x00\x00AB\x00Ss\xd0\x00\x00\x00\x12\x00\x00\x00\x06@@@@@\xa1\x07token-1\x00St\xc17\x04\
        \xa1\x12status-description\xa1\x0emade-up-secret\xa1\x0bstatus-codeq\x00\x00\x00\xc8",
    // The session of the events.
    b"\x00\x00\x00+\x02\x00\x00\x00\x00S\x11\xd0\x00\x00\x00\x1b\x00\x00\x00\x05`\x00\x01p\xff\xff\xff\xffp\x00\x00\
        \x00dp\x00\x00\x00dp\x00\x00\x00\x07",
    // The receiver.
    b"\x00\x00\x00\xda\x02\x00\x00\x00\x00S\x12\xd0\x00\x00\x00\xca\x00\x00\x00\x0a\xa1\x08c-eventsp\x00\x00\x00\x01\
        BP\x00@\x00S(\xd0\x00\x00\x00\xa3\x00\x00\x00\x08\xa1(hub/ConsumerGroups/$Default/Partitions/0@@@@@@\xc1m\x02\
        \xa3!apache.org:selector-filter:string\x00\xa3!apache.org:selector-filter:string\xa1#amqp.annotation.x-opt-off\
        set > '-1'@@@p\xff\xff\xff\xff",
];
/// An event with one byte.
const EVENT: &[u8] = b"\x00\x00\x00,\x02\x00\x00\x00\x00S\x14\xd0\x00\x00\x00\x1b\x00\x00\x00\x06p\x00\x00\x00\x01p\x00\x00\x00\x05\
        \xa0\x04\x00\x00\x00\x05p\x00\x00\x00\x00BBa";
const TOKEN: &str = "made-up-token";
/// So many frames of ours can be due at one look, and by far not more.
const MOST_AT_ONCE: usize = 16;

/// What a row came to.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct PlayedRow {
    /// The receiver was open.
    pub was_open: bool,
    /// So many messages came out.
    pub messages: u64,
}

struct Row {
    talk: Talk,
    now: Instant,
    /// What has come and wasn't used.
    rest: Vec<u8>,
    goal: u64,
    played: PlayedRow,
}

/// The first byte says how many steps a sound hub takes first. Then each step has a byte that says what happens, and one that says how much of it.
pub(in crate::live) fn check_row(input: &[u8]) -> PlayedRow {
    let names = Names {
        container: "c".to_owned(),
        host: "namespace.example".to_owned(),
        audience: "amqp://namespace.example/hub".to_owned(),
    };
    let wanted = Wanted {
        address: "hub/ConsumerGroups/$Default/Partitions/0".to_owned(),
        place: Place::Beginning,
    };
    let now = Instant::now();
    let mut row = Row {
        talk: Talk::new(names, wanted, token(), now),
        now,
        rest: Vec::new(),
        goal: 0,
        played: PlayedRow {
            was_open: false,
            messages: 0,
        },
    };
    let (first, mut input) = input.split_first().unwrap_or((&0, &[]));
    let mut sound = OPENING.iter();
    for bytes in sound.by_ref().take(usize::from(*first)) {
        if !row.says_all() || !row.hears(bytes) {
            return row.ends(input);
        }
    }
    while let [what, much, rest @ ..] = input {
        input = rest;
        let goes_on = match what % 8 {
            0..=3 => {
                let (bytes, others) = input.split_at(input.len().min(usize::from(*much)));
                input = others;
                row.hears(bytes)
            }
            4 => {
                row.now += Duration::from_secs((*much).into());
                row.talk.looks(row.now).is_ok()
            }
            5 => {
                row.goal += u64::from(much % 4);
                row.talk.wants(row.goal);
                true
            }
            6 if much % 2 == 0 => {
                row.talk.takes_a_token(token());
                true
            }
            6 => {
                row.talk.gives_the_token_up();
                true
            }
            _ => row.hears(sound.next().unwrap_or(&EVENT)),
        };
        if !goes_on || (much % 3 != 0 && !row.says_all()) {
            return row.ends(input);
        }
    }
    row.played
}

fn token() -> HubToken {
    HubToken {
        token: Secret::new(TOKEN),
        runs_out: Duration::from_secs(1_800_000_000),
    }
}

impl Row {
    /// Whether the connection goes on.
    fn hears(&mut self, bytes: &[u8]) -> bool {
        self.rest.extend_from_slice(bytes);
        let heard = self.talk.hears(&self.rest, self.now);
        while let Some(message) = self.talk.takes_a_message() {
            assert!(message.bytes().len() <= MOST_BYTES_OF_A_MESSAGE);
            self.played.messages += 1;
        }
        assert!(self.played.messages <= self.goal, "more than was asked for");
        self.played.was_open |= self.talk.is_open();
        let _ = self.talk.token_outcome();
        let Ok(used) = heard else {
            return false;
        };
        self.rest.drain(..used);
        assert!(self.rest.len() < LARGEST_FRAME, "a whole frame is left");
        true
    }

    /// All that is due goes out. Whether the connection goes on.
    fn says_all(&mut self) -> bool {
        for _ in 0..MOST_AT_ONCE {
            match self.talk.next_frame(self.now) {
                Ok(Some(frame)) => assert!(frame.bytes().len() <= LARGEST_FRAME),
                Ok(None) => return true,
                Err(_) => return false,
            }
        }
        panic!("there is always one more frame");
    }

    /// The connection can't go on. Then nothing goes out but one `close`, whatever still comes.
    fn ends(mut self, input: &[u8]) -> PlayedRow {
        self.talk.takes_a_token(token());
        assert!(matches!(self.talk.next_frame(self.now), Ok(None)));
        let _ = self.talk.close();
        assert!(self.talk.close().is_none());
        let _ = self.talk.hears(input, self.now);
        assert!(matches!(self.talk.next_frame(self.now), Ok(None)));
        assert!(self.talk.takes_a_message().is_none());
        assert!(!format!("{:?}", self.talk).contains(TOKEN));
        self.played
    }
}
