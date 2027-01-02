//! The rules on time behind the files, held against a slower telling of them. That one keeps nothing but what has happened, and works out everything from it anew
//! each time. How long nothing is due it finds by trying one second after the other.

use std::time::Duration;

use proptest::collection::vec;
use proptest::prelude::*;
use tokio::time::Instant;

use crate::partition::behind_the_files::{Ahead, BehindTheFiles, Checked, Due, Reason, WaitTimes};

/// What went on for a while.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum What {
    /// The program waits, and nothing is under way.
    Waits,
    /// It does something else.
    IsAway,
    /// A listing, with all the files that were new in it. If they brought events, this is how the hub stands to the last one.
    Lists(Option<Ahead>),
    Checks(Checked),
}

#[derive(Debug, Clone, Copy)]
struct Row {
    what: What,
    seconds: u64,
}

/// All that has happened since the files ran out.
#[derive(Debug, Clone)]
struct History {
    listing_interval: u64,
    check_interval: u64,
    silence: u64,
    is_ahead: bool,
    rows: Vec<Row>,
}

impl History {
    /// Why the silence counted before the row at this place.
    fn reason(&self, place: usize) -> Option<Reason> {
        let Some(before) = place.checked_sub(1) else {
            return self.is_ahead.then_some(Reason::HubIsAhead);
        };
        let earlier = self.reason(before);
        match self.rows[before].what {
            What::Checks(Checked::FoundALaterEvent | Checked::NamedALaterEvent) => {
                Some(Reason::HubIsAhead)
            }
            What::Checks(Checked::NothingLater) => None,
            What::Checks(Checked::OutOfReach) => earlier.or(Some(Reason::HubIsAway)),
            // The files have reached all that the hub is known to have.
            What::Lists(Some(Ahead::No)) if earlier == Some(Reason::HubIsAhead) => None,
            What::Lists(_) | What::Waits | What::IsAway => earlier,
        }
    }

    /// The place of the first row of this silence: behind the last events, and behind the last change of the reason.
    fn silence_begins(&self) -> usize {
        let places = 0..self.rows.len();
        let last = places.rev().find(|place| {
            matches!(self.rows[*place].what, What::Lists(Some(_)))
                || self.reason(*place) != self.reason(place + 1)
        });
        last.map_or(0, |place| place + 1)
    }

    /// Whether the silence was over before the row at this place.
    fn is_over(&self, place: usize) -> bool {
        let rows = self.rows[..place].iter().skip(self.silence_begins());
        let waits = rows.filter(|row| row.what == What::Waits);
        waits.map(|row| row.seconds).sum::<u64>() >= self.silence
    }

    /// So many seconds have gone by since the end of this row.
    fn since(&self, place: usize) -> u64 {
        self.rows[place + 1..].iter().map(|row| row.seconds).sum()
    }

    fn last(&self, is_it: impl Fn(What) -> bool) -> Option<usize> {
        self.rows.iter().rposition(|row| is_it(row.what))
    }

    /// The files are listed at once behind new events, and otherwise after the interval. Behind a check, the shorter one of the two intervals has to go by as well.
    fn a_listing_is_due(&self) -> bool {
        let last = self.last(|what| matches!(what, What::Lists(_)));
        let checked = self.last(|what| matches!(what, What::Checks(_)));
        let checked = checked.filter(|checked| last.is_some_and(|last| last < *checked));
        let shorter = self.listing_interval.min(self.check_interval);
        last.is_none_or(|last| {
            self.rows[last].what != What::Lists(None)
                || self.since(last) >= self.listing_interval
                    && checked.is_none_or(|checked| self.since(checked) >= shorter)
        })
    }

    /// Once the hub has given an event in place of the last one, in a check or at a switch, no check comes until the files have reached that event. Then one comes at once.
    fn a_check_is_due(&self) -> bool {
        let given = self.last(|what| {
            matches!(
                what,
                What::Checks(Checked::FoundALaterEvent) | What::Lists(Some(Ahead::HasLostTheLast))
            )
        });
        let checked = self.last(|what| matches!(what, What::Checks(_)));
        if let Some(given) = given {
            let reached = self.rows[given + 1..]
                .iter()
                .position(|row| matches!(row.what, What::Lists(Some(_))));
            let Some(reached) = reached.map(|place| given + 1 + place) else {
                return false;
            };
            if checked.is_none_or(|checked| checked < reached) {
                return true;
            }
        }
        checked.is_none_or(|checked| self.since(checked) >= self.check_interval)
    }

    /// `None` if nothing is due.
    fn is_due_now(&self) -> Option<Due> {
        let end = self.rows.len();
        if let Some(reason) = self.reason(end)
            && self.is_over(end)
        {
            let mut places = self.silence_begins()..end;
            let has_looked = places
                .any(|place| self.rows[place].what == What::Lists(None) && self.is_over(place));
            return Some(if has_looked {
                Due::Stalled(reason)
            } else {
                Due::Listing
            });
        }
        if self.a_listing_is_due() {
            Some(Due::Listing)
        } else if self.a_check_is_due() {
            Some(Due::Check)
        } else {
            None
        }
    }

    fn due(&self) -> Due {
        if let Some(due) = self.is_due_now() {
            return due;
        }
        let mut later = self.clone();
        let mut seconds = 0;
        while later.is_due_now().is_none() {
            later.rows.push(Row {
                what: What::Waits,
                seconds: 1,
            });
            seconds += 1;
        }
        Due::Nothing(Duration::from_secs(seconds))
    }
}

/// What chance decides about one step. What kind of step it is follows from what is due.
#[derive(Debug, Clone, Copy)]
struct Chance {
    seconds: u64,
    /// The program goes away, or a listing brings events.
    is_the_rare_one: bool,
    checked: Checked,
    ahead: Ahead,
}

fn chance() -> impl Strategy<Value = Chance> {
    let checked = prop_oneof![
        1 => Just(Checked::FoundALaterEvent),
        1 => Just(Checked::NamedALaterEvent),
        1 => Just(Checked::NothingLater),
        3 => Just(Checked::OutOfReach),
    ];
    let ahead = prop_oneof![
        Just(Ahead::No),
        Just(Ahead::Known),
        Just(Ahead::HasLostTheLast),
    ];
    (0..12_u64, prop::bool::weighted(0.15), checked, ahead).prop_map(
        |(seconds, is_the_rare_one, checked, ahead)| Chance {
            seconds,
            is_the_rare_one,
            checked,
            ahead,
        },
    )
}

/// If the hub isn't known to be ahead, new events don't change that.
fn ahead_of_new_events(history: &History, wanted: Ahead) -> Ahead {
    match history.reason(history.rows.len()) {
        Some(Reason::HubIsAhead) => wanted,
        Some(Reason::HubIsAway) | None => Ahead::No,
    }
}

proptest! {
    #![proptest_config(ProptestConfig::with_cases(4_000))]
    /// However long a listing and a check take: the files are listed again and again, and the silence ends if the hub is ahead.
    #[test]
    fn slow_requests_hold_up_neither_the_listings_nor_the_silence(
        listing_interval in 1..30_u64,
        check_interval in 1..30_u64,
        silence in 1..30_u64,
        listing_takes in 0..60_u64,
        check_takes in 0..60_u64,
        is_ahead in any::<bool>(),
    ) {
        let most_checks = listing_interval / check_interval + 1;
        let [listing_interval, check_interval, silence] = [listing_interval, check_interval, silence].map(Duration::from_secs);
        let mut rules = BehindTheFiles::new(WaitTimes { listing_interval, check_interval, silence }, Ahead::No);
        let mut now = Instant::now();
        let mut checks = 0;
        let mut has_stalled = false;
        for _ in 0..500 {
            match rules.due(now) {
                Due::Listing => {
                    rules.listing_begins();
                    now += Duration::from_secs(listing_takes);
                    rules.nothing_came(now);
                    checks = 0;
                }
                Due::Check => {
                    now += Duration::from_secs(check_takes);
                    let named = if is_ahead { Checked::NamedALaterEvent } else { Checked::NothingLater };
                    rules.check_ended(now, named);
                    checks += 1;
                    prop_assert!(checks <= most_checks, "{checks} checks without a listing");
                }
                Due::Nothing(time) => {
                    now += time;
                    rules.has_waited(time);
                }
                Due::Stalled(reason) => {
                    prop_assert_eq!(reason, Reason::HubIsAhead);
                    has_stalled = true;
                    break;
                }
            }
        }
        prop_assert_eq!(has_stalled, is_ahead);
    }

    #[test]
    fn a_slower_telling_says_the_same(
        listing_interval in 1..9_u64,
        check_interval in 1..20_u64,
        silence in 1..30_u64,
        is_ahead in any::<bool>(),
        chances in vec(chance(), 1..60),
    ) {
        let mut history = History { listing_interval, check_interval, silence, is_ahead, rows: Vec::new() };
        let [listing_interval, check_interval, silence] = [listing_interval, check_interval, silence].map(Duration::from_secs);
        let mut rules = BehindTheFiles::new(WaitTimes { listing_interval, check_interval, silence }, if is_ahead { Ahead::Known } else { Ahead::No });
        let mut now = Instant::now();
        for chance in chances {
            let due = rules.due(now);
            prop_assert_eq!(due, history.due(), "{:?}", history);
            let takes = Duration::from_secs(chance.seconds);
            let mut seconds = chance.seconds;
            let what = match due {
                Due::Listing => {
                    rules.listing_begins();
                    now += takes;
                    if chance.is_the_rare_one {
                        let ahead = ahead_of_new_events(&history, chance.ahead);
                        rules.events_came(ahead);
                        What::Lists(Some(ahead))
                    } else {
                        rules.nothing_came(now);
                        What::Lists(None)
                    }
                }
                Due::Stalled(Reason::HubIsAhead) => return Ok(()),
                // The hub is asked because the read needs it. If it stays away, that is no check, and the files are listed meanwhile.
                Due::Stalled(Reason::HubIsAway) if chance.checked == Checked::OutOfReach => {
                    now += takes;
                    history.rows.push(Row { what: What::IsAway, seconds });
                    seconds = 0;
                    rules.listing_begins();
                    rules.nothing_came(now);
                    What::Lists(None)
                }
                Due::Check | Due::Stalled(Reason::HubIsAway) => {
                    now += takes;
                    rules.check_ended(now, chance.checked);
                    What::Checks(chance.checked)
                }
                Due::Nothing(_) if chance.is_the_rare_one => {
                    now += takes;
                    What::IsAway
                }
                Due::Nothing(left) => {
                    seconds = seconds.min(left.as_secs());
                    let waited = Duration::from_secs(seconds);
                    now += waited;
                    rules.has_waited(waited);
                    What::Waits
                }
            };
            history.rows.push(Row { what, seconds });
        }
    }
}
