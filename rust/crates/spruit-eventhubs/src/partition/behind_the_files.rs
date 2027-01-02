//! The rules on time for a read of files and hub that has come to the end of its files: when it lists them again, when it looks for its place in the hub, and
//! when Capture counts as stalled (ITEM-12, ITEM-18, decisions 0054, 0067 and 0110).
//!
//! They are told what has happened and when, and say what is due. They ask nobody and have no clock.

use std::time::Duration;

use tokio::time::Instant;

/// How long the read waits. None of them is zero: that would be "at once" (decision 0067, point 4). The program can't set them yet, and their defaults are open.
#[derive(Debug, Clone, Copy)]
pub(crate) struct WaitTimes {
    /// From the end of a listing that brought nothing to the next one.
    pub(crate) listing_interval: Duration,
    /// From the end of a check that brought nothing to the next one. If a question follows the check, from the end of that (decision 0192, point 6).
    pub(crate) check_interval: Duration,
    /// The silence time of the files.
    pub(crate) silence: Duration,
}

/// What is due.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Due {
    /// The files are to be listed.
    Listing,
    /// The hub is to be asked for the last event of the files.
    Check,
    /// No file has brought an event for the silence time, nor has a listing that began after it.
    Stalled(Reason),
    /// Nothing, for so long.
    Nothing(Duration),
}

/// Why the silence of the files counts.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Reason {
    /// The hub has held a later event than the files.
    HubIsAhead,
    /// The hub was out of reach at each check since. Nobody can tell a stalled Capture from a quiet partition then (decision 0110, point 12).
    HubIsAway,
}

/// What a check of the hub has shown.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Checked {
    /// The hub lacks the last event of the files, and this check has found a later one.
    FoundALaterEvent,
    /// The hub has named a later event, now or before, and has given none.
    NamedALaterEvent,
    /// The hub is not known to be ahead.
    NothingLater,
    /// The check has failed, and the hub may have said nothing.
    OutOfReach,
}

/// How the hub stands to the last event of the files.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Ahead {
    /// It is not known to have held a later event.
    No,
    /// It has held or named one, but has given none in place of the last event of the files. An event that the read knows from its start counts here: that look
    /// didn't ask for the last event of the files, so it holds back no check (decision 0172, point 1).
    Known,
    /// Asked for the last event of the files, in a check or at a switch after a stall, the hub has given a later one. The files haven't reached that.
    HasLostTheLast,
}

/// See the module. It begins as the files run out.
#[derive(Debug)]
pub(crate) struct BehindTheFiles {
    times: WaitTimes,
    /// When the listing interval began. `None` if a listing is due at once.
    listed: Option<Instant>,
    /// When the last check ended. `None` if one is due at once.
    checked: Option<Instant>,
    /// The event that a check has found, a switch after a stall has brought, or the hub has gone on with as the read left it, is still ahead of the files. No check comes until they have reached it.
    has_found_an_event: bool,
    counts: Option<Reason>,
    /// So long the program has waited in this silence, all waits together, while nothing was under way.
    waited: Duration,
    /// The listing that is under way began after the silence was over.
    is_the_last_look: bool,
    /// Such a listing has ended, and brought no event.
    has_looked_again: bool,
}

impl BehindTheFiles {
    /// `ahead` is how the hub stands to the last event of the files by then.
    pub(crate) fn new(times: WaitTimes, ahead: Ahead) -> Self {
        debug_assert!(
            ![times.listing_interval, times.check_interval, times.silence]
                .contains(&Duration::ZERO),
            "whoever takes the times from a program refuses a zero"
        );
        Self {
            times,
            listed: None,
            checked: None,
            has_found_an_event: ahead == Ahead::HasLostTheLast,
            counts: (ahead != Ahead::No).then_some(Reason::HubIsAhead),
            waited: Duration::ZERO,
            is_the_last_look: false,
            has_looked_again: false,
        }
    }

    /// What is due now. The files go before the hub.
    pub(crate) fn due(&self, now: Instant) -> Due {
        let silence = self.counts.map(|reason| (reason, self.silence_left()));
        if let Some((reason, Duration::ZERO)) = silence {
            return if self.has_looked_again {
                Due::Stalled(reason)
            } else {
                Due::Listing
            };
        }
        let left = |since: Option<Instant>, interval: Duration| {
            since.map_or(Duration::ZERO, |since| {
                interval.saturating_sub(now.saturating_duration_since(since))
            })
        };
        let listing = left(self.listed, self.times.listing_interval);
        if listing.is_zero() {
            return Due::Listing;
        }
        let check =
            (!self.has_found_an_event).then(|| left(self.checked, self.times.check_interval));
        if check == Some(Duration::ZERO) {
            return Due::Check;
        }
        let others = [check, silence.map(|(_, left)| left)];
        Due::Nothing(others.into_iter().flatten().fold(listing, Duration::min))
    }

    /// When the next listing is due, whatever else is: once so much time has passed since then. While a switch after a stall waits for the hub, the files are listed as before.
    pub(crate) fn next_listing(&self, now: Instant) -> (Instant, Duration) {
        (self.listed).map_or((now, Duration::ZERO), |listed| {
            (listed, self.times.listing_interval)
        })
    }

    fn silence_left(&self) -> Duration {
        self.times.silence.saturating_sub(self.waited)
    }

    /// The program has waited so long, while no request to storage and no look at the hub was under way.
    pub(crate) fn has_waited(&mut self, time: Duration) {
        if self.counts.is_some() {
            self.waited = self.waited.saturating_add(time);
        }
    }

    pub(crate) fn listing_begins(&mut self) {
        self.is_the_last_look = self.counts.is_some() && self.silence_left().is_zero();
    }

    /// The listing has ended, and so have all files that were new in it. None had an event.
    pub(crate) fn nothing_came(&mut self, now: Instant) {
        self.listed = Some(now);
        self.has_looked_again |= std::mem::take(&mut self.is_the_last_look);
    }

    /// New files have brought events, and are over. `ahead` is how the hub stands to the last of them.
    pub(crate) fn events_came(&mut self, ahead: Ahead) {
        self.listed = None;
        self.silence_begins();
        if self.counts == Some(Reason::HubIsAhead) && ahead == Ahead::No {
            self.counts = None;
        }
        if ahead == Ahead::HasLostTheLast {
            self.has_found_an_event = true;
        } else if self.has_found_an_event {
            self.has_found_an_event = false;
            // The hub had given a later event, so no interval holds for the next one (ITEM-18, "The next check").
            self.checked = None;
        }
    }

    pub(crate) fn check_ended(&mut self, now: Instant, outcome: Checked) {
        self.checked = Some(now);
        // The read waits after each check, or slow listings and slow checks could be due by turns for ever, and the silence would stand still. That wait is no longer
        // than the one for the next check, and then the listing goes first. So no check keeps the files from being listed either.
        let times = self.times;
        let longer_by = times.listing_interval.saturating_sub(times.check_interval);
        self.listed = self.listed.map(|listed| {
            now.checked_sub(longer_by)
                .map_or(listed, |since| listed.max(since))
        });
        self.has_found_an_event |= outcome == Checked::FoundALaterEvent;
        let counts = match outcome {
            Checked::FoundALaterEvent | Checked::NamedALaterEvent => Some(Reason::HubIsAhead),
            Checked::NothingLater => None,
            // What is known stays so.
            Checked::OutOfReach => self.counts.or(Some(Reason::HubIsAway)),
        };
        if counts != self.counts {
            self.counts = counts;
            self.silence_begins();
        }
    }

    /// The hub was away for the whole silence, and gives nothing now that it can be reached again. So another silence has to pass.
    pub(crate) fn silence_begins(&mut self) {
        self.waited = Duration::ZERO;
        self.is_the_last_look = false;
        self.has_looked_again = false;
    }
}

#[cfg(test)]
#[allow(
    clippy::arithmetic_side_effects,
    reason = "a test reports failure by panicking"
)]
mod tests {
    use super::*;

    const SECOND: Duration = Duration::from_secs(1);
    const TIMES: WaitTimes = WaitTimes {
        listing_interval: Duration::from_secs(1),
        check_interval: Duration::from_secs(12),
        silence: Duration::from_secs(30),
    };

    /// The rules with a clock beside them.
    struct Stage {
        rules: BehindTheFiles,
        now: Instant,
    }

    impl Stage {
        fn new() -> Self {
            Self {
                rules: BehindTheFiles::new(TIMES, Ahead::No),
                now: Instant::now(),
            }
        }

        fn due(&self) -> Due {
            self.rules.due(self.now)
        }

        fn waits(&mut self, time: Duration) {
            self.now += time;
            self.rules.has_waited(time);
        }

        /// Time goes by, and the program doesn't wait, or something is under way.
        fn is_away(&mut self, time: Duration) {
            self.now += time;
        }

        fn lists_in_vain(&mut self) {
            assert_eq!(self.due(), Due::Listing);
            self.rules.listing_begins();
            self.rules.nothing_came(self.now);
        }

        fn checks(&mut self, outcome: Checked) {
            assert_eq!(self.due(), Due::Check);
            self.rules.check_ended(self.now, outcome);
        }

        /// Up to the first thing that is no listing: what it is, and how long the program has waited until then.
        fn lists_on(&mut self) -> (Due, u64) {
            let mut waited = Duration::ZERO;
            loop {
                match self.due() {
                    Due::Listing => self.lists_in_vain(),
                    Due::Nothing(time) => {
                        assert!(!time.is_zero());
                        waited += time;
                        self.waits(time);
                    }
                    other @ (Due::Check | Due::Stalled(_)) => return (other, waited.as_secs()),
                }
            }
        }
    }

    fn behind(outcome: Checked) -> Stage {
        let mut stage = Stage::new();
        stage.lists_in_vain();
        stage.checks(outcome);
        stage
    }

    const AHEAD: Due = Due::Stalled(Reason::HubIsAhead);

    #[test]
    fn a_listing_goes_first_and_then_a_check_without_a_wait() {
        let mut stage = Stage::new();
        stage.lists_in_vain();
        assert_eq!(stage.due(), Due::Check);
    }

    #[test]
    fn a_check_that_found_nothing_later_comes_again_after_its_interval() {
        let mut stage = behind(Checked::NothingLater);
        for _ in 0..5 {
            assert_eq!(stage.lists_on(), (Due::Check, 12));
            stage.rules.check_ended(stage.now, Checked::NothingLater);
        }
    }

    /// Whether or not the program waits.
    #[test]
    fn the_intervals_run_on_while_the_program_is_away() {
        let mut stage = behind(Checked::NothingLater);
        stage.is_away(12 * SECOND);
        stage.lists_in_vain();
        assert_eq!(stage.due(), Due::Check);
    }

    #[test]
    fn behind_an_event_that_a_check_has_found_no_other_check_comes() {
        let mut stage = behind(Checked::FoundALaterEvent);
        assert_eq!(stage.lists_on(), (AHEAD, 30));
    }

    #[test]
    fn a_named_event_counts_and_the_checks_go_on() {
        let mut stage = behind(Checked::NamedALaterEvent);
        for _ in 0..2 {
            assert_eq!(stage.lists_on(), (Due::Check, 12));
            stage
                .rules
                .check_ended(stage.now, Checked::NamedALaterEvent);
        }
        assert_eq!(stage.lists_on(), (AHEAD, 6));
    }

    /// The silence goes on, and does not begin anew.
    #[test]
    fn an_event_that_is_found_after_one_was_named_leaves_the_silence_as_it_is() {
        let mut stage = behind(Checked::NamedALaterEvent);
        assert_eq!(stage.lists_on(), (Due::Check, 12));
        stage
            .rules
            .check_ended(stage.now, Checked::FoundALaterEvent);
        assert_eq!(stage.lists_on(), (AHEAD, 18));
    }

    #[test]
    fn the_silence_pauses_while_the_program_does_not_wait() {
        let mut stage = behind(Checked::FoundALaterEvent);
        stage.waits(SECOND);
        stage.is_away(3600 * SECOND);
        assert_eq!(stage.lists_on(), (AHEAD, 29));
    }

    /// One that was under way as the silence ended does not count.
    #[test]
    fn only_a_listing_that_began_after_the_silence_shows_a_stall() {
        let mut stage = behind(Checked::FoundALaterEvent);
        stage.waits(29 * SECOND);
        stage.rules.listing_begins();
        stage.rules.has_waited(SECOND);
        stage.rules.nothing_came(stage.now);
        assert_eq!(stage.due(), Due::Listing);
        stage.lists_in_vain();
        assert_eq!(stage.due(), AHEAD);
    }

    #[test]
    fn events_from_a_file_begin_the_silence_anew_while_the_hub_is_ahead() {
        let mut stage = behind(Checked::FoundALaterEvent);
        stage.waits(29 * SECOND);
        stage.rules.listing_begins();
        stage.rules.events_came(Ahead::HasLostTheLast);
        assert_eq!(stage.lists_on(), (AHEAD, 30));
    }

    /// The files have what the hub had shown.
    #[test]
    fn once_the_files_have_reached_the_event_a_check_is_due_at_once() {
        let mut stage = behind(Checked::FoundALaterEvent);
        stage.waits(SECOND);
        stage.rules.listing_begins();
        stage.rules.events_came(Ahead::No);
        stage.lists_in_vain();
        assert_eq!(stage.due(), Due::Check);
        stage.rules.check_ended(stage.now, Checked::NothingLater);
        assert_eq!(stage.lists_on(), (Due::Check, 12));
    }

    /// The files have reached the event of the check, and an event that the read knows from its start is still ahead of them.
    #[test]
    fn an_event_from_the_start_holds_back_no_check_and_the_silence_counts() {
        let mut stage = behind(Checked::FoundALaterEvent);
        stage.waits(SECOND);
        stage.rules.listing_begins();
        stage.rules.events_came(Ahead::Known);
        stage.lists_in_vain();
        stage.checks(Checked::NamedALaterEvent);
        assert_eq!(stage.lists_on(), (Due::Check, 12));
        stage.rules.check_ended(stage.now, Checked::OutOfReach);
        assert_eq!(stage.lists_on(), (Due::Check, 12));
        stage.rules.check_ended(stage.now, Checked::OutOfReach);
        assert_eq!(stage.lists_on(), (AHEAD, 6));
    }

    /// The silence counts from the first moment behind the files on, also while the hub is away.
    #[test]
    fn a_read_that_knows_of_a_later_event_from_its_start_counts_at_once() {
        let mut stage = Stage::new();
        stage.rules = BehindTheFiles::new(TIMES, Ahead::Known);
        stage.lists_in_vain();
        for _ in 0..3 {
            stage.checks(Checked::OutOfReach);
            stage.rules.has_waited(8 * SECOND);
            stage.is_away(12 * SECOND);
            stage.lists_in_vain();
        }
        stage.checks(Checked::OutOfReach);
        assert_eq!(stage.lists_on(), (AHEAD, 6));
    }

    /// Also if events have come out since (ITEM-18, "The next check").
    #[test]
    fn behind_an_empty_check_the_interval_holds_over_new_events() {
        let mut stage = behind(Checked::NothingLater);
        stage.waits(SECOND);
        stage.rules.listing_begins();
        stage.rules.events_came(Ahead::No);
        assert_eq!(stage.lists_on(), (Due::Check, 11));
    }

    #[test]
    fn a_hub_that_stays_away_counts_too() {
        let mut stage = behind(Checked::OutOfReach);
        for _ in 0..2 {
            assert_eq!(stage.lists_on(), (Due::Check, 12));
            stage.rules.check_ended(stage.now, Checked::OutOfReach);
        }
        assert_eq!(stage.lists_on(), (Due::Stalled(Reason::HubIsAway), 6));
        // It gives nothing then, though it can be reached.
        stage.rules.check_ended(stage.now, Checked::NothingLater);
        assert_eq!(stage.lists_on(), (Due::Check, 12));
    }

    #[test]
    fn one_check_that_reaches_the_hub_ends_the_silence_of_a_hub_that_was_away() {
        let mut stage = behind(Checked::OutOfReach);
        assert_eq!(stage.lists_on(), (Due::Check, 12));
        stage.rules.check_ended(stage.now, Checked::NothingLater);
        for _ in 0..5 {
            assert_eq!(stage.lists_on(), (Due::Check, 12));
            stage.rules.check_ended(stage.now, Checked::NothingLater);
        }
    }

    /// It was known to be ahead before.
    #[test]
    fn a_check_that_fails_takes_nothing_away() {
        let mut stage = behind(Checked::NamedALaterEvent);
        assert_eq!(stage.lists_on(), (Due::Check, 12));
        stage.rules.check_ended(stage.now, Checked::OutOfReach);
        assert_eq!(stage.lists_on(), (Due::Check, 12));
        stage.rules.check_ended(stage.now, Checked::OutOfReach);
        assert_eq!(stage.lists_on(), (AHEAD, 6));
    }

    /// Nobody knew so while the hub was away.
    #[test]
    fn the_silence_begins_when_the_hub_is_known_to_be_ahead() {
        let mut stage = behind(Checked::OutOfReach);
        assert_eq!(stage.lists_on(), (Due::Check, 12));
        stage
            .rules
            .check_ended(stage.now, Checked::FoundALaterEvent);
        assert_eq!(stage.lists_on(), (AHEAD, 30));
    }
}
