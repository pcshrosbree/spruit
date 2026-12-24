# Rust recipes. The root justfile imports this file. Every recipe runs in
# rust/, the Cargo workspace root.
#
# Tools: rustup (reads rust-toolchain.toml), cargo-nextest, cargo-deny and
# cargo-llvm-cov.

# Format all Rust code in place.
[group('rust')]
[working-directory('rust')]
rust-fmt:
    cargo fmt --all

# Check formatting without changing files.
[group('rust')]
[working-directory('rust')]
rust-fmt-check:
    cargo fmt --all -- --check

# Lint every target and feature; any warning fails. `-D warnings` is for the lints on our code, and
# `build.warnings` for the rest of what Cargo prints: a crate that leaves out `[lints]`, a lint's
# name misspelt in Cargo.toml, a dependency that its crate does not use.
[doc('Lint every target and feature; any warning fails')]
[group('rust')]
[working-directory('rust')]
rust-clippy:
    cargo clippy --workspace --all-targets --all-features --locked --config "build.warnings='deny'" -- -D warnings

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

# Build the API documentation; any rustdoc warning fails.
[group('rust')]
[working-directory('rust')]
rust-doc:
    cargo doc --workspace --all-features --no-deps --locked --config "build.rustdocflags=['-D', 'warnings']"

# Check dependencies: advisories, licences, bans and sources (rust/deny.toml).
[group('rust')]
[working-directory('rust')]
rust-deny:
    cargo deny --locked check

# Writes an HTML report to rust/target/llvm-cov/html/ and an LCOV file to
# rust/target/llvm-cov/lcov.info. The first step removes old profiles, which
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

# Everything CI checks for Rust: format, lint, tests, docs and dependencies.
[group('rust')]
rust-check: rust-fmt-check rust-clippy rust-test rust-doc rust-deny
