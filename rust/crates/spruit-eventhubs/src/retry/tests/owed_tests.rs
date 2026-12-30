//! For each wait that the strategy has granted, it hears once how that ended.

use std::panic::{self, AssertUnwindSafe};
use std::sync::{Arc, Mutex};
use std::time::Duration;

use crate::retry::owed::OwedEnd;
use crate::retry::programs_own::Shared;
use crate::retry::strategy::RetryStrategy;
use crate::retry::{RequestKind, RetryContext, TryResult};

type Heard = Arc<Mutex<Vec<(u64, TryResult)>>>;

/// Writes down how many failed tries it was told of, and the result.
struct Listening {
    heard: Heard,
    panics: bool,
    panics_as_it_goes: bool,
}

impl RetryStrategy for Listening {
    fn wait_before(&self, _next: &RetryContext) -> Option<Duration> {
        None
    }

    fn ended(&self, what: &RetryContext, result: TryResult) {
        self.heard.lock().unwrap().push((what.failed_tries, result));
        assert!(!self.panics, "ended");
    }
}

impl Drop for Listening {
    fn drop(&mut self) {
        assert!(!self.panics_as_it_goes, "drop");
    }
}

fn words(failed_tries: u64) -> RetryContext {
    RetryContext {
        request_number: 1,
        kind: RequestKind::GetToken,
        failed_tries,
        last_failure: None,
        http_status: None,
        elapsed: Duration::ZERO,
        time_left: None,
        requested_wait: None,
    }
}

/// The value has the only share of the strategy.
fn owed(panics: bool, panics_as_it_goes: bool) -> (OwedEnd, Heard) {
    let heard = Heard::default();
    let strategy = Arc::new(Listening {
        heard: Arc::clone(&heard),
        panics,
        panics_as_it_goes,
    });
    (OwedEnd::for_a_wait(Shared::of(strategy), words(0)), heard)
}

fn all(heard: &Heard) -> Vec<(u64, TryResult)> {
    heard.lock().unwrap().clone()
}

#[test]
fn it_is_told_once_what_has_come_of_the_try() {
    let (mut owed, heard) = owed(false, false);
    owed.came_to(TryResult::Answered);
    assert!(all(&heard).is_empty());
    owed.tell().unwrap();
    assert_eq!(all(&heard), [(0, TryResult::Answered)]);
}

#[test]
fn it_has_the_words_of_the_last_question() {
    let (mut owed, heard) = owed(false, false);
    owed.was_asked(words(3));
    owed.tell().unwrap();
    assert_eq!(all(&heard), [(3, TryResult::Abandoned)]);
}

#[test]
fn a_drop_tells_that_the_wait_was_abandoned() {
    let (owed, heard) = owed(false, false);
    drop(owed);
    assert_eq!(all(&heard), [(0, TryResult::Abandoned)]);
}

#[test]
fn a_drop_tells_what_is_known_by_then() {
    let (mut owed, heard) = owed(false, false);
    owed.came_to(TryResult::Failed);
    drop(owed);
    assert_eq!(all(&heard), [(0, TryResult::Failed)]);
}

#[test]
fn after_a_panic_it_is_not_told_again() {
    let (owed, heard) = owed(true, false);
    let panic = owed.tell().unwrap_err().into_inner().unwrap();
    assert_eq!(panic.downcast_ref::<&str>(), Some(&"ended"));
    assert_eq!(all(&heard).len(), 1);
}

/// Without the guard, the second panic would end the process.
#[test]
fn a_panic_while_another_one_goes_on_ends_nothing() {
    let (owed, heard) = owed(true, true);
    let first = panic::catch_unwind(AssertUnwindSafe(move || {
        let _owed = owed;
        panic!("first");
    }));
    assert_eq!(first.unwrap_err().downcast_ref::<&str>(), Some(&"first"));
    assert_eq!(all(&heard).len(), 1);
}

#[test]
fn a_strategy_that_panics_as_it_goes_changes_nothing() {
    let (owed, heard) = owed(false, true);
    owed.tell().unwrap();
    assert_eq!(all(&heard).len(), 1);
}
