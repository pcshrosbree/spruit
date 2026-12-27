//! Which bytes end the silence of a try (decision 0111, point 9). The test moves the clock.

use std::sync::Arc;
use std::time::Duration;

use tokio::time;

use super::asking::{StillClock, Tries, last_failure, page_with_one_file, request, sender};
use super::server::{Gate, Server, Step, answer, one_file};
use super::shown::{hears_now, shown};
use crate::retry::RetryFailure;
use crate::storage::list_page::WhichPage;

const ALMOST: Duration = Duration::from_secs(29);
const A_SECOND: Duration = Duration::from_secs(1);

#[tokio::test(start_paused = true)]
async fn the_headers_and_each_piece_of_the_body_begin_the_silence_anew() {
    let still = StillClock::new();
    let whole = answer("200 OK", &one_file());
    let gates: [Arc<Gate>; 3] = Default::default();
    let mut steps = Vec::new();
    // All headers alone, then the body in two pieces.
    let body = whole.len() - one_file().len();
    for (piece, gate) in [&whole[..body], &whole[body..body + 9], &whole[body + 9..]]
        .into_iter()
        .zip(&gates)
    {
        steps.push(Step::StopAt(Arc::clone(gate)));
        steps.push(Step::Send(piece.to_vec()));
    }
    let server = Server::with(move |_| steps.clone()).await;
    let (mut asked, hearing) = shown(
        sender(server.container(), WhichPage::default()),
        &Tries::at_most(1),
    );
    for (number, gate) in gates.iter().enumerate() {
        gate.is_reached().await;
        time::advance(ALMOST).await;
        gate.opens();
        if number < 2 {
            hears_now(&hearing, &still).await;
        }
    }
    assert_eq!(asked.outcome().await.unwrap(), Ok(page_with_one_file()));
    // The answer is whole. However long it now takes to read it, that is no silence of storage.
    assert_eq!(hearing.get().unwrap().heard_at(), None);
}

#[tokio::test(start_paused = true)]
async fn connecting_and_all_headers_share_the_first_thirty_seconds() {
    let still = StillClock::new();
    let (first, second) = (Arc::new(Gate::default()), Arc::new(Gate::default()));
    let steps = vec![
        Step::StopAt(Arc::clone(&first)),
        Step::Send(b"HTTP/1.1 200 OK\r\nContent-Le".to_vec()),
        Step::StopAt(Arc::clone(&second)),
    ];
    let server = Server::with(move |_| steps.clone()).await;
    let mut asked = request(
        sender(server.container(), WhichPage::default()),
        &Tries::at_most(1),
    );
    first.is_reached().await;
    time::advance(ALMOST).await;
    first.opens();
    second.is_reached().await;
    // Some of the headers have come, and yet the time is up.
    time::advance(A_SECOND).await;
    let outcome = asked.outcome().await;
    assert_eq!(last_failure(&outcome), Some(RetryFailure::NoAnswer));
    // It was the test that moved the clock.
    assert!(still.is_still());
}

#[tokio::test(start_paused = true)]
async fn a_body_that_stops_coming_ends_the_try() {
    let still = StillClock::new();
    let gates: [Arc<Gate>; 2] = Default::default();
    let whole = answer("200 OK", &one_file());
    let body = whole.len() - one_file().len();
    let closed = Arc::new(Gate::default());
    let steps = vec![
        Step::StopAt(Arc::clone(&gates[0])),
        Step::Send(whole[..body].to_vec()),
        Step::StopAt(Arc::clone(&gates[1])),
        // One byte, so that it comes at once or not at all.
        Step::Send(whole[body..=body].to_vec()),
        Step::UntilClosed(Arc::clone(&closed)),
    ];
    let server = Server::with(move |_| steps.clone()).await;
    let asking = sender(server.container(), WhichPage::default());
    let _in_use = asking.container.clone();
    let (mut asked, hearing) = shown(asking, &Tries::at_most(1));
    for gate in &gates {
        gate.is_reached().await;
        time::advance(ALMOST).await;
        gate.opens();
        hears_now(&hearing, &still).await;
    }
    // The 30 seconds of the headers are over, and those since the last byte are not.
    time::advance(ALMOST).await;
    assert!(
        time::timeout(Duration::ZERO, asked.outcome())
            .await
            .is_err()
    );
    time::advance(A_SECOND).await;
    let outcome = asked.outcome().await;
    assert_eq!(last_failure(&outcome), Some(RetryFailure::NoAnswer));
    closed.is_open().await;
    // It was the test that moved the clock.
    assert!(still.is_still());
}
