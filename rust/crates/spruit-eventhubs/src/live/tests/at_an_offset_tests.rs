//! A read that starts at or after an offset, up to the event that is meant (ITEM-19, decisions 0055, 0067 and 0119): what counts as that event, how long the
//! hub has for it, and what a break does before and behind it. The shared cases show the rest.

use std::fmt::Write as _;
use std::sync::Arc;
use std::time::Duration;

use tokio::time::{Instant, timeout_at};

use super::live_read_tests::{call, gets};
use super::messages::{message, message_with, time_of, unreadable, without_an_offset};
use super::stand_in::{HandsOver, StandIn};
use super::strategies::{Call, Noting, asking, silence};
use crate::event::position::EventPosition;
use crate::live::hub::{Condition, EndingKind, HubOffset, Place, Step};
use crate::live::hub_tries::HubAccess;
use crate::live::live_read::{HubsWord, LiveRead, LiveReadError, OffsetStart};
use crate::partition::Item;

const ANSWER_TIME: Duration = Duration::from_secs(10);
const SECOND: Duration = Duration::from_secs(1);

const AT: fn(String, Option<i64>) -> OffsetStart = OffsetStart::at;
const AFTER: fn(String, Option<i64>) -> OffsetStart = OffsetStart::after;
const BOTH: [fn(String, Option<i64>) -> OffsetStart; 2] = [AT, AFTER];

struct Stage {
    hub: StandIn,
    read: LiveRead<StandIn>,
    strategy: Arc<Noting>,
    error: Option<LiveReadError>,
}

impl Stage {
    /// The hub holds the events 3 to 6. The offset of each is its number, and so it was with those before.
    fn new(start: OffsetStart) -> Self {
        Self::with(start, None, Duration::from_secs(60))
    }

    fn with(start: OffsetStart, limit: Option<Duration>, silent: Duration) -> Self {
        let hub = StandIn::new(HandsOver::All, 100);
        gets(&hub, 0..=6);
        hub.removes_up_to(2);
        let strategy = Noting::waiting([]);
        let access = HubAccess {
            silence: silence(silent),
            ..asking(Arc::clone(&strategy), limit)
        };
        let read = LiveRead::at_an_offset(hub.clone(), start, 10, ANSWER_TIME, access);
        Self {
            hub,
            read,
            strategy,
            error: None,
        }
    }

    /// What comes while the program waits for so long: the number of each event, each gap item with its two events, and the kind of the error.
    async fn waits(&mut self, time: Duration) -> String {
        let end = Instant::now() + time;
        let mut words = String::new();
        loop {
            let next = match timeout_at(end, self.read.next()).await {
                Ok(next) => Some(next),
                Err(_) => call(&mut self.read),
            };
            match next {
                None | Some(None) => return words,
                Some(Some(Ok(item))) => written(&item, &mut words),
                Some(Some(Err(error))) => {
                    let shown = format!("{error:?}, {error}");
                    assert!(!shown.contains("secret"), "an offset can be any text");
                    words += kind_of(&error);
                    self.error = Some(error);
                }
            }
        }
    }

    async fn now(&mut self) -> String {
        self.waits(Duration::ZERO).await
    }

    fn breaks(&self) {
        self.hub.ends(EndingKind::ConnectionFailed, None);
    }

    fn word(&self) -> HubsWord {
        let Some(LiveReadError::OffsetNotFound(word)) = self.error else {
            panic!("another error");
        };
        word
    }

    fn error(&self) -> String {
        self.error.as_ref().unwrap().to_string()
    }
}

fn written(item: &Item, words: &mut String) {
    let number = |event: Option<EventPosition>| {
        event.map_or_else(|| "-".to_owned(), |event| event.sequence_number.to_string())
    };
    match item {
        Item::Events(events) => {
            for event in events.events() {
                write!(words, "{} ", event.sequence_number()).unwrap();
            }
        }
        Item::Gap(gap) => {
            let (last, next) = (number(gap.last_known), number(gap.next_found));
            write!(words, "{}[{last}..{next}] ", gap.reason.word()).unwrap();
        }
    }
}

fn kind_of(error: &LiveReadError) -> &'static str {
    match error {
        LiveReadError::OffsetNotFound(_) => "not-found",
        LiveReadError::NotReached { .. } => "not-reached",
        LiveReadError::Message(_) => "its-own",
        LiveReadError::StrategyPanicked(_) => "panic",
        LiveReadError::PositionMismatch(_) => "position-mismatch",
        LiveReadError::NotOpened { .. } => "not-opened",
        LiveReadError::PlaceRefused { .. } => "place-refused",
        LiveReadError::NotStarted { .. }
        | LiveReadError::GaveUp { .. }
        | LiveReadError::Ended { .. }
        | LiveReadError::NotAsked { .. }
        | LiveReadError::HasGoneBack(_)
        | LiveReadError::MismatchWithoutOffset(_)
        | LiveReadError::NotTheSame { .. }
        | LiveReadError::AnotherEpoch { .. } => panic!("no test has this: {error}"),
    }
}

fn text(offset: &str) -> String {
    offset.to_owned()
}

fn at_offset(offset: &str) -> Place {
    Place::AtOffset(HubOffset::of(offset).unwrap())
}

/// The reader can't use this annotation, since it has another name.
fn without<const LENGTH: usize>(name: &[u8; LENGTH], mut message: Vec<u8>) -> Vec<u8> {
    let mut names = message.array_windows::<LENGTH>();
    let at = names.position(|other| other == name).unwrap();
    message[at] = b'y';
    message
}

fn without_a_time(message: Vec<u8>) -> Vec<u8> {
    without(b"x-opt-enqueued-time", message)
}

pub(super) fn without_a_number(message: Vec<u8>) -> Vec<u8> {
    without(b"x-opt-sequence-number", message)
}

#[tokio::test(start_paused = true)]
async fn the_hub_is_opened_at_the_offset_and_goes_on_with_the_same_receiver() {
    for (start, expected) in [(AT, "4 5 6 "), (AFTER, "5 6 ")] {
        for number in [None, Some(4)] {
            let mut stage = Stage::new(start(text("4"), number));
            assert_eq!(stage.now().await, expected);
            assert_eq!(stage.hub.places(), [at_offset("4")]);
            assert_eq!((stage.hub.questions(), stage.hub.still_open()), (0, 1));
        }
    }
}

/// An offset is compared as text.
#[tokio::test(start_paused = true)]
async fn only_the_same_text_is_the_offset() {
    for start in BOTH {
        for offset in ["04", "4 ", "4.0"] {
            let mut stage = Stage::new(start(text(offset), None));
            // A filter that means something else can't lead to a wrong event either.
            stage.hub.had_offset(4, offset);
            assert_eq!(stage.now().await, "not-found");
            let word = HubsWord::AnotherEvent {
                with_the_offset: None,
            };
            assert_eq!(stage.word(), word);
            assert_eq!(stage.hub.still_open(), 0);
        }
    }
}

/// These would mean something else in the hub's filter, so nothing goes out.
#[tokio::test(start_paused = true)]
async fn a_text_that_cannot_be_put_to_the_hub_is_not_found_without_a_request() {
    for start in BOTH {
        for offset in ["", "4'", "@latest", "4\n"] {
            let mut stage = Stage::new(start(text(offset), Some(4)));
            assert_eq!(stage.now().await, "not-found", "{offset:?}");
            assert_eq!(stage.word(), HubsWord::NotAsked);
            assert_eq!((stage.hub.openings(), stage.hub.questions()), (0, 0));
            assert_eq!(
                stage.error(),
                "the offset at which the read is to start was not found: the hub was not asked, since no such text can be put to it"
            );
        }
    }
}

/// With another number or another offset, it is another event, also if its time can't be used. If it has no number, if nobody can tell, or if it is the one and
/// lacks its time, its own error ends the read.
#[tokio::test(start_paused = true)]
async fn the_first_event_is_the_one_that_is_meant_or_another_one_or_nobody_can_tell() {
    let other = |with_the_offset| Some(HubsWord::AnotherEvent { with_the_offset });
    let secret = || message_with(4, time_of(4), "secret");
    for (case, first, number, expected) in [
        ("another number", message(4), Some(7), other(Some(4))),
        ("another offset", secret(), None, other(None)),
        ("another offset, its number", secret(), Some(4), other(None)),
        (
            "another offset, no time",
            without_a_time(secret()),
            None,
            other(None),
        ),
        (
            "another offset, no number",
            without_a_number(secret()),
            Some(4),
            None,
        ),
        (
            "another number, no time",
            without_a_time(message(4)),
            Some(7),
            other(Some(4)),
        ),
        (
            "another number, no offset",
            without_an_offset(4),
            Some(7),
            other(None),
        ),
        ("no offset", without_an_offset(4), None, None),
        ("its number, no offset", without_an_offset(4), Some(4), None),
        ("no number", without_a_number(message(4)), None, None),
        (
            "no number, one is asked for",
            without_a_number(message(4)),
            Some(4),
            None,
        ),
        (
            "neither",
            without_a_number(without_an_offset(4)),
            Some(4),
            None,
        ),
        ("no time", without_a_time(message(4)), Some(4), None),
    ] {
        for start in BOTH {
            let mut stage = Stage::new(start(text("4"), number));
            stage.hub.holds_another(4, first.clone());
            let words = stage.now().await;
            if let Some(word) = expected {
                assert_eq!((&*words, stage.word()), ("not-found", word), "{case}");
            } else {
                assert_eq!(words, "its-own", "{case}");
            }
            assert_eq!(stage.hub.still_open(), 0);
        }
    }
}

#[tokio::test(start_paused = true)]
async fn an_event_that_cannot_be_read_is_found_all_the_same() {
    for (start, expected) in [(AT, "event-unreadable[-..-] 5 6 "), (AFTER, "5 6 ")] {
        let mut stage = Stage::new(start(text("4"), Some(4)));
        stage.hub.holds_another(4, unreadable(4));
        assert_eq!(stage.now().await, expected);
    }
}

/// Behind the event that is meant, the read is one from a checkpoint. That event gives the item its bound, also if the program hasn't had it (decision 0055,
/// point 10).
#[tokio::test(start_paused = true)]
async fn what_the_hub_removes_behind_the_event_gives_a_gap_item() {
    for (start, first, item) in [
        (AT, "6 ", "live-position-missing[6..9] "),
        (AFTER, "", "live-position-missing[6..9] "),
    ] {
        let mut stage = Stage::new(start(text("6"), None));
        assert_eq!(stage.now().await, first);
        stage.hub.falls_silent();
        gets(&stage.hub, 7..=9);
        stage.hub.removes_up_to(8);
        stage.hub.goes_on();
        assert_eq!(stage.now().await, format!("{item}9 "));
    }
}

/// The hub is open and has nothing. The time began with the first opening.
#[tokio::test(start_paused = true)]
async fn a_hub_that_gives_nothing_in_time_has_not_the_event() {
    for start in BOTH {
        let mut stage = Stage::with(start(text("4"), None), None, SECOND);
        stage.hub.removes_up_to(6);
        assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, "");
        assert_eq!(stage.waits(SECOND).await, "not-found");
        assert_eq!(stage.word(), HubsWord::Nothing);
        assert_eq!(stage.strategy.heard(), "?0 Abandoned");
        // The silence of a live link is no matter here.
        assert_eq!((stage.hub.openings(), stage.hub.questions()), (1, 0));
        assert_eq!(stage.hub.still_open(), 0);
    }
}

/// Neither a break nor a call that the program gives up begins the time anew.
#[tokio::test(start_paused = true)]
async fn the_time_for_the_look_runs_on() {
    let mut stage = Stage::new(AT(text("4"), None));
    stage.hub.removes_up_to(6);
    for _ in 0..9 {
        assert_eq!(stage.waits(SECOND).await, "");
        stage.breaks();
    }
    assert_eq!(stage.now().await, "");
    assert_eq!(stage.hub.places(), vec![at_offset("4"); 10]);
    assert_eq!(stage.waits(SECOND).await, "not-found");
}

#[tokio::test(start_paused = true)]
async fn an_event_that_is_there_counts_however_late_the_program_looks() {
    let mut stage = Stage::new(AT(text("4"), None));
    stage.hub.removes_up_to(6);
    assert_eq!(stage.now().await, "");
    stage.hub.finds_again(4, message(4));
    tokio::time::advance(ANSWER_TIME * 2).await;
    assert_eq!(stage.now().await, "4 ");
}

/// Then nobody has asked the hub for the offset, so "not found" would be wrong.
#[tokio::test(start_paused = true)]
async fn a_hub_that_cannot_be_reached_in_time_is_the_reason() {
    let mut stage = Stage::new(AT(text("4"), None));
    let fails = (EndingKind::ConnectionFailed, Step::Connecting, None);
    stage.hub.fails_openings(std::iter::repeat_n(fails, 5));
    stage.hub.removes_up_to(6);
    // In the end it is open, and that counts.
    assert_eq!(stage.waits(ANSWER_TIME).await, "not-found");

    let mut stage = Stage::new(AT(text("4"), None));
    stage.hub.removes_up_to(6);
    assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, "");
    stage.hub.answers_no_opening();
    stage.breaks();
    assert_eq!(stage.waits(SECOND).await, "not-reached");
    let begin = "the read could not start at the offset: the hub could not be reached for 10 seconds; the last trouble: ";
    assert!(stage.error().starts_with(begin), "{}", stage.error());
    // It doesn't take the hub for a sound one.
    let heard = stage.strategy.heard();
    assert!(heard.ends_with("Abandoned"), "{heard}");
}

#[tokio::test(start_paused = true)]
async fn an_offset_that_the_hub_refuses_is_not_found() {
    for start in BOTH {
        let mut stage = Stage::new(start(text("4"), None));
        stage.hub.fails_openings([(
            EndingKind::PlaceRefused,
            Step::OpeningTheReceiver,
            Some(Condition::InvalidOffset),
        )]);
        assert_eq!(stage.now().await, "not-found");
        assert_eq!(stage.word(), HubsWord::Refused);
        assert_eq!(stage.strategy.heard(), "?0 Answered");
    }

    // Only the open connection shows how much fits into a request.
    let mut stage = Stage::new(AT(text("4"), None));
    let too_long = (EndingKind::OffsetTooLong, Step::OpeningTheReceiver, None);
    stage.hub.fails_openings([too_long]);
    assert_eq!(stage.now().await, "not-found");
    assert_eq!(stage.word(), HubsWord::NotAsked);
    assert_eq!(stage.strategy.heard(), "?0 Abandoned");

    let mut stage = Stage::new(AT(text("4"), None));
    let refusal = (EndingKind::RightRefused, Step::OpeningTheReceiver, None);
    stage.hub.fails_openings([refusal]);
    assert_eq!(stage.now().await, "not-opened");
}

/// Before the event has come, the look begins again. Behind it, the hub is opened at its number, and has to give the same event.
#[tokio::test(start_paused = true)]
async fn after_a_break_the_event_itself_has_to_come_back() {
    let mut stage = Stage::new(AT(text("4"), None));
    stage
        .hub
        .fails_openings([(EndingKind::ConnectionFailed, Step::Connecting, None)]);
    assert_eq!(stage.now().await, "4 5 6 ");
    assert_eq!(stage.hub.places(), vec![at_offset("4"); 2]);

    for (then, expected) in [
        (message(6), ""),
        (
            message_with(6, 77, "secret"),
            "position-mismatch[6..-] position-mismatch",
        ),
    ] {
        let mut stage = Stage::new(AFTER(text("6"), None));
        assert_eq!(stage.now().await, "");
        stage.hub.holds_another(6, then);
        stage.breaks();
        assert_eq!(stage.now().await, expected);
        assert_eq!(stage.hub.places(), [at_offset("6"), Place::AtNumber(6)]);
    }
}

/// The event that was asked for stays what the read goes by, and not a later one that can't be read either.
#[tokio::test(start_paused = true)]
async fn after_a_break_the_hub_is_opened_at_the_event_also_if_none_could_be_read() {
    let mut stage = Stage::new(AT(text("4"), None));
    for number in 4..=6 {
        stage.hub.holds_another(number, unreadable(number));
    }
    let items = stage.now().await;
    assert_eq!(items.matches("event-unreadable").count(), 3);
    stage.breaks();
    assert_eq!(stage.now().await, "");
    assert_eq!(stage.hub.places(), [at_offset("4"), Place::AtNumber(4)]);
}

/// The read is at the event by then, and no longer looks for the offset. That holds for an event that can't be read, too.
#[tokio::test(start_paused = true)]
async fn a_place_that_is_refused_behind_the_event_is_no_refused_offset() {
    for first in [message(6), unreadable(6)] {
        let mut stage = Stage::new(AFTER(text("6"), None));
        stage.hub.holds_another(6, first);
        assert_eq!(stage.now().await, "");
        let refused = (EndingKind::PlaceRefused, Step::OpeningTheReceiver, None);
        stage.hub.fails_openings([refused]);
        stage.breaks();
        assert_eq!(stage.now().await, "place-refused");
    }
}

#[tokio::test(start_paused = true)]
async fn a_panic_of_the_strategy_ends_the_look() {
    for call in [Call::Wait, Call::Ended] {
        let mut stage = Stage::new(AT(text("4"), None));
        if call == Call::Wait {
            let fails = (EndingKind::ConnectionFailed, Step::Connecting, None);
            stage.hub.fails_openings([fails]);
        }
        stage.strategy.panics_in(call);
        assert_eq!(stage.now().await, "panic");
    }

    // The end of the time is the read's own, so a strategy that panics as it hears of it changes nothing.
    let mut stage = Stage::new(AT(text("4"), None));
    stage.hub.removes_up_to(6);
    stage.strategy.panics_in(Call::Ended);
    assert_eq!(stage.waits(ANSWER_TIME).await, "not-found");

    // A refusal of the offset doesn't hide it.
    let mut stage = Stage::new(AT(text("4"), None));
    let refused = (EndingKind::PlaceRefused, Step::OpeningTheReceiver, None);
    stage.hub.fails_openings([refused]);
    stage.strategy.panics_in(Call::Ended);
    assert_eq!(stage.now().await, "panic");
}
