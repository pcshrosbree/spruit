# Testing

> *In Rust, unit tests sit beside the code and integration tests in each crate's
> `tests/`; in .NET, both go in each library's `.Tests` project. Golden inputs and expected
> outputs in `testdata/` are shared, and both implementations must produce identical results
> from them, except where the specification states a freedom. Every new test must be seen to fail when the code it guards is broken. Coverage is measured and reported, with no threshold. On Windows and macOS the .NET tests run
> through the coverage task, so there a failure to collect coverage fails CI.*

## Commands

```sh
just rust-test       # Rust: nextest, then the doctests
just rust-test-release # Rust: the unit and integration tests, optimised and with overflow checks
just rust-without-storage # Rust: clippy and the tests of spruit-eventhubs without its feature `storage`
just rust-without-numbering # Rust: clippy and the tests of spruit-envelopes without its feature `numbering`
just rust-storage-log # Rust, on Linux and macOS: no token in the log of Microsoft's library for storage, with its feature `debug`
just dotnet-test     # .NET: the test projects in dotnet/Spruit.slnx, on net10.0 and net11.0
just docs-test       # the documentation site's tests (docs/site/Spruit.Docs.Tests)
just rust-coverage   # Rust coverage report (cargo-llvm-cov)
just dotnet-coverage # .NET coverage report (coverlet and ReportGenerator)
just check           # repo-check, rust-check and dotnet-check
```

`just check` does not run everything CI runs: CI also checks links, the documentation site and
coverage, runs CodeQL, runs the optimised Rust tests, and runs the tests on Windows and macOS. See
[CONTRIBUTING.md](../../CONTRIBUTING.md#everyday-commands).

Extra arguments to `just rust-test` go to nextest. For example, `just rust-test --profile ci`
makes nextest run every test even after a failure, and `just rust-test <name>` makes it run only
the tests whose names match.
For .NET, `just dotnet-test-method` and `just dotnet-test-class` run a subset; see the
[.NET guide](dotnet.md).

## Where tests live

| Kind | Rust | .NET |
| --- | --- | --- |
| Unit tests | In the same file as the code, in a `#[cfg(test)] mod tests`, or in a sibling file for a large module | In `dotnet/tests/<Project>.Tests`, one test project per library |
| Integration tests | `rust/crates/<crate>/tests/` | The same `.Tests` projects, in their own folders or classes |
| Doc examples | Doctests in `///` comments, run by `just rust-test` | XML-doc examples are not compiled; keep them short and correct |
| Shared golden data | `testdata/` | `testdata/` |

Rust tests run under [cargo-nextest](https://nexte.st/); doctests run separately because
nextest does not run them. The check of the [forbidden calls](rust.md#forbidden-calls) is a crate of
its own, outside the workspace, with its own recipe. .NET tests use xUnit v3 on Microsoft.Testing.Platform, with
Shouldly assertions in C# and Unquote in F#. The [Rust](rust.md) and [.NET](dotnet.md) guides
hold each language's details.

## What to test

- New and changed behaviour comes with tests in the same pull request. A bug fix comes with a
  test that failed before the fix.
- **A test must be able to fail.** Before you rely on a new test, break the code it guards
  (delete the check, invert the condition) and watch the test fail. In these guides a *guard*
  is a check in the code that rejects or handles one kind of input or state, such as a bounds
  check, a validation or a limit; it is unrelated to Rust's lock guard, the value that holds a
  lock. A test that cannot fail
  proves nothing. [cargo-mutants](https://mutants.rs/) automates this for Rust.
- Give each test case one reason to fail. If an input breaks several rules at once, removing
  the check under test still leaves another check to reject it. The test passes anyway, so it
  cannot show that the check under test works.
- **A test that runs git clears every inherited `GIT_*` variable and works in a scratch
  repository,** never in the checkout. Tests launched by hooks or shell aliases, including the
  one behind `just repo-check`, can inherit repository settings such as `GIT_DIR` and
  `GIT_INDEX_FILE`. Git commands in the test, even in a temporary folder, can then act on the
  contributor's clone. Clear these variables for the git commands that the code under test runs
  as well.
  `scratch_env` in [`tools/brand/test_check.py`](../../tools/brand/test_check.py) shows one way.
- Use property tests for invariants: [`proptest`](https://proptest-rs.github.io/proptest/) in
  Rust and [CsCheck](https://github.com/AnthonyLloyd/CsCheck) in C# and F#.
- Tests run without Azure or the network, except the few opt-in live tests (see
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

> **Status:** in part planned. Both libraries already share
> [a specification](../../spec/capture-file.md) of Capture files, and the files in
> [`testdata/capture/`](../../testdata/capture/README.md),
> [`testdata/stream/`](../../testdata/stream/README.md) and
> [`testdata/partition/`](../../testdata/partition/README.md). Their tests compare the results
> with what those files expect. Almost all of these files are made up. Both also run the small lists in
> [`testdata/partition-lists/`](../../testdata/partition-lists/README.md), whose streams a function works out from the rules. Both run `lists.jsonl`, and only .NET runs `failed-requests.jsonl`. No library runs `failed-blocks.jsonl` yet. The first cases for the live hub are in
> [`testdata/live/`](../../testdata/live/README.md). The tests of both libraries read each message of these cases. In both, tests with a stand-in for the hub also run whole streams.
> Both libraries run all the cases that need the hub alone.
> Of the cases that read files first, .NET runs all but seven: two need a gap item inside a file; in three the hub brings nothing after Capture has stalled, where .NET's read still ends with an error; and in two both sources hold the event at the start's offset, where .NET's read still goes on in the hub. Rust runs those that start at the earliest event, at or after a sequence number or an offset, or from the event of a checkpoint, without the seven in which a live read looks into the files, and without three that need a gap item for a known event that the files don't bring.
> [`testdata/pairs/`](../../testdata/pairs/README.md) has 59 recorded events, each as a message and in one of Capture's files. Both libraries read both.
> Both libraries still need tests of the other switches and of merging partitions.

The .NET and Rust implementations share one specification, in
[`spec/`](../../spec/README.md), as far as it is written. The shared tests check that both follow the same rules.

- **Golden data.** `testdata/` holds small Capture blobs, some real ones among them, and the first recorded AMQP messages,
  with blobs that have the same events, and the expected output for each. These files are the source of
  truth for both implementations. When you add a file, record in the
  [testdata README](../../testdata/README.md) where it came from and how it was made.
- **Cross-implementation tests.** The .NET and Rust implementations must produce identical item
  streams from the same golden inputs, except where the specification states a freedom, such as
  where an event batch ends, or, in a merged stream, the order across sources of some mode changes
  and gap items ([the merge rules](../../spec/merge.md#golden-merge-cases)). Each implementation's tests compare its output with
  the expected output in `testdata/`, so both are held to the same result. CI runs both
  languages' tests on every change to `spec/` or `testdata/`.
- **Differential fidelity.** Reading the same range from Capture blobs and from the live hub
  must give events with the same common view, for the values that decisions
  [0019](../decisions/0019-event-fidelity-across-capture-and-the-hub.md) and
  [0045](../decisions/0045-the-event-model.md) cover, apart from the exception in
  [EVENT-13](../../spec/event-model.md#what-cannot-be-kept). Recorded inputs make this repeatable
  without Azure.
- **Deterministic merge.** Property tests vary arrival timing and source mode (files or live)
  and check that, under the Wait stall policy, the merged events come in the same order every
  time, with common views that match as in the rule above. Each event's origin flag and native
  view, mode-change items, runs that carry on through a stall and runs that end with an error are
  checked separately.
- **Fault injection.** Tests cover sequence holes, missing and late blobs, retention expiry at
  the seam (the switch between files and live), throttling, disconnects, storage errors,
  archive-tier blobs, schema mismatches, a source that switches repeatedly between modes, and a
  live link that stalls while Capture keeps writing.
- **Fakes.** Both libraries have an in-memory hub for their tests, behind an internal interface to the hub. An in-memory
  blob store is planned. The storage tests of both libraries use a small local server of their own.
  [Azurite](https://github.com/Azure/Azurite) is not used so far.

Rules for golden data:

- Keep files small: just enough events to show the behaviour under test.
- Never commit secrets or private data. Remove connection strings, keys, SAS tokens, account
  and namespace names, and any real payloads before a file is added.
- Change an expected output only together with the spec change or bug fix that explains it, or to
  correct it against a rule that has not changed; then name the rule. In the same pull request, make the
  changes needed in every implementation that already has the behaviour
  ([decision 0068](../decisions/0068-the-reader-is-built-part-by-part.md)).
- Binary files (`.avro`, `.bin`) are stored byte for byte; [`.gitattributes`](../../.gitattributes)
  stops git from converting them.

## Live tests

There are no live tests yet. Tests that need a real Event Hubs namespace or storage account are opt-in. They are skipped
unless their configuration is supplied through environment variables, and CI does not run
them on pull requests, because CI holds no Azure credentials. A live test says in its doc
comment which variables it needs.

## Runs against Azure

A run is an experiment that asks what the service does, such as those in
[the spikes' results](../../spikes/results/). It is planned and judged by these rules:

- **Write down the expected results, and the rules for judging them, before the first event is
  sent.** A rule chosen after the results are known bends towards them.
- **When the run is about Capture, send ordinary events as well as the unusual ones,** on the same
  partitions, and send some of them last. If Capture stores a later one, it has written past the
  unusual event. If it does not, record how long the run watched: Capture may only be slow.
- **When the question is what an event looks like, read it with two AMQP libraries, and any Capture
  files with two separately written decoders.** With only one, its own fault could be taken for
  the service's behaviour.
- **Put one wrong expectation in on purpose,** in a comparison of its own, and check that it is
  reported. A comparison that cannot fail shows nothing.
- **Send each event once,** and turn off a client's automatic retries, unless sending again is what
  the run is about. A second copy could be taken for something that the service did.

## Flaky tests

A test that sometimes fails without a code change is a bug. Do not retry it, skip it, mark it
ignored or filter it out to get a green run. Open an issue with the failing output, and fix the
test or the code it tests. A test is skipped only when an environmental precondition it needs
is not met, such as the configuration of a [live test](#live-tests). Nextest is configured with
no retries, and CI retries nothing.

## Coverage

- Rust coverage comes from [cargo-llvm-cov](https://github.com/taiki-e/cargo-llvm-cov) over the
  nextest run (doctests are not measured). `just rust-coverage` writes an HTML report to
  `rust/target/llvm-cov/html/`, and an LCOV file and a text summary beside it.
- .NET coverage comes from coverlet on Microsoft.Testing.Platform, merged across both target
  frameworks by ReportGenerator. `just dotnet-coverage` writes the report to
  `dotnet/TestResults/coverage-report/`.
- CI runs the Rust report when a change touches Rust, and the .NET report when it touches .NET,
  using the same path rules as the test jobs; a change to `spec/` or `testdata/` runs both. It
  uploads the reports as the `coverage` artifact. The summary of each report also appears on the
  run's summary page.
- There is no coverage threshold. Coverage shows which code no test runs. It does not show
  whether the tests that do run check the right things. Review uncovered lines in the code you change, and add tests where
  they matter.

## Benchmarks and models

- There are no benchmarks yet. They are to report MB/s and events/s per source and for the merge. They are measurements, not
  tests. They do not run in CI, and a result quoted in a pull request names the machine and the
  command.
- The seam protocol and the ownership and fencing protocol are small enough to model, for
  example in TLA+. A model lives beside the specification it checks, in `spec/models/`. There are
  [a model of the merge rules](../../spec/models/merge.md) and
  [a model of the retry rules](../../spec/models/retry.md), which also says how to run them.
