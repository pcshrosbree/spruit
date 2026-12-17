# Testing

> **TL;DR:** Unit tests sit beside the code, integration tests in each crate's `tests/` and
> each project's `.Tests` project. Golden inputs and expected outputs in `testdata/` are
> shared, and both implementations must produce identical results from them. Every new test
> must be seen to fail. Coverage is measured and reported, not gated.

## Commands

```sh
just rust-test       # Rust: nextest, then the doctests
just dotnet-test     # .NET: every test project, on net10.0 and net11.0
just rust-coverage   # Rust coverage report (cargo-llvm-cov)
just dotnet-coverage # .NET coverage report (coverlet and ReportGenerator)
just check           # everything CI checks
```

Extra arguments to `just rust-test` go to nextest, for example
`just rust-test --profile ci` (run every test even after a failure) or a test-name filter.
For .NET, `just dotnet-test-method` and `just dotnet-test-class` run a subset; see the
[.NET guide](dotnet.md).

## Where tests live

| Kind | Rust | .NET |
| --- | --- | --- |
| Unit tests | In the same file as the code, in a `#[cfg(test)] mod tests` | In `dotnet/tests/<Project>.Tests`, one test project per library |
| Integration tests | `rust/crates/<crate>/tests/` | The same `.Tests` projects, in their own folders or classes |
| Doc examples | Doctests in `///` comments, run by `just rust-test` | XML-doc examples are not compiled; keep them short and correct |
| Shared golden data | `testdata/` | `testdata/` |

Rust tests run under [cargo-nextest](https://nexte.st/); doctests run separately because
nextest does not run them. .NET tests use xUnit v3 on Microsoft.Testing.Platform, with
Shouldly assertions in C# and Unquote in F#. The [Rust](rust.md) and [.NET](dotnet.md) guides
hold each language's details.

## What to test

- New and changed behaviour comes with tests in the same pull request. A bug fix comes with a
  test that failed before the fix.
- **A test must be able to fail.** Before you rely on a new test, break the code it guards
  (delete the check, invert the condition) and watch the test fail. A test that cannot fail
  proves nothing. [cargo-mutants](https://mutants.rs/) automates this for Rust.
- Give each test case one reason to fail. An input that breaks several rules at once still
  fails when one of those checks is removed, so it cannot show that each check works.
- Use property tests for invariants: [`proptest`](https://proptest-rs.github.io/proptest/) in
  Rust and [CsCheck](https://github.com/AnthonyLloyd/CsCheck) in C# and F#.
- Tests do not need Azure or the network; the few that do are opt-in (see
  [Live tests](#live-tests)). Tests do not depend on timing either: no sleeps aimed at a race
  window. Control time and ordering through the code under test instead.

### Documenting property tests

Every property test states three things in its doc comment, so a reader can judge what it
covers:

1. **What this proves:** the invariant, and why it matters.
2. **Why random inputs matter:** what random generation finds that hand-picked cases miss.
3. **Parameters:** what each generated value is and what range it covers.

```rust
proptest! {
    /// Merging partitions never reorders events within one partition.
    ///
    /// **What this proves:** the merge keeps each partition's sequence numbers in order,
    /// whatever the interleaving of arrivals.
    ///
    /// **Why random inputs matter:** hand-written cases use a few tidy interleavings;
    /// random arrival orders find the ones where two partitions share a timestamp.
    ///
    /// **Parameters:** `arrivals`: up to 64 events over 1 to 4 partitions, in a random
    /// arrival order.
    #[test]
    fn merge_preserves_partition_order(arrivals in arb_arrivals(64, 4)) {
        // ...
    }
}
```

In C# and F#, put the same three paragraphs in the test's XML doc comment, inside
`<remarks>`, each as a `<para>` that starts with the bold label.

## Shared golden data and cross-implementation tests

Spruit has two implementations of one specification, in [`spec/`](../../spec/README.md). The
shared tests keep them identical.

- **Golden data.** `testdata/` holds small, real Capture blobs and recorded AMQP messages for
  the same ranges, with the expected output for each. These files are the source of truth for
  both implementations. When you add a file, record in the
  [testdata README](../../testdata/README.md) where it came from and how it was made.
- **Cross-implementation tests.** The .NET and Rust readers must produce identical item
  streams from the same golden inputs. Each implementation's tests compare its output with
  the expected output in `testdata/`, so both are held to the same result. CI runs both
  languages' tests on every change to `spec/` or `testdata/`.
- **Differential fidelity.** Reading the same range from Capture blobs and from the live hub
  must give identical events, field by field. Recorded inputs make this repeatable without
  Azure.
- **Deterministic merge.** Property tests vary arrival timing and source mode and check that
  the merged output is identical every time.
- **Fault injection.** Tests cover sequence holes, missing and late blobs, retention expiry at
  the seam, throttling, disconnects, storage errors, archive-tier blobs, schema mismatches and
  a source that flaps between modes.
- **Fakes.** In-memory blob and AMQP sources stand behind the internal transport interfaces,
  so most tests run without Azure. [Azurite](https://github.com/Azure/Azurite) covers blob
  storage locally.

Rules for golden data:

- Keep files small: just enough events to show the behaviour under test.
- Never commit secrets or private data. Remove connection strings, keys, SAS tokens, account
  and namespace names, and any real payloads before a file is added.
- Change an expected output only with the spec change or bug fix that explains it, in the same
  pull request, and update both implementations there.
- Binary files (`.avro`, `.bin`) are stored byte for byte; [`.gitattributes`](../../.gitattributes)
  stops git from converting them.

## Live tests

Tests that need a real Event Hubs namespace or storage account are opt-in. They are skipped
unless their configuration is supplied through environment variables, and CI does not run
them on pull requests, because CI holds no Azure credentials. A live test says in its doc
comment which variables it needs.

## Flaky tests

A test that sometimes fails without a code change is a bug. Do not retry it, mark it ignored or
filter it out to get a green run. Open an issue with the failing output; if the test must be
disabled while the issue is fixed, the skip names the issue, and the pull request that adds the
skip says so. Nextest is configured with no retries, and CI retries nothing.

## Coverage

- Rust coverage comes from [cargo-llvm-cov](https://github.com/taiki-e/cargo-llvm-cov) over the
  nextest run (doctests are not measured). `just rust-coverage` writes an HTML report to
  `rust/target/llvm-cov/html/` and an LCOV file beside it.
- .NET coverage comes from coverlet on Microsoft.Testing.Platform, merged across both target
  frameworks by ReportGenerator. `just dotnet-coverage` writes the report to
  `dotnet/TestResults/coverage-report/`.
- CI runs both on every change to code and uploads the reports as the `coverage` artifact. The
  .NET summary also appears on the run's summary page.
- There is no coverage threshold. Coverage shows what no test runs; it does not show that the
  tests that run are good. Review uncovered lines in the code you change, and add tests where
  they matter.

## Benchmarks and models

- Benchmarks report MB/s and events/s per source and for the merge. They are measurements, not
  tests: they do not run in CI, and a result quoted in a pull request names the machine and the
  command.
- The seam protocol and the ownership and fencing protocol are small enough to model, for
  example in TLA+. A model, once added, lives beside the specification it checks.
