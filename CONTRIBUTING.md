# Contributing to Spruit

> **TL;DR:** Open an issue before a large change. Install the .NET SDK, the Rust toolchain
> and `just`, run `just hooks-install`, and run `just check` before you push. Commits follow
> Conventional Commits. Contributions to `dotnet/` are accepted under MIT; contributions
> anywhere else under MIT OR Apache-2.0.

Thank you for your interest in Spruit. This page covers what you need to get started; the
guides in [`docs/contributing/`](docs/contributing/) hold the detail.

## Code of conduct and security

This project follows the [Contributor Covenant Code of Conduct](CODE_OF_CONDUCT.md). By
taking part you agree to uphold it.

Do not report security vulnerabilities in public issues or pull requests. Follow the
[security policy](SECURITY.md) instead.

## Before you start

- **Bugs, questions and documentation problems:** open an issue with the matching template.
  Search the existing issues first.
- **Features and larger changes:** open an issue to discuss the idea before you write code.
  Spruit is at an early stage and much of its design is still being decided; a change that
  makes a design decision needs a [decision record](docs/decisions/README.md).
- **Small fixes** (typos, broken links, an obvious bug with a test) can go straight to a pull
  request.

## Setting up

You need:

- the .NET SDK version named in [`global.json`](global.json);
- the Rust toolchain named in [`rust-toolchain.toml`](rust-toolchain.toml), installed through
  [rustup](https://rustup.rs/), which reads that file;
- [`just`](https://just.systems/), which runs every build, test and check;
- [`cargo-nextest`](https://nexte.st/) and [`cargo-deny`](https://embarkstudios.github.io/cargo-deny/)
  for the Rust checks.

The repository checks also use [`typos`](https://github.com/crate-ci/typos),
[`markdownlint-cli`](https://github.com/igorshubovych/markdownlint-cli),
[`shellcheck`](https://www.shellcheck.net/), [`actionlint`](https://github.com/rhysd/actionlint)
and [`lychee`](https://lychee.cli.rs/). Locally, a missing one is skipped with a warning; CI
runs them all.

Then turn on the git hooks, which run the fast checks when you commit and the tests when you
push:

```sh
just hooks-install
```

## Everyday commands

```sh
just check          # everything: repository lint, Rust and .NET checks
just rust-check     # Rust: format, clippy, tests, docs, cargo deny
just dotnet-check   # .NET: format, build, tests on every target framework
just repo-check     # spelling, Markdown, shell scripts, workflows
just links          # local links and anchors in Markdown
just docs-check     # the documentation site: tests, build and a check in Chrome
just --list         # every recipe
```

CI runs the same recipes, so a green `just check` on your machine predicts a green CI run.
`just check` leaves out `docs-check`, which needs Node and Chrome; CI runs it when a change
touches the documentation or the code the API reference is built from.

## Making a change

1. Fork the repository (or, as a maintainer, create a branch) and branch from `main`.
2. Make the change, with tests. A change to `spec/` or `testdata/` updates both
   implementations in the same pull request.
3. Commit with a [Conventional Commits](https://www.conventionalcommits.org/) message.
4. Push and open a pull request. Fill in the template and link the issue.
5. CI must pass, and a maintainer reviews the change. Pull requests are squash-merged.

**Change log.** Say in your pull request whether it changes Spruit's behaviour, and whether the
change is breaking. A change is breaking if code that built and ran against the last release now
fails to compile, throws, or gives a different result with no error; a fix that makes a throwing
or wrong case right is not breaking. You do not need to edit the change logs
([`dotnet/CHANGELOG.md`](dotnet/CHANGELOG.md) for the NuGet packages, and a `CHANGELOG.md` beside
each Rust crate). The maintainer adds each entry, and a separate pull request brings the change
logs up to date before each release.

[The git workflow guide](docs/contributing/git-workflow.md) covers branches, commit messages,
commit signing, the hooks, pull requests and CI in full.

## Guides

| Guide | Covers |
| --- | --- |
| [Git workflow](docs/contributing/git-workflow.md) | Branches, commits, signing, hooks, pull requests, CI |
| [Testing](docs/contributing/testing.md) | Test layout, golden data, cross-implementation tests, coverage |
| [Documentation](docs/contributing/documentation.md) | Writing conventions, API docs, the documentation site, decision records |
| [Rust](docs/contributing/rust.md) | Rust coding conventions |
| [.NET](docs/contributing/dotnet.md) | C# and F# coding conventions |

## Licensing of contributions

Spruit's licence depends on the area of the repository, as set out in
[decision 0003](docs/decisions/0003-licensing.md):

- **`dotnet/`** is licensed under the [MIT licence](dotnet/LICENSE). Unless you explicitly state
  otherwise, any contribution intentionally submitted for inclusion in `dotnet/` by you shall
  be licensed under the MIT licence, without any additional terms or conditions.
- **Everything else** (`rust/`, `spec/`, `testdata/`, `tools/`, `docs/`, CI and scripts) is
  licensed under either the [Apache License, Version 2.0](LICENSE-APACHE) or the
  [MIT licence](LICENSE-MIT), at your option. Unless you explicitly state otherwise, any
  contribution intentionally submitted for inclusion in the work by you, as defined in the
  Apache-2.0 license, shall be dual licensed as above, without any additional terms or
  conditions.
