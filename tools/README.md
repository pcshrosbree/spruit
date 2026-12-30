# Tools

Developer tools for working on Spruit. Nine exist today:

- [`tasks.cs`](tasks.cs), the tasks that the `just` recipes run when one command is not enough:
  `coverage` (for `just dotnet-coverage`), `docs-build` (for `just docs-build`) and
  `forbidden-uses` (for `just dotnet-forbidden-uses`: that the build reports each use that a
  `BannedSymbols.txt` forbids, and a breach of each rule in its own list, which `.editorconfig`
  raises to errors for the .NET code). It is a C# file-based program, so it runs the same on Linux, macOS and Windows; `just` runs it with
  `dotnet run --file tools/tasks.cs -- <task>`.
- [`tool-advisories.cs`](tool-advisories.cs), which checks the .NET local tools pinned in the
  tool manifests against the [OSV](https://osv.dev) advisory database, for `just dotnet-audit`.
  NuGet audit, which runs during restore, does not look at tool manifests. It is a C#
  file-based program too.
- [`fuzz-dotnet.cs`](fuzz-dotnet.cs), which builds and runs the .NET fuzz targets on Linux, for
  `just dotnet-fuzz` (see [Fuzzing](../docs/contributing/dotnet.md#fuzzing)). It is a C#
  file-based program too.
- [`brand/check.py`](brand/check.py), which checks the brand assets in
  [`assets/`](../assets/README.md) (every file git tracks or would add, but its README and
  the manifest) against `assets/MANIFEST.tsv`, for `just repo-check`. Its tests are in
  [`brand/test_check.py`](brand/test_check.py). Where no `python3` command runs Python 3.9 or
  later, `just repo-check` skips both with a warning, and the two tools below with them; CI
  always runs them.
- [`brand/check_assets.py`](brand/check_assets.py), which checks what the brand assets contain,
  for `just repo-check`: their names; that every required file is there and every other file
  is one it allows; that SVGs carry no text, fonts, images, scripts, links outside the file or
  editor metadata, have the canvas their name gives, and use only the palette (apart from the
  contents of a clip path that nothing outside it draws); PNG sizes and transparent or opaque corners;
  and light and dark pairs. It never opens a symbolic link, or a file that is not a regular
  file, below the folder it checks. A failure listed in [`brand/known-failures.txt`](brand/known-failures.txt) is reported
  without failing the run, and a listed failure that no longer occurs fails it. Questions its
  rules do not settle are reported as doubts. It is adapted from the checks of
  [codicil](https://github.com/pcshrosbree/codicil); its tests are in
  [`brand/test_check_assets.py`](brand/test_check_assets.py).
- [`brand/pack_favicon.py`](brand/pack_favicon.py), which packs `assets/icon/favicon.ico` and
  `favicon-dark.ico` from the 16, 32 and 48 px icon PNGs, unchanged. `just repo-check` runs it
  with `--check`, which writes nothing and fails if either `.ico` differs from what it would
  pack. It refuses a source or an output that is a symbolic link or not a regular file. Its tests
  are in [`brand/test_pack_favicon.py`](brand/test_pack_favicon.py).
- [`markdownlint/`](markdownlint/package.json), the `markdownlint-cli` that CI's Lint job runs.
  `package.json` pins its version and `package-lock.json` pins its whole dependency tree, with a
  checksum for each package; CI installs it with `npm ci --ignore-scripts`, and Dependabot keeps
  `markdownlint-cli` current. On your own machine, `just repo-check` uses whichever `markdownlint` is on your
  `PATH`.
- [`models/check.py`](models/check.py), which runs the cases of a model in `spec/models/` with TLC, the
  model checker of TLA+, and compares each result with what the case expects. It needs Java. It is run by hand, on your own
  machine ([how to](../spec/models/retry.md#run-it-yourself)) or on GitHub
  ([how to](../spec/models/retry.md#run-it-on-github)). Its tests are in
  [`models/test_check.py`](models/test_check.py); they need no Java.
  `just repo-check` runs them with Python 3.9 or later. Without it, the check skips the tests with a warning on your machine and fails in CI.
- [`githooks/test_hooks.py`](githooks/test_hooks.py), the tests of the [git hooks](../docs/contributing/git-workflow.md#git-hooks).
  git runs both hooks in a scratch repository, with stand-ins for `just` and the check script that only note how
  they were called. `just repo-check` runs them with Python 3.9 or later.

Three more are planned:

- **Capture inspector.** Prints the header, codec and records of a Capture blob.
- **Event generator.** Sends events to a test hub for the spikes (the project's first short
  experiments) and the end-to-end tests.
- **Benchmark harness.** Reports throughput, in MB/s and events/s, for Capture blob reads, for
  AMQP reads, and for the merge of a partition group's streams into one.
