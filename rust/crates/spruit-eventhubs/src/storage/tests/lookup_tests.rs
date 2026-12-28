//! The storage account's name: found, not found, and a system that does not answer.

use std::io;
use std::net::{Ipv4Addr, SocketAddr};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::{Arc, Mutex, mpsc};
use std::time::Duration;

use azure_core::http::Url;
use tokio::sync::Notify;
use tokio::task::yield_now;
use tokio::time::{advance, timeout};

use super::asking::{
    REAL_MINUTE, StillClock, Tries, container_of, last_failure, page_with_one_file, request_of,
};
use super::server::{RefusingPort, SECRET, Server, Step, answer, one_file};
use super::token_keeper_tests::keeper_with_the_secret;
use crate::retry::{RetryFailure, StorageMemory, TryResult};
use crate::storage::container::{Container, PageSender};
use crate::storage::list_page::WhichPage;
use crate::storage::lookup::{Lookup, MOST_LOOKUPS};

fn named(port: u16) -> Url {
    format!("http://account.invalid:{port}/files")
        .parse()
        .unwrap()
}

fn sender(port: u16, lookup: Lookup) -> PageSender {
    PageSender::asking(
        Container::with(
            named(port),
            keeper_with_the_secret(Arc::default()),
            lookup,
            || Duration::ZERO,
        )
        .unwrap(),
        WhichPage::default(),
    )
}

fn here() -> Vec<SocketAddr> {
    vec![(Ipv4Addr::LOCALHOST, 0).into()]
}

#[tokio::test]
async fn a_name_is_looked_up_and_its_address_gets_the_request() {
    let server = Server::always(answer("200 OK", &one_file())).await;
    let hub = Arc::<StorageMemory>::default();
    let asked = Arc::<Mutex<Vec<String>>>::default();
    let lookup = Lookup::asking(Arc::clone(&hub), {
        let asked = Arc::clone(&asked);
        move |name| {
            asked.lock().unwrap().push(name.to_owned());
            Ok(here())
        }
    });
    let sender = sender(server.port(), lookup);
    let outcome = request_of(&hub, sender, &Tries::at_most(1)).outcome().await;
    assert_eq!(outcome.unwrap(), Ok(page_with_one_file()));
    assert_eq!(*asked.lock().unwrap(), ["account.invalid"]);
}

#[tokio::test]
async fn a_name_that_was_never_found_is_not_tried_again() {
    // An empty answer is none.
    for answer in [|| Err(io::Error::other(SECRET)), || Ok(Vec::new())] {
        let hub = Arc::<StorageMemory>::default();
        let strategy = Tries::at_most(5);
        let lookup = Lookup::asking(Arc::clone(&hub), move |_| answer());
        let outcome = request_of(&hub, sender(1, lookup), &strategy)
            .outcome()
            .await;
        let shown = format!("{outcome:?}");
        assert!(shown.contains("reason: Failed"), "{shown}");
        assert!(shown.contains("Some(HostNotFound)"), "{shown}");
        assert!(!shown.contains(SECRET), "{shown}");
        assert_eq!(strategy.heard(), [TryResult::Failed]);
    }
}

#[tokio::test]
async fn a_name_counts_as_found_although_connecting_then_fails() {
    let refusing = RefusingPort::new().await;
    let hub = Arc::<StorageMemory>::default();
    let strategy = Tries::at_most(3);
    let lookups = AtomicUsize::new(0);
    // Found once, and never after that.
    let lookup = Lookup::asking(Arc::clone(&hub), move |_| {
        match lookups.fetch_add(1, Ordering::Relaxed) {
            0 => Ok(here()),
            _ => Err(io::ErrorKind::NotFound.into()),
        }
    });
    let sender = sender(refusing.port, lookup);
    let outcome = request_of(&hub, sender, &strategy).outcome().await;
    assert_eq!(last_failure(&outcome), Some(RetryFailure::HostNotFound));
    assert_eq!(
        strategy.failures_before(),
        [
            None,
            Some(RetryFailure::NoConnection),
            Some(RetryFailure::HostNotFound)
        ]
    );
}

#[tokio::test(start_paused = true)]
async fn lookups_that_hang_have_a_bound() {
    let still = StillClock::new();
    let hub = Arc::<StorageMemory>::default();
    let hanging = Arc::new(AtomicUsize::new(0));
    // They hang until the test ends, or for a real minute.
    let (until_dropped, dropped) = mpsc::sync_channel::<()>(1);
    let dropped = Mutex::new(dropped);
    let lookup = Lookup::asking(Arc::clone(&hub), {
        let hanging = Arc::clone(&hanging);
        move |_| {
            hanging.fetch_add(1, Ordering::Relaxed);
            let _ended = dropped.lock().unwrap().recv_timeout(REAL_MINUTE);
            Err(io::ErrorKind::NotFound.into())
        }
    });
    let tries = MOST_LOOKUPS + 2;
    let strategy = Tries::at_most(u64::try_from(tries).unwrap());
    let mut running = request_of(&hub, sender(1, lookup), &strategy);
    for number in 1..=tries {
        while hanging.load(Ordering::Relaxed) < number.min(MOST_LOOKUPS) {
            assert!(still.is_still());
            yield_now().await;
        }
        // The try after this one has begun once the strategy has heard of the end of this one.
        while strategy.heard().len() < number {
            advance(Duration::from_secs(1)).await;
            assert!(still.is_still());
        }
    }
    let outcome = running.outcome().await;
    assert_eq!(last_failure(&outcome), Some(RetryFailure::NoAnswer));
    assert_eq!(strategy.heard(), vec![TryResult::Failed; tries]);
    // Each lookup holds what counts it. Once all have ended, none can still begin and be missed.
    drop(until_dropped);
    while Arc::strong_count(&hanging) > 1 {
        assert!(still.is_still());
        yield_now().await;
    }
    assert_eq!(hanging.load(Ordering::Relaxed), MOST_LOOKUPS);
}

/// The first request is dropped while its lookup hangs. Then the lookup finds the name, and nobody waits for it any more.
#[tokio::test]
async fn a_name_counts_as_found_although_its_request_was_dropped() {
    let hub = Arc::<StorageMemory>::default();
    let (lets_go_on, goes_on) = mpsc::sync_channel::<()>(1);
    let (goes_on, began) = (Mutex::new(goes_on), Arc::new(Notify::new()));
    let lookups = Arc::new(AtomicUsize::new(0));
    let lookup = Lookup::asking(Arc::clone(&hub), {
        let (began, lookups) = (Arc::clone(&began), Arc::clone(&lookups));
        move |_| {
            if lookups.fetch_add(1, Ordering::Relaxed) > 0 {
                return Err(io::ErrorKind::NotFound.into());
            }
            began.notify_one();
            let _ended = goes_on.lock().unwrap().recv_timeout(REAL_MINUTE);
            Ok(here())
        }
    });
    let strategy = Tries::at_most(1);
    let dropped = request_of(&hub, sender(1, lookup), &strategy);
    timeout(REAL_MINUTE, began.notified()).await.unwrap();
    drop(dropped);
    // The try is given up before the lookup goes on.
    let is_given_up = async {
        while strategy.heard() != [TryResult::Abandoned] {
            yield_now().await;
        }
    };
    timeout(REAL_MINUTE, is_given_up).await.unwrap();
    lets_go_on.send(()).unwrap();
    // The lookup is over when it has given back what it holds of the hub.
    let is_over = async {
        while Arc::strong_count(&hub) > 1 {
            yield_now().await;
        }
    };
    timeout(REAL_MINUTE, is_over).await.unwrap();

    let strategy = Tries::at_most(2);
    let lookup = Lookup::asking(Arc::clone(&hub), |_| Err(io::ErrorKind::NotFound.into()));
    let outcome = request_of(&hub, sender(1, lookup), &strategy)
        .outcome()
        .await;
    assert_eq!(last_failure(&outcome), Some(RetryFailure::HostNotFound));
    assert_eq!(strategy.heard(), [TryResult::Failed; 2]);
}

/// It says nothing about the name. So it can be tried again, also if the name was never found.
#[tokio::test]
async fn a_lookup_that_panics_is_no_name_that_was_not_found() {
    let hub = Arc::<StorageMemory>::default();
    let strategy = Tries::at_most(2);
    let lookup = Lookup::asking(Arc::clone(&hub), |_| panic!("{SECRET}"));
    let outcome = request_of(&hub, sender(1, lookup), &strategy)
        .outcome()
        .await;
    assert_eq!(last_failure(&outcome), Some(RetryFailure::NoConnection));
    assert_eq!(strategy.heard(), [TryResult::Failed; 2]);
    assert!(!format!("{outcome:?}").contains(SECRET));
}

/// Each new connection looks the name up again, so there are more lookups than places.
#[tokio::test]
async fn a_lookup_that_has_ended_gives_its_place_back() {
    let server = Server::with(|_| vec![Step::Close]).await;
    let hub = Arc::<StorageMemory>::default();
    let lookups = Arc::new(AtomicUsize::new(0));
    let lookup = Lookup::asking(Arc::clone(&hub), {
        let lookups = Arc::clone(&lookups);
        move |_| {
            lookups.fetch_add(1, Ordering::Relaxed);
            Ok(here())
        }
    });
    let tries = MOST_LOOKUPS + 1;
    let strategy = Tries::at_most(u64::try_from(tries).unwrap());
    let sender = sender(server.port(), lookup);
    let outcome = request_of(&hub, sender, &strategy).outcome().await;
    assert_eq!(last_failure(&outcome), Some(RetryFailure::BrokenOff));
    assert_eq!(server.requests().len(), tries);
    assert_eq!(lookups.load(Ordering::Relaxed), tries);
}

/// A control for the tests above: the system's own lookup gives an address too, and its port is not used.
#[tokio::test]
async fn the_system_finds_this_machine() {
    let server = Server::always(answer("200 OK", &one_file())).await;
    let hub = Arc::<StorageMemory>::default();
    let address = format!("http://localhost:{}/files", server.port());
    let sender = PageSender::asking(
        container_of(address.parse().unwrap(), Arc::clone(&hub)),
        WhichPage::default(),
    );
    let outcome = request_of(&hub, sender, &Tries::at_most(1)).outcome().await;
    assert_eq!(outcome.unwrap(), Ok(page_with_one_file()));
}
