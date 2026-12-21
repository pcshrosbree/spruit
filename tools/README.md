# Tools

Developer tools for working on Spruit. Four exist today:

- [`tasks.cs`](tasks.cs), the tasks that the `just` recipes run when one command is not enough:
  `coverage` (for `just dotnet-coverage`) and `docs-build` (for `just docs-build`). It is a C#
  file-based program, so it runs the same on Linux, macOS and Windows; `just` runs it with
  `dotnet run --file tools/tasks.cs -- <task>`.
- [`tool-advisories.cs`](tool-advisories.cs), which checks the .NET local tools pinned in the
  tool manifests against the [OSV](https://osv.dev) advisory database, for `just dotnet-audit`.
  NuGet audit, which runs during restore, does not look at tool manifests. It is a C#
  file-based program too.
- [`brand/check.py`](brand/check.py), which checks the brand assets in
  [`docs/brand/`](../docs/brand/README.md) (every file git tracks or would add, but its README and
  the manifest) against `docs/brand/MANIFEST.tsv`, for `just repo-check`. Its tests are in
  [`brand/test_check.py`](brand/test_check.py). Where no `python3` command runs Python 3.9 or
  later, `just repo-check` skips both with a warning; CI always runs them.
- [`markdownlint/`](markdownlint/package.json), the `markdownlint-cli` that CI's Lint job runs.
  `package.json` pins its version and `package-lock.json` pins its whole dependency tree, with a
  checksum for each package; CI installs it with `npm ci --ignore-scripts`, and Dependabot keeps
  `markdownlint-cli` current. On your own machine, `just repo-check` uses whichever `markdownlint` is on your
  `PATH`.

Three more are planned:

- **Capture inspector.** Prints the header, codec and records of a Capture blob.
- **Event generator.** Sends events to a test hub for the spikes (the project's first short
  experiments) and the end-to-end tests.
- **Benchmark harness.** Reports throughput, in MB/s and events/s, for Capture blob reads, for
  AMQP reads, and for the merge of a partition group's streams into one.
