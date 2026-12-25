# Spike recipes: the lighter checks of spikes/README.md. The root justfile imports this file, and
# every recipe runs from the repository root unless it names another folder. The Python under
# spikes/ is linted by `just lint-python`, part of `just repo-check`; these recipes cover the C#,
# the Rust prototype, the shared Capture file cases, the tests of spike D's judge and recorders, the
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
# the samples, in testdata/samples/, are what their scripts make, that the stream cases have the right form, that the cases in testdata/names/ follow ITEM-23,
# and those in testdata/retry/ ITEM-24.
[group('spikes')]
spikes-cases-check:
    {{ spikes_python }} spikes/capture-cases/make_cases.py --check
    {{ spikes_python }} spikes/capture-cases/make_stream_cases.py --check
    {{ spikes_python }} spikes/capture-cases/make_sample_files.py --check
    {{ spikes_python }} spikes/capture-cases/check_name_cases.py
    {{ spikes_python }} spikes/capture-cases/check_retry_cases.py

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
spikes-recorders-test:
    dotnet test --project spikes/amqp/memory/tests -c Release --minimum-expected-tests 135

# Build the load generator, a project outside the .NET solution, and run its tests, which use no network.
[group('spikes')]
spikes-load-generator-check:
    dotnet test --project spikes/load-generator/LoadGenerator.Tests -c Release --minimum-expected-tests 1

# Every spike check that is not in repo-check: what CI's spikes job runs.
[group('spikes')]
spikes-check: spikes-format-check spikes-build spikes-setup-check spikes-cases-check spikes-rust-check spikes-judge-test spikes-load-generator-check spikes-recorders-test
