//! Smoke test for the `spruit-eventhubs` skeleton: the crate links, and its
//! package metadata carries the repository's licence and toolchain
//! conventions.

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
