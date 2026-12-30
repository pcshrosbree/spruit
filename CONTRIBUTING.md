# Contributing to Spruit

> *Open an issue before a feature or a large change. Install the required tools listed
> under [Setting up](#setting-up), run `just hooks-install`, and run the checks for what you changed before you push:
> `just check`, or `just rust-check` or `just dotnet-check` with one language's tools.
> Commits follow Conventional Commits. Unless you state otherwise, contributions to `dotnet/`
> are licensed under MIT, and contributions anywhere else under MIT OR Apache-2.0; a change to
> third-party material keeps that material's licence.*

Thank you for your interest in Spruit. This page covers what you need to get started; the
guides in [`docs/contributing/`](docs/contributing/) hold the detail.

## Code of conduct and security

This project follows the [Contributor Covenant Code of Conduct](CODE_OF_CONDUCT.md). By
taking part you agree to uphold it.

Do not report security vulnerabilities in public issues or pull requests. Follow the
[security policy](SECURITY.md) instead.

## Before you start

- **Reporting a bug or a documentation problem, or asking a question:** search the existing
  issues first. If none covers it, open an issue with the matching template.
- **Features and larger changes:** open an issue to discuss the idea before you write code.
  Spruit is at an early stage, and much of its design is still being decided. A change that
  makes a design decision needs a [decision record](docs/decisions/README.md).
- **Small fixes** (typos, broken links, or a fix for an obvious bug, with a test) can go
  straight to a pull request.
- **Looking for something to work on:** to find work that needs no Azure account, look at the
  issues labelled [`help wanted`](https://github.com/pcshrosbree/spruit/labels/help%20wanted).

## Setting up

Fork the repository and clone your fork. If you are a maintainer, you can clone the repository
itself. Install only what the work you plan needs.

- **Everyone:** git, and [`just`](https://just.systems/) 1.38.0 or later, which runs the
  builds, tests and checks. On Windows, also PowerShell 7 (`pwsh` on `PATH`) and Git for Windows.
- **Rust:** the Rust toolchain named in [`rust-toolchain.toml`](rust-toolchain.toml), installed
  through [rustup](https://rustup.rs/), which reads that file, plus
  [`cargo-nextest`](https://nexte.st/) and [`cargo-deny`](https://embarkstudios.github.io/cargo-deny/).
  On Linux and macOS, also a C compiler, for the encryption that reading from storage brings.
  Run `just rust-check`.
- **.NET:** the .NET SDK version named in [`global.json`](global.json), and the .NET 10 runtime,
  because the tests also run on `net10.0`. Run `just dotnet-check`.
- **Both languages:** everything above. Run `just check`.
- **Spikes:** experiments against the real service, in [`spikes/`](spikes/README.md), with
  lighter checks and their own requirements; that page says what each needs. Run
  `just lint-python spikes-check`.
- **The documentation site:** the .NET SDK, the .NET 10 runtime and the Rust toolchain, Node 22
  or later, and Chrome
  or Chromium; [the site's guide](docs/site/README.md) says which recipe needs which. Run
  `just docs-check`.

The repository checks use [`typos`](https://github.com/crate-ci/typos),
[`markdownlint-cli`](https://github.com/igorshubovych/markdownlint-cli),
[`shellcheck`](https://www.shellcheck.net/), [`ruff`](https://docs.astral.sh/ruff/) (for the
Python under `spikes/` only), [`actionlint`](https://github.com/rhysd/actionlint)
and [`lychee`](https://lychee.cli.rs/). CI runs them all. On your machine, `just repo-check`,
the `just lint-*` recipes, `just links` and the git hooks skip a missing tool with a warning.
They need a git clone, because they take their file lists from git.

On Linux and macOS, `just` runs the recipes with Bash, which both systems have. On Windows it
runs them in PowerShell 7, and you need no Bash: the repository checks and the git hooks are
`sh` scripts, which Git for Windows runs with its own shell, and `just dotnet-coverage` and
`just docs-build` run [`tools/tasks.cs`](tools/tasks.cs), a C# program that the .NET SDK runs.
PowerShell reports any failing command's exit code as 1, so on Windows a failing recipe exits
with 1 rather than with the tool's own code.

Then turn on the git hooks, which run the fast checks when you commit and the tests when you
push. The hooks run from whichever branch is checked out, and a branch can add a hook that
runs during the checkout itself. So before you check out a branch you do not trust, turn
them off with `git config --unset core.hooksPath`, read its `.githooks/`, and turn them back
on with `just hooks-install`:

```sh
just hooks-install
```

## Everyday commands

```sh
just check          # repo-check, rust-check and dotnet-check, in that order
just rust-check     # Rust: format, clippy, forbidden calls, tests, the comparisons with Apache Avro, docs, cargo deny
just dotnet-check   # .NET: format, build, forbidden uses, tests on every target framework
just repo-check     # spelling, Markdown, shell scripts, the spikes' Python, C# suppressions, workflows, the git hooks' tests
just links          # local links and anchors in Markdown
just docs-check     # the documentation site: tests, build and a check in Chrome
just --list         # every recipe
```

CI runs the same recipes. `just check` runs `repo-check`, `rust-check` and `dotnet-check` on
your machine, and nothing else. CI also runs:

- `just links`, on every change;
- the documentation site's checks (`just docs-test`, `just docs-build` and the check in
  Chrome), when a change touches `docs/`, `spec/` or the code the API reference is built from;
- the coverage reports and CodeQL code scanning;
- the Rust unit and integration tests in an optimised build with overflow checks too
  (`just rust-test-release`), on Linux;
- the check that the log of Microsoft's library for storage has no token (`just rust-storage-log`), on Linux;
- the fuzz targets over fixed inputs (`just rust-fuzz-seeds` and `just dotnet-fuzz-seeds`), on Linux;
- the dependencies of the samples that the documentation compares with Apache's Avro library
  (`just rust-samples-deny`), when a change touches Rust, `spec/` or `testdata/`;
- the Rust and .NET jobs, the repository checks with `just links`, and the documentation site's
  tests and build, on Windows and macOS as well as Linux; on Windows, also the `pre-commit` hook;
- the spikes' C# checks (`just spikes-check`), when a change touches `spikes/`;
- any check that `just check` skipped locally because its tool is missing.

So run `just links` too before you push, `just rust-test-release` when you change Rust arithmetic
or a Rust hot path, and `just docs-check` when you change the documentation; it needs Node and
Chrome.

## Making a change

1. Create a branch from `main`.
2. Make the change, with tests. If you change a rule in `spec/` or a golden case in `testdata/`, make
   the changes needed in every implementation that already has the behaviour, in the same pull
   request; it is squash-merged, so all of it lands in one commit. Rules and golden data for behaviour that neither language
   has yet may land before the code
   ([decision 0068](docs/decisions/0068-the-reader-is-built-part-by-part.md)). If both
   implementations need the change and you work in
   only one language, open the pull request as a draft with your implementation and say so in
   its description; a maintainer or another contributor adds the other implementation to the
   same pull request before it leaves draft ([decision 0020](docs/decisions/0020-conventions-signing-and-one-language-changes.md));
   from a fork, keep GitHub's "Allow edits by maintainers" on, so that a maintainer can add it.
   Without the other language's tools, the pre-push hook fails on any change to `spec/` or `testdata/`; push with
   `--no-verify` and let CI run those checks ([git hooks](docs/contributing/git-workflow.md#git-hooks)).
3. Commit with a [Conventional Commits](https://www.conventionalcommits.org/) message.
4. Run `just check`, or with one language's tools `just rust-check` or `just dotnet-check`
   (CI runs the rest), then push and open a pull request. Fill in the template and link the issue, if there is one.
   If you are an outside contributor, CI on a pull request from your fork waits until a maintainer
   approves its workflow runs, even if you have had commits merged here before. You need do
   nothing, and the wait is not a failure.
5. A maintainer reviews every pull request and merges the ones accepted. GitHub's ruleset on
   `main` requires a pull request for every change, passing [required checks](docs/contributing/git-workflow.md#pull-requests),
   and squash merges, and blocks force pushes and deleting the branch. It does not require an approving review.

**Change log.** Say in your pull request whether it changes Spruit's behaviour, and whether the
change is breaking. A change is breaking if code that built and ran against the last release now
fails to compile, throws, or gives a different result with no error. A fix is not breaking if it
corrects a case that used to throw or give a wrong result. A newer oldest .NET or Rust version does not
count as breaking either, but only a minor or major version may bring one
([decision 0102](docs/decisions/0102-which-versions-get-fixes.md)).

You do not need to edit the change logs ([`dotnet/CHANGELOG.md`](dotnet/CHANGELOG.md) for the
NuGet packages, and a `CHANGELOG.md` beside each Rust crate). The maintainer adds each entry, and
a separate pull request brings the change logs up to date before each release.

## AI-assisted contributions

You answer for what you submit, however it was made, including its licence and where it came
from. You need not say whether you used an AI tool. Commits and pull requests carry no
"generated by" notes and no `Co-Authored-By` trailers. Coding agents working in this
repository follow [AGENTS.md](AGENTS.md).

## Guides

| Guide | Covers |
| --- | --- |
| [Git workflow](docs/contributing/git-workflow.md) | Branches, commits, signing, hooks, pull requests, CI |
| [Testing](docs/contributing/testing.md) | Test layout, golden data, cross-implementation tests, coverage |
| [Documentation](docs/contributing/documentation.md) | Writing conventions, API docs, the documentation site, decision records |
| [Rust](docs/contributing/rust.md) | Rust coding conventions |
| [.NET](docs/contributing/dotnet.md) | C# and F# coding conventions |
| [Azure](docs/contributing/azure.md) | Who needs Azure, what to install, signing in, and where the spikes' set-up is |

## Licensing of contributions

Spruit's licence depends on the area of the repository, as set out in
[decision 0003](docs/decisions/0003-licensing.md):

- **`dotnet/`** is licensed under the [MIT licence](dotnet/LICENSE). Unless you explicitly state
  otherwise, any contribution intentionally submitted for inclusion in `dotnet/` by you shall be
  licensed under the MIT licence, without any additional terms or conditions. A contribution
  here is any work of authorship, including changes and additions to existing work, that its
  copyright owner, or someone authorised to submit it on the owner's behalf, intentionally
  submits for inclusion in `dotnet/`.
- **Everything else** (`rust/`, `spec/`, `testdata/`, `spikes/`, `tools/`, `docs/`, CI and
  scripts) is licensed under either the [Apache License, Version 2.0](LICENSE-APACHE) or the
  [MIT licence](LICENSE-MIT), at your option. Unless you explicitly state otherwise, any
  contribution intentionally submitted for inclusion in the work by you, as defined in the
  Apache-2.0 license, shall be dual licensed as above, without any additional terms or
  conditions.
- **Third-party material** keeps its own licence: the IBM Plex fonts in
  [`docs/site/template/public/fonts/`](docs/site/template/public/fonts/) are under the SIL Open
  Font License 1.1, and [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md), adapted from the Contributor
  Covenant 2.1, is under CC BY 4.0. The deflate decompressor adapted from miniz_oxide is under
  MIT OR Apache-2.0, with
  [its notices](rust/crates/spruit-eventhubs/THIRD-PARTY-NOTICES.md). A change to third-party material keeps that material's
  licence and is not covered by the grants above.
- **Code adapted from elsewhere.** Before you bring in code from another project, check that its
  licence allows it in the area it goes into ([decision 0003](docs/decisions/0003-licensing.md)).
  Keep every notice its licence requires you to keep (copyright, patent, trademark and
  attribution notices) and a copy of its licence, and mark what you changed.
- **Code moving out of `dotnet/`.** Contributions to `dotnet/` are licensed under MIT only.
  Before code from `dotnet/` moves into `rust/` or another area licensed under MIT OR Apache-2.0,
  every part of it that is not already licensed under Apache-2.0, later changes included, must
  be licensed under Apache-2.0 as well by whoever holds its rights (usually its authors).
