# Git workflow

> **TL;DR:** Branch from `main`, write Conventional Commits, sign your commits, run
> `just hooks-install` once, and open a pull request. CI must pass (the **CI result** check),
> a maintainer reviews, and the pull request is squash-merged.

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

- **Scope** is optional and names the area: `rust`, `dotnet`, `spec`, `testdata`, `tools` or
  `ci`. Leave it out when a change spans the implementations, as a spec change does.
- **Summary:** imperative mood ("add", not "added"), no full stop, at most about 72
  characters.
- **Body:** say what changed and why; the diff shows how. Wrap at 72 characters. For a change
  in several parts, a list works well:

  ```text
  feat(rust): decode deflate-compressed Capture blocks

  - Add the deflate codec beside the null codec
  - Validate the codec name in the file header
  - Add golden blobs for both codecs
  ```

- **Breaking changes** add `!` after the type or scope (`feat(dotnet)!: ...`) and a
  `BREAKING CHANGE:` footer that says what users must do.
- **Issues:** reference them in the footer, `Fixes #123` or `Refs #123`.

Keep each commit to one logical change. A change to `spec/` or `testdata/` and the matching
changes to both implementations land together, in one commit, so `main` never holds a spec
that one implementation does not follow.

## Commit identity and signing

Commit under your own name and an email address that is verified on your GitHub account, as
configured in git (`user.name`, `user.email`). Do not override the author with `--author` or
environment variables.

**Maintainers sign every commit and every tag** with GPG. **Contributors should sign their
commits** too, with GPG or SSH, so that GitHub marks them *Verified*. The hooks do not enforce
signing; reviewers check the *Verified* badge.

One-time set-up with a GPG key:

```sh
gpg --full-generate-key                          # if you do not have a key
gpg --list-secret-keys --keyid-format=long       # note the key ID
git config --global user.signingkey <KEY_ID>
git config --global commit.gpgsign true
git config --global tag.gpgSign true
```

Then add the public key (`gpg --armor --export <KEY_ID>`) to your GitHub account under
*Settings → SSH and GPG keys*. On Windows, [Gpg4win](https://gpg4win.org/) provides `gpg`. To
sign with an SSH key instead, see GitHub's guide to
[commit signature verification](https://docs.github.com/en/authentication/managing-commit-signature-verification).

A squash merge made on GitHub is signed by GitHub, so `main` stays verified.

## Git hooks

The repository's hooks live in [`.githooks/`](../../.githooks/). Turn them on once per clone:

```sh
just hooks-install        # sets core.hooksPath to .githooks
```

| Hook | Runs | When |
| --- | --- | --- |
| `pre-commit` | `just lint` | Always: spelling, Markdown, shell scripts, workflows |
| | `just links` | A Markdown file is staged: local links and anchors, offline |
| | `just rust-fmt-check rust-clippy` | Rust code or configuration is staged |
| | `just dotnet-format-check` | .NET code or configuration is staged |
| `pre-push` | `just rust-test` | The pushed commits touch Rust, `spec/` or `testdata/` |
| | `just dotnet-test` | The pushed commits touch .NET, `spec/` or `testdata/` |

- The hooks check; they never reformat or re-stage files. Run `just rust-fmt` or
  `just dotnet-format` to apply formatting, then commit again.
- They read the working tree, so unstaged edits to a staged file are checked as well.
- Which paths count as Rust, .NET or shared is defined once, in
  [`.githooks/lib/areas.sh`](../../.githooks/lib/areas.sh), and CI uses the same file.
- `--no-verify` skips a hook, but CI runs every check again, so it only moves a failure later.

## Pull requests

1. Push your branch and open a pull request against `main`.
2. **Title:** a Conventional Commits summary. Pull requests are squash-merged, and the title
   becomes the commit message on `main`.
3. **Description:** fill in the template: what changes and why, the linked issue
   (`Fixes #123` closes it on merge), the areas affected and how you tested.
4. Keep a pull request to one concern. Split unrelated changes.
5. Update the documentation in the same pull request when behaviour that users see changes.
6. **CI must pass.** The required check is **CI result**, which summarises the other jobs.
7. A maintainer reviews every pull request ([`CODEOWNERS`](../../.github/CODEOWNERS)). A
   review applies to the commit it was given on; a new push needs a new look.
8. If `main` moves and your branch conflicts, rebase onto `main` or merge `main` in. Either
   is fine, because the pull request is squash-merged.

## Continuous integration

CI runs on GitHub Actions. Every check runs through the same `just` recipes you run locally;
the workflows only install tools and choose recipes.

| Workflow | Job | What it runs | Gates merge |
| --- | --- | --- | --- |
| [`ci.yml`](../../.github/workflows/ci.yml) | Lint | `just repo-check`, `just links` | Yes |
| | Rust | Linux: format, clippy, docs, tests. Windows and macOS: clippy, tests | Yes |
| | .NET | Linux: `just dotnet-check`. Windows and macOS: build and tests. Both target frameworks | Yes |
| | Supply chain | `just rust-deny`: advisories, licences, bans, sources | Yes |
| | Coverage | `just rust-coverage`, `just dotnet-coverage`; reports uploaded as an artifact | No |
| [`codeql.yml`](../../.github/workflows/codeql.yml) | CodeQL | Code scanning of C#, Rust and the workflows | Reported in the Security tab |
| [`scheduled.yml`](../../.github/workflows/scheduled.yml) | Daily | `just rust-deny` and `just links online` (external URLs) | No |

- **Path scoping.** On a pull request, the Rust jobs run only when the change touches Rust,
  `spec/`, `testdata/` or the build files, and likewise for .NET. A skipped job counts as
  passed. A push to `main` runs every job.
- **Cancellation.** A new push to a pull request cancels its older run. Runs on `main` are
  never cancelled, so every commit on `main` gets a complete result.
- **Caching.** Pull requests restore the Rust and NuGet caches; only `main` writes them.
- **Advisories.** A new security advisory can fail the supply-chain job on an unchanged
  lockfile. It is a separate job so that such a failure is not mistaken for a code failure.
- **External links** are checked daily, not on pull requests, so an outside site going down
  never blocks an unrelated change.
- **Security.** Workflows run with read-only permissions and need no secrets. Every
  third-party action is pinned to a full commit SHA, and Dependabot keeps the pins current.

## Scripts and tools

Prefer a `just` recipe, or a tool written in Rust or C#, to a shell script. A script that
contributors run must work on Linux, macOS and Windows: if you add a shell script, add a
PowerShell version beside it, and say in the pull request if you could not test it on Windows.
