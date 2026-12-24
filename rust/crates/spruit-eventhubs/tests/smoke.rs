//! Smoke test for the `spruit-eventhubs` skeleton: the crate links, and its
//! package metadata carries the repository's licence and toolchain
//! conventions.

use std::env;
use std::hint::black_box;

use spruit_eventhubs as _;

const LICENCE: &str = "MIT OR Apache-2.0";
const MINIMUM_RUST: &str = "1.100";

#[test]
fn package_is_dual_licensed() {
    assert_eq!(env!("CARGO_PKG_LICENSE"), LICENCE);
}

#[test]
fn package_declares_the_minimum_rust_version() {
    assert_eq!(env!("CARGO_PKG_RUST_VERSION"), MINIMUM_RUST);
}

/// The sum must panic in a debug build and under `just rust-test-release`. Without overflow checks it wraps around to zero
/// and this test fails, as it does in a plain `cargo test --release`.
#[test]
#[should_panic(expected = "attempt to add with overflow")]
fn a_sum_that_does_not_fit_stops_a_test() {
    black_box(black_box(u8::MAX) + black_box(1));
}

/// `just rust-test-release` sets the variable. If it lost its profile, it would run a debug build again.
#[test]
fn the_release_run_is_no_debug_build() {
    let release_run = env::var_os("SPRUIT_RELEASE_TESTS").is_some();
    assert!(
        !(release_run && cfg!(debug_assertions)),
        "this is a debug build"
    );
}
