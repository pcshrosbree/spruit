//! What holds for every list of calls, tried on random ones.

use std::collections::BTreeMap;
use std::fmt;

use proptest::prelude::*;

use super::{Event, EventNumbering, SOURCE, now, raise, unless_raised};
use crate::{Added, EnvelopeDetails, SendOutcome};

/// What the program does with one event.
#[derive(Debug, Clone, Copy)]
enum Add {
    Fits,
    NoRoom,
    Refused,
    Panics,
}

/// How a batch, or the call for a closing event, ends.
#[derive(Debug, Clone, Copy)]
enum End {
    Confirmed,
    Error,
    Panics,
    DroppedBefore,
}

#[derive(Debug, Clone)]
enum Call {
    Batch(Vec<(Add, Option<String>)>, End),
    Close(End),
}

fn end() -> impl Strategy<Value = End> {
    prop::sample::select(vec![
        End::Confirmed,
        End::Confirmed,
        End::Error,
        End::Panics,
        End::DroppedBefore,
    ])
}

fn call() -> impl Strategy<Value = Call> {
    let add = prop_oneof![
        8 => Just(Add::Fits),
        1 => Just(Add::NoRoom),
        1 => Just(Add::Refused),
        1 => Just(Add::Panics),
    ];
    let event = (add, prop::option::of("[a-z]{1,5}"));
    prop_oneof![
        4 => (prop::collection::vec(event, 0..5), end()).prop_map(|(adds, end)| Call::Batch(adds, end)),
        1 => end().prop_map(Call::Close),
    ]
}

fn finish(end: End) -> Result<(), String> {
    match end {
        End::Confirmed => Ok(()),
        End::Error => Err("no answer".to_owned()),
        End::Panics | End::DroppedBefore => raise(),
    }
}

/// Plays the calls, and knows of each what it has to give. So it knows which one has to panic.
struct Player {
    numbering: EventNumbering,
    greatest: i64,
    /// The last confirmed number of the open run, or 0 if none is open.
    confirmed: i64,
    is_a_batch_the_last_sent: bool,
    sent: Vec<Event>,
}

impl Player {
    fn new(greatest: i64) -> Self {
        let mut numbering = EventNumbering::new("3");
        numbering.runs.set_greatest(greatest);
        Self {
            numbering,
            greatest,
            confirmed: 0,
            is_a_batch_the_last_sent: false,
            sent: Vec::new(),
        }
    }

    /// Plays a batch, and puts its events to the others if the send function was called.
    fn play_batch(&mut self, adds: &[(Add, Option<String>)], end: End) {
        let mut batch = self.numbering.begin_batch().unwrap();
        let mut events = Vec::new();
        let mut last = self.confirmed;
        for (add, key) in adds {
            let details = EnvelopeDetails {
                event_type: if matches!(add, Add::Refused) { "" } else { "a" },
                source: SOURCE,
                partition_key: key.as_deref(),
                ..EnvelopeDetails::default()
            };
            let added = unless_raised(|| {
                batch.add(&details, [], |written| {
                    let event = Event::new(None, written);
                    assert_eq!(event.key, *key);
                    match add {
                        Add::Fits => events.push(event),
                        Add::NoRoom => return false,
                        Add::Refused => panic!("called for a refused event"),
                        Add::Panics => raise(),
                    }
                    true
                })
            });
            let is_full = last == self.greatest;
            match add {
                Add::Refused => assert!(matches!(added, Some(Err(_)))),
                _ if is_full => assert_eq!(added, Some(Ok(Added::NoRoom))),
                Add::NoRoom => assert_eq!(added, Some(Ok(Added::NoRoom))),
                Add::Fits => {
                    assert_eq!(added, Some(Ok(Added::InBatch)));
                    last += 1;
                }
                Add::Panics => {
                    assert_eq!(added, None, "no panic");
                    return;
                }
            }
        }
        let sending = batch.send(async || {
            self.sent.append(&mut events);
            finish(end)
        });
        if matches!(end, End::DroppedBefore) {
            return;
        }
        let result = unless_raised(|| now(sending));
        if last == self.confirmed {
            assert!(matches!(result, Some(Ok(SendOutcome::NothingSent))));
            return;
        }
        check_end(end, result);
        self.is_a_batch_the_last_sent = true;
        let goes_on = matches!(end, End::Confirmed) && last < self.greatest;
        self.confirmed = if goes_on { last } else { 0 };
    }

    fn play_close(&mut self, end: End) {
        let ending = self.numbering.end_run(async |event| {
            self.sent.push(Event::closing(&event));
            finish(end)
        });
        if matches!(end, End::DroppedBefore) {
            return;
        }
        let result = unless_raised(|| now(ending));
        if !self.is_a_batch_the_last_sent {
            assert!(matches!(result, Some(Ok(SendOutcome::NothingSent))));
            return;
        }
        check_end(end, result);
        self.is_a_batch_the_last_sent = false;
        self.confirmed = 0;
    }
}

/// The program's function was called, and the call has ended as the function did.
fn check_end<E: fmt::Debug>(end: End, result: Option<Result<SendOutcome, E>>) {
    match (end, result) {
        (End::Confirmed, Some(Ok(SendOutcome::Confirmed)))
        | (End::Error, Some(Err(_)))
        | (End::Panics, None) => {}
        (end, result) => panic!("{end:?} gave {result:?}"),
    }
}

proptest! {
    /// Of what went out, each run has the numbers from 1 on, each once and in order, and its events come in one row. The crate's own reader takes
    /// every event with these values. A call panics if the program's function does, and only then. A list of calls brings together the ends of many sends, which no single case does. Up to 40 calls, up
    /// to 4 events in a batch, and runs that are full after 1 to 12 numbers.
    #[test]
    fn each_run_has_each_number_once_and_in_order(
        calls in prop::collection::vec(call(), 0..40),
        greatest in 1_i64..=12,
    ) {
        let mut player = Player::new(greatest);
        for call in &calls {
            match call {
                Call::Batch(adds, end) => player.play_batch(adds, *end),
                Call::Close(end) => player.play_close(*end),
            }
        }
        let sent = player.sent;
        let mut last = BTreeMap::new();
        for event in &sent {
            let name = event.run.to_string();
            let before = last.insert(name, event.number).unwrap_or(0);
            prop_assert_eq!(event.number, before + 1);
            prop_assert!(event.number <= greatest);
            prop_assert_eq!(&event.id, &format!("{}-{:020}", event.run, event.number));
        }
        let changes: Vec<_> = sent.array_windows().filter(|[old, new]| old.run != new.run).collect();
        prop_assert_eq!(changes.len(), last.len().saturating_sub(1));
        // Each run but the first names the one before it: every run that has ended is named (COUNT-8).
        for [old, new] in changes {
            let ended = new.ended.as_ref().unwrap();
            let latest = ended.rsplit(';').next().unwrap();
            prop_assert!(latest.starts_with(&old.run.to_string()));
            prop_assert_eq!(latest.split(',').nth(2).unwrap(), old.number.to_string());
        }
    }
}
