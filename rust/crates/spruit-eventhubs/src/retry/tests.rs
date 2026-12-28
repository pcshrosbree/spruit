//! The waits between tries, the order of a request's steps, and the retry cases that both languages share.

mod backoff_tests;
mod case_tests;
#[cfg(feature = "storage")]
mod moment_tests;
#[cfg(feature = "storage")]
mod run_tests;
mod steps_tests;
#[cfg(feature = "storage")]
mod waiters_tests;
