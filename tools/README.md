# Tools

Developer tools for working on Spruit. Three exist today:

- [`tasks.cs`](tasks.cs), the tasks that the `just` recipes run when one command is not enough:
  `coverage` (for `just dotnet-coverage`) and `docs-build` (for `just docs-build`). It is a C#
  file-based program, so it runs the same on Linux, macOS and Windows; `just` runs it with
  `dotnet run --file tools/tasks.cs -- <task>`.
- [`tool-advisories.cs`](tool-advisories.cs), which checks the .NET local tools pinned in the
  tool manifests against the [OSV](https://osv.dev) advisory database, for `just dotnet-audit`.
  NuGet audit, which runs during restore, does not look at tool manifests. It is a C#
  file-based program too.
- [`brand/import.py`](brand/import.py), which imports the brand assets into
  [`docs/brand/`](../docs/brand/README.md). Only maintainers run it.

Three more are planned:

- **Capture inspector.** Prints the header, codec and records of a Capture blob.
- **Event generator.** Sends events to a test hub for the spikes (the project's first short
  experiments) and the end-to-end tests.
- **Benchmark harness.** Reports throughput, in MB/s and events/s, for Capture blob reads, for
  AMQP reads, and for the merge of a partition group's streams into one.
