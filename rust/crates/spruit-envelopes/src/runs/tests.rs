//! What no event shows: how much is remembered.

use super::{Called, Runs};
use crate::RunName;
use crate::ended::RUNS;

#[test]
fn it_remembers_eight_runs_and_takes_no_more_memory() {
    let mut runs = Runs::new();
    let room = runs.earlier.capacity();
    for _ in 0..5 * RUNS {
        let numbers = runs.begin(RunName::random).unwrap().numbers.with_next();
        runs.note_called(numbers, Called::Batch);
        assert!(runs.earlier.len() <= RUNS);
        assert_eq!(runs.earlier.capacity(), room);
    }
    assert_eq!(runs.earlier.len(), RUNS);
}
