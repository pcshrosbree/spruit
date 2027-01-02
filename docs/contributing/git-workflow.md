# Git workflow

> *Branch from `main`, run `just hooks-install` once per clone, and write
> Conventional Commits. Maintainers sign every commit; contributors may sign theirs, but need not.
> Open a pull request: the required checks must pass, a maintainer reviews, and the
> pull request is squash-merged.*

## Branches

- `main` is the only long-lived branch. It must always build and pass every check.
- Do all work on a short-lived branch from `main`, named after its issue:
  `issue-<number>-<short-description>`, for example `issue-42-deflate-codec`. A branch with no
  issue gets a short descriptive name.
- Contributors without write access work in a fork; the same naming applies.
- Never commit directly to `main`; every change arrives through a pull request.

## Commit messages

Commits follow [Conventional Commits](https://www.conventionalcommits.org/):

```text
<type>(<optional scope>): <summary>

<optional body: what changed and why>

<optional footers: Fixes #123, BREAKING CHANGE: ...>
```

| Type | Use for |
| --- | --- |
| `feat` | A new feature |
| `fix` | A bug fix |
| `docs` | Documentation only |
| `refactor` | A code change that neither fixes a bug nor adds a feature |
| `test` | Adding or updating tests |
| `chore` | Maintenance: build, CI, tooling, dependencies |

- **Scope** is optional and names the area: `rust`, `dotnet`, `spec`, `testdata`, `tools`,
  `ci`, `docs`, `decisions`, `brand`, `spikes` or `deps` (Dependabot uses `deps`). When a change spans both implementations, leave out the scope and its parentheses.
- **Summary:** imperative mood ("add", not "added"), no full stop; aim for 72 characters or
  fewer.
- **Body:** say what changed and why; the diff shows how. Wrap at 72 characters. For a change
  in several parts, a list works well:

  ```text
  feat(rust): decode deflate-compressed Capture blocks

  - Add the deflate codec beside the null codec
  - Validate the codec name in the file header
  - Add golden blobs for both codecs
  ```

- **Breaking changes** add `!` after the type or scope (`feat(dotnet)!: ...`). They also add a
  `BREAKING CHANGE:` footer that says what users must do.
- **Issues:** reference them in the footer, `Fixes #123` or `Refs #123`.

Keep each commit to one logical change. When you change a rule in `spec/` or a golden case in
`testdata/`, put the changes needed in every implementation that already has the behaviour in the same pull request; it is
squash-merged, so `main` never holds a rule that an implementation of it breaks. Rules and golden data for
behaviour that neither language has yet may land before the code
([decision 0068](../decisions/0068-the-reader-is-built-part-by-part.md)). If both implementations need
the change and you work in only one language, open the pull request as a draft with your
implementation and say so in its description. A maintainer or another contributor adds the other
implementation to the same pull request before it leaves draft ([decision 0020](../decisions/0020-conventions-signing-and-one-language-changes.md));
from a fork, keep GitHub's "Allow edits by maintainers" on, so that a maintainer can add it.
Without the other language's tools, the pre-push hook fails on any change to `spec/` or `testdata/`; push with
`--no-verify` and let CI run those checks ([Git hooks](#git-hooks)).

## Commit identity and signing

Commit under your own name and an email address that is verified on your GitHub account. Set
them in git as `user.name` and `user.email`. Do not override the author with `--author` or
environment variables.

**Maintainers sign every commit and every tag** with GPG. **Contributors are welcome to sign
their commits**, with GPG or SSH, so that GitHub marks them *Verified*, but need not: neither
the hooks nor review check contributors' signatures ([decision 0020](../decisions/0020-conventions-signing-and-one-language-changes.md)).

If you sign, the one-time set-up with a GPG key is:

```sh
gpg --full-generate-key                          # if you do not have a key
gpg --list-secret-keys --keyid-format=long       # note the key ID
git config user.signingkey <KEY_ID>             # in this clone; add --global for every repository
git config commit.gpgsign true
git config tag.gpgSign true
```

Then add the public key (`gpg --armor --export <KEY_ID>`) to your GitHub account under
*Settings → SSH and GPG keys*. On Windows, [Gpg4win](https://gpg4win.org/) provides `gpg`.
Contributors who sign with an SSH key instead can follow GitHub's guide to
[commit signature verification](https://docs.github.com/en/authentication/managing-commit-signature-verification).

GitHub signs the commit it creates for a squash merge, so the commit on `main` shows as
*Verified*.

## Git hooks

The repository's hooks live in [`.githooks/`](../../.githooks/). Turn them on once per clone:

```sh
just hooks-install        # sets core.hooksPath to .githooks
```

| Hook | Runs | When |
| --- | --- | --- |
| `pre-commit` | `just lint`'s checks (spelling, Markdown, shell scripts, the Python under `spikes/`, C# suppressions, workflows, the brand assets, the tests of `tools/models/check.py`; a missing tool is skipped) | Always |
| | `just links` (local links and anchors, offline) | A Markdown file is staged |
| | `just rust-fmt-check rust-clippy` | Rust code or configuration is staged |
| | `just dotnet-format-check` | .NET code or configuration is staged |
| | `just spikes-format-check` (the C# under `spikes/`; needs the .NET SDK) | A C# file under `spikes/`, or the spike recipes, is staged |
| `pre-push` | `just rust-test` | The pushed commits touch Rust or a shared file |
| | `just dotnet-test docs-test` | The pushed commits touch .NET (the docs tests included) or a shared file |

The shared files, which run both suites, are `spec/`, `testdata/`, `justfile`,
`.github/workflows/ci.yml` and `.githooks/lib/areas.sh`.

- The hooks check; they never reformat or re-stage files. Run `just rust-fmt` or
  `just dotnet-format` to apply formatting, stage the result, then commit again.
- They read the working tree, so unstaged edits to a staged file are checked as well.
- `pre-push` decides which suites to run from the files changed by the pushed commits that no
  remote branch has yet, but runs them on the working tree you push from, not on the pushed
  commits. If you push a branch other than the one checked out, or have uncommitted changes,
  its result describes the working tree. CI runs on pull requests, where it tests the merge of
  the branch into `main`, and on pushes to `main`. A push to any other branch does not start
  it, though it can be started by hand on any branch.
- Which paths count as Rust, .NET or shared is defined once, in
  [`.githooks/lib/areas.sh`](../../.githooks/lib/areas.sh), and CI uses the same file.
  `pre-commit` uses the Rust, .NET and spikes areas only; `pre-push` and CI also count the shared
  files, such as `spec/`, `testdata/`, `justfile` and `.github/workflows/ci.yml`, for both
  languages. `.editorconfig` counts as .NET, because the C# analysers read it, though it holds
  settings for other files too. So without the .NET SDK, committing an `.editorconfig` change,
  or pushing a shared file, fails the hook; use `--no-verify` and let CI run those checks.
- `--no-verify` skips a hook, but CI runs every check again, so it only moves a failure later.

## Pull requests

1. Push your branch and open a pull request against `main`.
2. **Title:** a complete Conventional Commits first line, such as
   `feat(rust): decode deflate-compressed Capture blocks`. Pull requests are squash-merged.
   GitHub proposes the title as the first line of the commit on `main`, and the messages of the
   pull request's commits as its body. The maintainer who merges can edit that body, for
   example to remove the message of a commit that only fixed an earlier one.
3. **Description:** fill in the template: what changes and why, the areas affected and how you
   tested. Link the issue, if there is one; `Fixes #123` closes it on merge.
4. Keep a pull request to one concern. Split unrelated changes.
5. If you change behaviour that users see, update the documentation in the same pull request.
6. **CI must pass.** The required checks are **CI result**, **CodeQL result** and **Docs result**. Each
   summarises the jobs of one workflow that gate merging. A new CodeQL error, or a new security
   alert of high severity or above, blocks the merge too. Do not put `[skip ci]` or a similar
   instruction in a commit message: the checks then never report, and the pull request cannot merge
   until you push a commit without it. The workflow runs on a pull request from an outside
   contributor's fork wait until a maintainer approves them, even if the contributor has had commits
   merged here before. Otherwise someone could get a trivial fix merged first, and then have
   unreviewed code run in CI. The contributor need do nothing, and the wait is not a failure.
7. A maintainer reviews every pull request ([`CODEOWNERS`](../../.github/CODEOWNERS)). A
   review applies to the commit it was given on. After a new push, a maintainer reviews the
   change again. That review is the project's practice, not a GitHub rule. The ruleset on
   `main` requires a pull request for every change, the required checks above, and squash
   merges, and blocks force pushes and deleting the branch. It does not require an approving
   review: Spruit has one maintainer, and GitHub does not let authors approve their own pull requests.
8. If `main` moves and your branch conflicts, rebase onto `main` or merge `main` in. Either
   is fine, because the pull request is squash-merged.

## Continuous integration

CI runs on GitHub Actions. The build, test and lint checks run through the same `just` recipes
you run locally, and for those the workflows only install tools and choose recipes. Three checks
are the workflows' own: the Docs workflow runs `check-site.mjs` directly, CodeQL runs through
its own actions, and the Windows Lint job has git run the `pre-commit` hook and checks that
both of the hook's checks passed.

| Workflow | Job | What it runs | Gates merge |
| --- | --- | --- | --- |
| [`ci.yml`](../../.github/workflows/ci.yml) | Lint | `just repo-check`, `just links`, on every change, on Linux, Windows and macOS, with the same pinned lint tools (Python is each runner's own). Windows: the recipes start from PowerShell, then git runs the `pre-commit` hook | Yes |
| | Rust | Linux: format, clippy, forbidden calls, `spruit-eventhubs` without its feature `storage`, the storage library's log (`just rust-storage-log`), docs, tests, and the optimised tests (`just rust-test-release`). Windows and macOS: clippy, tests | Yes |
| | Rust samples | Linux only: `just rust-samples-check`: clippy and the tests of the comparisons with Apache Avro in `rust/samples/` | Yes |
| | .NET | Both target frameworks on every platform. Linux: `just dotnet-check` and the documentation site's tests (`just docs-test`). Windows and macOS: build, the programs in `tools/`, and the tests through `just dotnet-coverage` | Yes |
| | Fuzz seeds | Linux only: `just rust-fuzz-seeds` if Rust changed, `just dotnet-fuzz-seeds` if .NET did: each fuzz target runs once over fixed inputs. It searches for no new ones | Yes |
| | Spikes | Linux only: `just spikes-check`: the C# probe's format check and build, and the offline checks of the Azure set-up's template, which `just spikes-setup-check` runs alone, the check that the shared Capture file cases are up to date, and the Rust prototype's checks ([`spikes/`](../../spikes/README.md)) | Yes |
| | Supply chain | `just rust-deny`: advisories, licences, bans, sources, also for `rust/forbidden-uses`; `just rust-samples-deny`: the same for the comparisons in `rust/samples/` | Yes |
| | Coverage | `just rust-coverage`, `just dotnet-coverage`; reports uploaded as an artifact. It fails if its tests or tools fail; there is no minimum percentage | Yes |
| [`pages.yml`](../../.github/workflows/pages.yml) | Docs | `just docs-test`, `just docs-build` and the check in Chrome, when a change touches `docs/`, `spec/`, the code the API reference is built from, the recipes, or the shared build files (the README, the roadmap and the other root documents do not). On `main`, it then deploys the site to GitHub Pages | Yes |
| | Docs tests and build | `just docs-test`, `just docs-build` on Windows and macOS, when the Docs job runs; no check in Chrome and no deployment | Yes |
| [`codeql.yml`](../../.github/workflows/codeql.yml) | CodeQL | Code scanning of C#, Rust, JavaScript, Python and the workflows; findings appear in the Security tab | Yes |
| [`scheduled.yml`](../../.github/workflows/scheduled.yml) | Supply chain | Daily: `just rust-deny -D yanked -D index-failure`, and `just rust-samples-deny` with the same arguments, so a new advisory or a yanked crate is seen without a code change | No |
| | .NET advisories | Daily: `just dotnet-audit`, a forced restore of the .NET solution, the documentation site's tests and the .NET spikes with NuGet audit on for every package at every severity, then the local tools in both tool manifests against [OSV](https://osv.dev); any advisory fails it | No |
| | External links | Daily: `just links online`, every link including external URLs | No |
| [`native-aot.yml`](../../.github/workflows/native-aot.yml) | Native AOT | `just spikes-aot-check` on Linux, Windows and macOS, when a change touches `spikes/aot-receive/` or what builds it, and by hand: publishes a receive loop on each of the two .NET AMQP libraries with native AOT, once clean and once with planted warnings. It fails if the clean publish gives a trim or AOT warning, which a maintainer then sorts, or if a planted one isn't reported | No |
| [`models.yml`](../../.github/workflows/models.yml) | Models | By hand only: the cases of the models in `spec/models/`, with TLC. [How to start it and read it](../../spec/models/retry.md#run-it-on-github) | No |

- **Path scoping.** On a pull request, the Rust jobs run only when the change touches Rust,
  `spec/`, `testdata/` or the build files, and likewise for .NET. The Spikes job runs when the
  change touches `spikes/`, the spike recipes, the shared files or the .NET configuration. The Docs
  jobs run when it touches what the site is built from.
  [`.githooks/lib/areas.sh`](../../.githooks/lib/areas.sh) defines which files count.
  A job that is skipped because its area is not touched counts as passed. A push to `main` runs every job in `ci.yml`.
- **Cancellation.** A new push to a pull request cancels its older run. Runs of `ci.yml` on
  `main` are never cancelled, so every push to `main` gets a complete result for the commit it
  pushed.
- **Caching.** Pull requests restore the Rust and NuGet caches; only `main` writes them. A copyleft build
  tool is left out of the NuGet cache ([decision 0044](../decisions/0044-copyleft-build-tools-for-dotnet.md)).
- **Code scanning.** CodeQL's security alerts of medium severity and below do not block a merge,
  because false alarms would then stop more merges. Nobody can bypass the merge rules, the
  maintainer included. If an outage of CodeQL blocks every merge, the maintainer takes the
  **CodeQL result** check and the code scanning rule out of the ruleset, and puts them back when it
  is over.
- **Advisories.** A new security advisory can fail the supply-chain job on an unchanged
  lockfile. It is a separate job so that such a failure is not mistaken for a code failure.
  An ordinary restore of the .NET solution audits its packages too. By the SDK's defaults it
  reports advisories of every severity, for direct and transitive packages, and because Spruit
  makes warnings errors, one fails the restore. Low severity counts too: Spruit has few
  dependencies, so looking at each advisory costs little. The daily job forces a fresh check,
  and checks the tools separately.
- **Yanked crates.** The daily job fails when a crate version that Spruit uses is yanked
  (withdrawn from crates.io). It checks the crates used on the platforms listed in
  `rust/deny.toml`, those used only by tests included. On a pull request, a yank is only a warning,
  so it never blocks an unrelated change. To fix it, move the lockfile to another version, for
  example with `cargo update -p <crate>` in `rust/`. If there is none to move to, add the version
  to `ignore` in `rust/deny.toml`, with the reason:
  `{ crate = "<crate>@<version>", reason = "..." }`. The daily job also fails when it cannot look a
  crate up on crates.io (`index-failure`); then run it again.
- **External links** are checked daily, not on pull requests, so an outside site going down
  never blocks an unrelated change.
- **Security.** Workflows need no secrets. Their permissions are read-only by default. Only two jobs take
  more: the Pages deploy job (`pages: write` and `id-token: write`) and CodeQL
  (`security-events: write`). Every third-party action is
  pinned to a full commit SHA. Dependabot keeps the action pins, the Cargo packages, the NuGet
  packages of the .NET solution and of the documentation site's tests, both .NET tool manifests
  (the repository's and DocFX's), the .NET SDK in `global.json` and `markdownlint-cli` in
  [`tools/markdownlint/`](../../tools/markdownlint/package.json) current.
  One package is left out, Markdig in the documentation site's tests: it stays at the version inside DocFX and is moved by hand with it
  ([docs/site/README.md](../site/README.md)).
  It proposes a new version only once that version is three days old, which is also GitHub's
  default, to give time for a faulty or harmful release to be found and withdrawn. It looks
  weekly, so a proposal can come later. For the .NET SDK it looks every weekday, because CI uses a
  new patch only once `global.json` names it ([decision 0198](../decisions/0198-ci-asks-for-the-exact-dotnet-sdk.md)).
  Security updates do not wait. We don't know yet whether Dependabot treats a release of the .NET SDK with a security fix as one.
  The Lint job installs
  `markdownlint-cli` from that folder's `package-lock.json` with `npm ci --ignore-scripts`, so its
  whole dependency tree is pinned and checked against the lockfile's checksums. The rest of that
  tree can change when `markdownlint-cli` is updated, or through a Dependabot security update.
  The Rust toolchain in `rust-toolchain.toml`, the .NET spikes' packages and the tool versions
  written into the workflows (such as `just`, `cargo-nextest`, `lychee`, `actionlint` and `ruff`)
  are updated by hand. The maintainer owns those versions.

## Scripts and tools

Everything a contributor runs must work on Linux, macOS and Windows, without Bash on Windows and
without PowerShell on Linux and macOS. The justfile runs recipes with Bash on Linux and macOS,
which both have, and with PowerShell 7 (`pwsh`) on Windows. `just` is the entry point.

- **Shared checks** are one-command recipes: one command that runs the same under Bash and under
  PowerShell (`pwsh`), the justfile's `windows-shell`. Quote a glob, so that the tool expands it.
- **POSIX `sh`** only in `.githooks/`, and in a script that git runs: git runs the hooks, and an
  alias that starts with `!`, with its own `sh` on every platform. Every check recipe in
  [`just/repo.just`](../../just/repo.just), such as `just repo-check`, `just lint-markdown` and
  `just links`, runs [`.githooks/lib/repo-check.sh`](../../.githooks/lib/repo-check.sh) through
  such an alias.
- **C#** for tooling that only .NET needs, or that both languages need, as a file-based program
  run with `dotnet run --file <file>.cs -- <arguments>`, such as [`tools/tasks.cs`](../../tools/tasks.cs). Keep it in
  `tools/`, where no `Directory.Build.props` applies, so that it builds as a plain program.
- **Rust** for tooling that only Rust needs.
- No script needs the SDK of a language that its work does not involve.
- Four groups of tools keep their own languages: [`docs/site/check-site.mjs`](../../docs/site/check-site.mjs),
  run with Node, which the documentation site needs anyway; the brand-asset tools in
  `tools/brand/` ([listed in the tools README](../../tools/README.md)), in Python: the manifest check, which replaced the
  importer, the content check and the favicon packer; and [`tools/models/check.py`](../../tools/models/check.py), in Python too,
  so that somebody who only wants to run a model needs no .NET SDK; and the tests of the git hooks in
  [`tools/githooks/`](../../tools/githooks/test_hooks.py), in Python for the same reason.

If you could not run a change to a recipe or a tool on Windows, say so in the pull request.
