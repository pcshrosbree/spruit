# Rust recipes. The root justfile imports this file. The recipes run in
# rust/, the Cargo workspace root, but for rust-forbidden-uses.
#
# Tools: rustup (reads rust-toolchain.toml), cargo-nextest, cargo-deny and
# cargo-llvm-cov.

# Format all Rust code in place.
[group('rust')]
[working-directory('rust')]
rust-fmt:
    cargo fmt --all
    cargo fmt --manifest-path forbidden-uses/Cargo.toml

# Check formatting without changing files.
[group('rust')]
[working-directory('rust')]
rust-fmt-check:
    cargo fmt --all -- --check
    cargo fmt --manifest-path forbidden-uses/Cargo.toml -- --check

# Lint every target and feature; any warning fails. `-D warnings` is for the lints on our code, and
# `build.warnings` for the rest of what Cargo prints: a crate that leaves out `[lints]`, a lint's
# name misspelt in Cargo.toml, a dependency that its crate does not use.
[doc('Lint every target and feature; any warning fails')]
[group('rust')]
[working-directory('rust')]
rust-clippy:
    cargo clippy --workspace --all-targets --all-features --locked --config "build.warnings='deny'" -- -D warnings

# Check that Clippy reports a use of each call that a clippy.toml forbids. The uses are in a crate
# outside the workspace, which has no dependencies.
[doc('Check that Clippy reports each forbidden call')]
[group('rust')]
[working-directory('rust/forbidden-uses')]
rust-forbidden-uses:
    cargo test --locked --test proof

# Nextest skips doctests, so they run separately afterwards. Extra arguments
# go to nextest, for example `just rust-test --profile ci`. They reach the shell unquoted, so
# an argument with spaces or shell characters, such as a filterset given with -E, does not
# survive: run `cargo nextest run` in rust/ for those.
[doc('Run the tests with nextest, then the doctests.')]
[group('rust')]
[working-directory('rust')]
rust-test *args:
    cargo nextest run --workspace --all-features --locked {{ args }}
    cargo test --workspace --all-features --locked --doc

# Optimised code can behave differently from a debug build, and it is what a program ships with. The
# profile, in rust/Cargo.toml, also has overflow checks. It runs every test, even after a failure,
# but no doctest. The variable is for the test that checks that this is no debug build. CI runs this
# on Linux.
[doc('Run the unit and integration tests, optimised and with overflow checks')]
[group('rust')]
[working-directory('rust')]
rust-test-release:
    cargo nextest run --workspace --all-features --locked --cargo-profile release-checked --no-fail-fast --config "env.SPRUIT_RELEASE_TESTS='1'"

# Build the API documentation; any rustdoc warning fails.
[group('rust')]
[working-directory('rust')]
rust-doc:
    cargo doc --workspace --all-features --no-deps --locked --config "build.rustdocflags=['-D', 'warnings']"

# Extra arguments go to `cargo deny check`: the daily run in scheduled.yml adds
# `-D yanked -D index-failure`, so that a crate withdrawn from crates.io fails there and only there.
# They reach the shell unquoted, as in rust-test above.
[doc('Check dependencies: advisories, licences, bans and sources (rust/deny.toml).')]
[group('rust')]
[working-directory('rust')]
rust-deny *args:
    cargo deny --locked check {{ args }}

# Writes an HTML report to rust/target/llvm-cov/html/, and lcov.info and
# summary.txt beside that folder. The first step removes old profiles, which
# a later report would otherwise merge in. Doctests are not measured: that
# needs a nightly toolchain.
[doc('Measure test coverage with cargo-llvm-cov.')]
[group('rust')]
[working-directory('rust')]
rust-coverage:
    cargo llvm-cov clean --workspace
    cargo llvm-cov nextest --workspace --all-features --locked --no-report
    cargo llvm-cov report --html
    cargo llvm-cov report --lcov --output-path target/llvm-cov/lcov.info
    cargo llvm-cov report > target/llvm-cov/summary.txt

# What CI checks for Rust, but for coverage and the optimised tests: format, lint, forbidden calls, tests, docs and dependencies.
[group('rust')]
rust-check: rust-fmt-check rust-clippy rust-forbidden-uses rust-test rust-doc rust-deny
