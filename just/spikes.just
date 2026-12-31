# Spike recipes: the lighter checks of spikes/README.md. The root justfile imports this file, and
# every recipe runs from the repository root unless it names another folder. The Python under
# spikes/ is linted by `just lint-python`, part of `just repo-check`; these recipes cover the C#,
# the Rust prototype, the shared Capture file cases, the tests of spike D's judge, recorders and Rust renewal run, the
# load generator's tests, and the set-up templates' offline checks.

# The interpreter for the template's checks: `python` on Windows, `python3` elsewhere.
spikes_python := if os_family() == "windows" { "python" } else { "python3" }

# Check the C# under spikes/ is formatted, without changing files.
[group('spikes')]
spikes-format-check: dotnet-tool-restore
    dotnet tool run csharpier check spikes

# Compile the .NET spike probe, a file-based program outside the .NET solution.
[group('spikes')]
spikes-build:
    dotnet build spikes/dotnet-probe/probe.cs -c Release

# Check the set-up template's structure and its Capture settings, and what matters in the template for spike D's
# checks 2 and 3; it calls no Azure.
[group('spikes')]
spikes-setup-check:
    {{ spikes_python }} spikes/setup/checks/check_template.py
    {{ spikes_python }} spikes/setup/checks/check_checks_2_and_3.py

# Check that the shared cases' Capture files, in testdata/capture/, testdata/stream/ and testdata/partition/, and those of
# the samples, in testdata/samples/, are what their scripts make, that the stream cases have the right form, that the messages, files and streams in testdata/live/
# fit their events, that the cases in testdata/names/ follow ITEM-23,
# those in testdata/proxy/ decisions 0101 and 0109,
# those in testdata/retry/ and testdata/answers/ ITEM-24,
# those in testdata/hub-answers/ ITEM-26,
# those in testdata/envelopes/ ENV-1 to ENV-8 and COUNT-1 to COUNT-12,
# that a function that follows the rules gives the streams in testdata/partition-lists/ and testdata/partition/ (but not their first checkpoints),
# and that the recorded pairs in testdata/pairs/ are the recorded ones and fit together.
[group('spikes')]
spikes-cases-check:
    {{ spikes_python }} spikes/capture-cases/make_cases.py --check
    {{ spikes_python }} spikes/capture-cases/make_stream_cases.py --check
    {{ spikes_python }} spikes/capture-cases/make_live_cases.py --check
    {{ spikes_python }} spikes/capture-cases/make_message_limits.py --check
    {{ spikes_python }} spikes/capture-cases/make_sample_files.py --check
    {{ spikes_python }} spikes/capture-cases/check_partition_lists.py
    {{ spikes_python }} spikes/capture-cases/check_failed_lists.py
    {{ spikes_python }} spikes/capture-cases/check_block_lists.py
    {{ spikes_python }} spikes/capture-cases/check_name_cases.py
    {{ spikes_python }} spikes/capture-cases/check_proxy_cases.py
    {{ spikes_python }} spikes/capture-cases/check_setting_cases.py
    {{ spikes_python }} spikes/capture-cases/check_retry_cases.py
    {{ spikes_python }} spikes/capture-cases/check_answer_cases.py
    {{ spikes_python }} spikes/capture-cases/check_hub_answer_cases.py
    {{ spikes_python }} spikes/capture-cases/check_envelope_cases.py
    {{ spikes_python }} spikes/capture-cases/check_counting_lists.py
    {{ spikes_python }} spikes/capture-cases/check_checker_lists.py
    {{ spikes_python }} spikes/capture-cases/make_delivered_cases.py --check
    {{ spikes_python }} spikes/capture-cases/check_pairs.py
    {{ spikes_python }} spikes/capture-cases/check_page_cases.py

# Check the Rust Avro decoder prototype, its own Cargo package outside the workspace in rust/:
# format, lint with any warning failing, then the tests.
[group('spikes')]
[working-directory('spikes/avro-decoder-rust')]
spikes-rust-check:
    cargo fmt -- --check
    cargo clippy --all-targets --locked -- -D warnings
    cargo test --locked

# Publish the .NET receive loops with native AOT on this system and check its warnings (decision
# 0018, check 1). The .github/workflows/native-aot.yml workflow runs it on Linux, Windows and macOS;
# it needs the system's C++ build tools, so spikes-check leaves it out.
[group('spikes')]
spikes-aot-check:
    {{ spikes_python }} spikes/aot-receive/check_aot.py

# Test the program that judges the records of decision 0018's checks 2 and 3; it reads files and nothing else.
[group('spikes')]
spikes-judge-test:
    {{ spikes_python }} -m unittest discover -s spikes/amqp/judge

# Test the recorders for decision 0018's checks 2 and 3 against a fake hub on loopback; no Azure. Linux with glibc
# only. The tests wait for real timeouts, so they take about three minutes.
[group('spikes')]
[linux]
spikes-recorders-test:
    dotnet test --project spikes/amqp/memory/tests -c Release --minimum-expected-tests 135

# Say that the recorders' tests don't run on this system, so that spikes-check can go on.
[group('spikes')]
[macos]
[windows]
spikes-recorders-test:
    @echo "Not run: the recorders of spike D need Linux with glibc."

# Check spike D's renewal run in Rust, its own Cargo package outside the workspace in rust/: format, lint with any
# warning failing, unit tests, then the program against the fake hub on loopback; no Azure.
[group('spikes')]
spikes-renew-rust-test:
    cargo fmt --manifest-path spikes/renew-rust/Cargo.toml -- --check
    cargo clippy --manifest-path spikes/renew-rust/Cargo.toml --all-targets --locked -- -D warnings
    cargo clippy --manifest-path spikes/renew-rust/Cargo.toml --all-targets --all-features --locked -- -D warnings
    cargo test --manifest-path spikes/renew-rust/Cargo.toml --locked
    cargo build --manifest-path spikes/renew-rust/Cargo.toml --target-dir spikes/renew-rust/target --features test-harness --locked
    dotnet test --project spikes/renew-rust/tests -c Release --minimum-expected-tests 22 --environment SPIKE_RUST_RENEW={{ quote(justfile_directory() / "spikes/renew-rust/target/debug/spike-renew" + if os_family() == "windows" { ".exe" } else { "" }) }}

# Build the load generator, a project outside the .NET solution, and run its tests, which use no network.
[group('spikes')]
spikes-load-generator-check:
    dotnet test --project spikes/load-generator/LoadGenerator.Tests -c Release --minimum-expected-tests 1

# Every spike check that is not in repo-check: what CI's spikes job runs.
[group('spikes')]
spikes-check: spikes-format-check spikes-build spikes-setup-check spikes-cases-check spikes-rust-check spikes-judge-test spikes-load-generator-check spikes-recorders-test spikes-renew-rust-test
