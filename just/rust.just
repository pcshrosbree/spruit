# Rust recipes. The root justfile imports this file. The recipes run in
# rust/, the Cargo workspace root, but for rust-forbidden-uses and those of the samples and of the fuzz targets.
#
# Tools: rustup (reads rust-toolchain.toml), cargo-nextest, cargo-deny and
# cargo-llvm-cov.

# Format all Rust code in place.
[group('rust')]
[working-directory('rust')]
rust-fmt:
    cargo fmt --all
    cargo fmt --manifest-path forbidden-uses/Cargo.toml
    cargo fmt --manifest-path samples/apache-avro/Cargo.toml

# Check formatting without changing files.
[group('rust')]
[working-directory('rust')]
rust-fmt-check:
    cargo fmt --all -- --check
    cargo fmt --manifest-path forbidden-uses/Cargo.toml -- --check
    cargo fmt --manifest-path samples/apache-avro/Cargo.toml -- --check

# Lint every target and feature; any warning fails. `-D warnings` is for the lints on our code, and
# `build.warnings` for the rest of what Cargo prints: a crate that leaves out `[lints]`, a lint's
# name misspelt in Cargo.toml, a dependency that its crate does not use.
[doc('Lint every target and feature; any warning fails')]
[group('rust')]
[working-directory('rust')]
rust-clippy:
    cargo clippy --workspace --all-targets --all-features --locked --config "build.warnings='deny'" -- -D warnings

# Check that Clippy reports a use of each call that a clippy.toml forbids, that the files with the reader's rules use no clock and
# send nothing, and that only one file has a client of the storage library. The uses are in a crate outside the workspace. It depends on the storage library alone, whose calls are among them.
[doc('Check that Clippy reports each forbidden call, and that the rules send nothing')]
[group('rust')]
[working-directory('rust/forbidden-uses')]
rust-forbidden-uses:
    cargo test --locked --test proof --test rules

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

# A program can leave out what reads from Azure Storage, with its dependencies (decision 0099). The recipes above turn every feature on.
[doc('Lint and test spruit-eventhubs without its feature `storage`')]
[group('rust')]
[working-directory('rust')]
rust-without-storage:
    cargo clippy --package spruit-eventhubs --no-default-features --all-targets --locked --config "build.warnings='deny'" -- -D warnings
    cargo nextest run --package spruit-eventhubs --no-default-features --locked
    cargo test --package spruit-eventhubs --no-default-features --locked --doc

# A program that only reads the numbers of events can leave out what gives them, with its dependency.
[doc('Lint and test spruit-envelopes without its feature `numbering`')]
[group('rust')]
[working-directory('rust')]
rust-without-numbering:
    cargo clippy --package spruit-envelopes --no-default-features --all-targets --locked --config "build.warnings='deny'" -- -D warnings
    cargo nextest run --package spruit-envelopes --no-default-features --locked
    cargo test --package spruit-envelopes --no-default-features --locked --doc

# The feature `debug` of Microsoft's library for storage takes away what hides a token in its log (decision 0099, point 6). Spruit gives that
# library none that it could print, and this shows it. The first line fails if the feature is not on. CI runs this on Linux.
[doc("Check that the storage library's log has no token, with that library's feature `debug`")]
[group('rust')]
[unix]
[working-directory('rust')]
rust-storage-log:
    cargo tree --package spruit-eventhubs --all-features --features azure_core/debug --locked --edges features --invert typespec_client_core --depth 1 | grep 'typespec_client_core feature "debug"'
    cargo nextest run --package spruit-eventhubs --all-features --features azure_core/debug --locked library_log_tests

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
# They reach the shell unquoted, as in rust-test above. forbidden-uses is a workspace of its own.
[doc('Check dependencies: advisories, licences, bans and sources (rust/deny.toml).')]
[group('rust')]
[working-directory('rust')]
rust-deny *args:
    cargo deny --locked check {{ args }}
    cargo deny --locked --manifest-path forbidden-uses/Cargo.toml --config deny.toml check {{ args }}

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

# The documentation site compares some samples with Apache's Avro library. That code is a workspace of its own, so that
# Spruit's lock file and build do not get the library. Its output is compared with what the site shows.
[doc('Lint and test the comparisons with Apache Avro in rust/samples')]
[group('rust')]
[working-directory('rust/samples/apache-avro')]
rust-samples-check:
    cargo clippy --all-targets --locked --config "build.warnings='deny'" -- -D warnings
    cargo test --locked

# As rust-deny, with the same rules and arguments, for the dependencies of the comparisons.
[doc('Check the dependencies of the comparisons in rust/samples (rust/deny.toml).')]
[group('rust')]
[working-directory('rust/samples/apache-avro')]
rust-samples-deny *args:
    cargo deny --locked --config ../../deny.toml check {{ args }}

# Build the Rust fuzz targets and run each once over fixed files: the shared cases in testdata/, or the few in the package's seeds/. A
# target runs the files that it is given and searches for no new inputs, so the result is the same each time. If a pattern matches no file,
# the target fails. It needs a C++ compiler, for libFuzzer, but not cargo-fuzz. As cargo-fuzz does, it sets `cfg(fuzzing)` and debug assertions.
fuzz_options := '''--config "build.rustflags=['--cfg', 'fuzzing']" --config "profile.release.debug-assertions=true"'''
fuzz_cases := "../../../../testdata"

[doc('Build the Rust fuzz targets and run each over its fixed inputs')]
[group('rust')]
[unix]
rust-fuzz-seeds: rust-fuzz-seeds-eventhubs rust-fuzz-seeds-envelopes

[private]
[unix]
[working-directory('rust/crates/spruit-eventhubs/fuzz')]
rust-fuzz-seeds-eventhubs:
    cargo {{ fuzz_options }} build --release --locked --target-dir target
    target/release/fuzz_capture_file -runs=1 {{ fuzz_cases }}/capture/valid/*.avro {{ fuzz_cases }}/capture/malformed/*.avro {{ fuzz_cases }}/capture/departures/*.avro
    target/release/fuzz_capture_header -runs=1 {{ fuzz_cases }}/capture/valid/*.avro {{ fuzz_cases }}/capture/malformed/*.avro {{ fuzz_cases }}/capture/departures/*.avro {{ fuzz_cases }}/capture/schemas/*.avro
    target/release/fuzz_live_message -runs=1 {{ fuzz_cases }}/pairs/*.bin
    target/release/fuzz_amqp_frames -runs=1 seeds/amqp_frames/*.bin
    target/release/fuzz_hub_talk -runs=1 seeds/hub_talk/*.bin
    target/release/fuzz_deflate_limits -runs=1 seeds/deflate/*.bin
    target/release/fuzz_deflate_decompress -runs=1 seeds/deflate/*.bin

[private]
[unix]
[working-directory('rust/crates/spruit-envelopes/fuzz')]
rust-fuzz-seeds-envelopes:
    cargo {{ fuzz_options }} build --release --locked --target-dir target
    target/release/fuzz_envelopes_read -runs=1 seeds/envelopes_read/*.bin

# The Rust checks of CI, but for coverage, the optimised tests, the storage library's log and the fuzz targets (rust-fuzz-seeds): format, lint, forbidden calls, tests, docs and dependencies. The
# comparisons in samples/ are checked too, but for their dependencies (rust-samples-deny): they repeat the lints of rust/Cargo.toml, so a change there can break them.
[doc("Run the Rust checks of CI, but for coverage, the optimised tests, the storage library's log, the fuzz targets and the samples' dependencies")]
[group('rust')]
rust-check: rust-fmt-check rust-clippy rust-forbidden-uses rust-test rust-without-storage rust-without-numbering rust-samples-check rust-doc rust-deny
