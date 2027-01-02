//! Where a live read goes on that has lost its place. The last event is always 5, at 50 seconds.

use super::join_tests::at;
use crate::event::position::EventPosition;
use crate::partition::known_events::KnownEvent;
use crate::partition::way_back::{InTheFiles, InTheHub, Next, WayBack, way_back};

const SECOND: i64 = 1_000;
const STAYS: WayBack = WayBack::StaysLive { remembers: None };

fn last() -> EventPosition {
    at(5, 50 * SECOND)
}

/// An event that can be used, with its time in milliseconds.
fn next(number: i64, time: i64) -> Next {
    Next {
        number,
        position: Some(at(number, time)),
        is_usable: true,
    }
}

fn without_offset(number: i64, time: i64) -> Next {
    Next {
        is_usable: false,
        ..next(number, time)
    }
}

fn without_time(number: i64) -> Next {
    Next {
        number,
        position: None,
        is_usable: false,
    }
}

fn remembers(number: i64, time: i64) -> WayBack {
    WayBack::StaysLive {
        remembers: Some(KnownEvent::Event(at(number, time))),
    }
}

fn remembers_number(number: i64) -> WayBack {
    WayBack::StaysLive {
        remembers: Some(KnownEvent::Number(number)),
    }
}

fn goes(hub: Option<Next>, files: InTheFiles) -> WayBack {
    let hub = InTheHub {
        next: hub,
        has_given: true,
    };
    way_back(last(), hub, files)
}

fn with_it(hub: Option<Next>, files: Option<Next>) -> WayBack {
    goes(hub, InTheFiles::HaveIt { next: files })
}

fn without_it(hub: Option<Next>, files: Option<Next>) -> WayBack {
    let files = InTheFiles::LackIt {
        next: files,
        is_certain: true,
    };
    goes(hub, files)
}

#[test]
fn the_files_go_on_if_they_have_the_last_event_and_pass_nothing_of_the_hub() {
    let time = 60 * SECOND;
    for hub in [None, Some(next(6, time)), Some(next(8, time))] {
        assert_eq!(
            with_it(hub, Some(next(6, time))),
            WayBack::ToTheFiles,
            "{hub:?}"
        );
    }
    assert_eq!(with_it(Some(next(8, time)), None), WayBack::ToTheFiles);
}

#[test]
fn the_read_stays_live_if_the_files_would_pass_the_hubs_event() {
    let files = 60 * SECOND;
    // The ten seconds still count as one history, and an earlier time always does.
    for hub in [0, files, files + 10 * SECOND] {
        let stays = with_it(Some(next(6, hub)), Some(next(8, files)));
        assert_eq!(stays, remembers(8, files), "{hub}");
    }
}

#[test]
fn an_event_of_the_hub_that_is_much_later_or_cannot_be_used_holds_nothing_back() {
    let files = 60 * SECOND;
    let much_later = files + 10 * SECOND + 1;
    for hub in [
        next(6, much_later),
        without_offset(6, files),
        without_time(6),
    ] {
        assert_eq!(
            with_it(Some(hub), Some(next(8, files))),
            WayBack::ToTheFiles,
            "{hub:?}"
        );
    }
}

/// Whatever the hub has.
#[test]
fn the_files_cannot_go_on_with_an_event_that_cannot_be_used() {
    for hub in [
        None,
        Some(next(6, 60 * SECOND)),
        Some(next(9, 60 * SECOND)),
        Some(without_time(6)),
    ] {
        assert_eq!(with_it(hub, Some(without_time(8))), remembers_number(8));
        assert_eq!(
            with_it(hub, Some(without_offset(8, 7))),
            remembers(8, 7),
            "{hub:?}"
        );
    }
}

#[test]
fn a_read_that_has_just_come_from_the_files_goes_back_only_for_something_new() {
    let hub = InTheHub {
        next: Some(next(8, 60 * SECOND)),
        has_given: false,
    };
    let goes = |next| way_back(last(), hub, InTheFiles::HaveIt { next });
    assert_eq!(goes(None), STAYS);
    assert_eq!(goes(Some(next(6, 60 * SECOND))), WayBack::ToTheFiles);
}

#[test]
fn without_the_last_event_the_earlier_one_of_the_two_comes_next() {
    let time = 60 * SECOND;
    let files = Some(next(7, time));
    assert_eq!(without_it(None, files), WayBack::ToTheFiles);
    assert_eq!(without_it(Some(next(8, time)), files), WayBack::ToTheFiles);
    assert_eq!(
        without_it(Some(without_time(8)), files),
        WayBack::ToTheFiles
    );
    assert_eq!(without_it(Some(next(6, time)), files), remembers(7, time));
    assert_eq!(without_it(Some(next(7, time)), files), STAYS);
    assert_eq!(without_it(Some(next(6, time)), None), STAYS);
}

#[test]
fn an_old_event_of_the_files_does_not_follow() {
    let [oldest, too_old] = [40 * SECOND, 40 * SECOND - 1];
    for hub in [None, Some(next(6, 60 * SECOND)), Some(next(7, 60 * SECOND))] {
        for files in [next(7, too_old), without_offset(7, too_old)] {
            assert_eq!(without_it(hub, Some(files)), STAYS, "{hub:?}");
        }
    }
    assert_eq!(without_it(None, Some(next(7, oldest))), WayBack::ToTheFiles);
}

#[test]
fn the_files_do_not_go_on_where_something_can_be_hidden_or_wrong() {
    let time = 60 * SECOND;
    for hub in [None, Some(next(8, time))] {
        let hidden = InTheFiles::LackIt {
            next: Some(next(7, time)),
            is_certain: false,
        };
        assert_eq!(goes(hub, hidden), remembers(7, time));
        assert_eq!(
            without_it(hub, Some(without_offset(7, time))),
            remembers(7, time)
        );
        assert_eq!(without_it(hub, Some(without_time(7))), remembers_number(7));
    }
}

#[test]
fn two_events_under_one_number_end_the_read() {
    let time = 60 * SECOND;
    let other = time + 1;
    let hub = |next| Some(next);
    assert_eq!(
        without_it(hub(next(7, time)), Some(next(7, other))),
        WayBack::TwoEvents
    );
    assert_eq!(
        without_it(hub(next(7, time)), Some(without_offset(7, other))),
        WayBack::ErrorOfTheFiles
    );
    // The hub's own error ends the read then, or nobody can tell whether they are two.
    for in_hub in [without_offset(7, time), without_time(7)] {
        assert_eq!(without_it(hub(in_hub), Some(next(7, other))), STAYS);
    }
    assert_eq!(without_it(hub(next(7, time)), Some(without_time(7))), STAYS);
}

#[test]
fn a_lower_event_of_the_hub_that_is_much_later_shows_two_histories() {
    let files = 60 * SECOND;
    let limit = files + 10 * SECOND;
    assert_eq!(
        without_it(Some(next(6, limit)), Some(next(7, files))),
        remembers(7, files)
    );
    let hub = Some(next(6, limit + 1));
    assert_eq!(without_it(hub, Some(next(7, files))), WayBack::TwoHistories);
    // A mismatch names all three fields of both.
    assert_eq!(
        without_it(hub, Some(without_offset(7, files))),
        remembers(7, files)
    );
    assert_eq!(
        without_it(Some(without_offset(6, limit + 1)), Some(next(7, files))),
        remembers(7, files)
    );
}

#[test]
fn what_the_files_show_of_another_history_goes_before_the_hub() {
    for hub in [None, Some(next(6, 60 * SECOND))] {
        for is_much_later in [false, true] {
            assert_eq!(
                goes(hub, InTheFiles::HaveAnotherOne { is_much_later }),
                WayBack::AnotherEvent { is_much_later }
            );
        }
        assert_eq!(
            goes(hub, InTheFiles::HaveBegunAgain),
            WayBack::HasBegunAgain
        );
    }
}
