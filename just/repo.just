# Repository-wide checks: spelling, Markdown, shell scripts, the spikes' Python, C# suppressions,
# workflows, the brand assets, the tests of tools/models/check.py and of the git hooks,
# links and git hooks.
# Imported by the root justfile. Every recipe runs from the repository root.
#
# The checks run in .githooks/lib/repo-check.sh, a POSIX sh script, which the git hooks run too.
# Git runs an alias that starts with `!` with its own sh on every platform, so these recipes need
# no Bash on Windows; they need a git clone, because the file lists come from git. The script
# skips a missing tool with a warning on a contributor's machine. When the CI environment
# variable is set, a missing tool is an error, because CI installs every tool. So a green in CI
# means every check ran; a local green means every installed check ran.
#
# A recipe argument is written into the command line in single quotes, which Bash and PowerShell
# both take literally. A value that contains a single quote is not supported.

repo_check := "git -c 'alias.spruit-repo-check=!sh .githooks/lib/repo-check.sh' spruit-repo-check"

# Lint the repository: typos, markdownlint, shellcheck, ruff, C# suppressions, actionlint, the brand check and the tests of tools/models/check.py
[group('repo')]
lint:
    @{{ repo_check }} lint

# Check spelling with typos
[group('repo')]
lint-typos:
    @{{ repo_check }} typos

# Check Markdown style with markdownlint: every Markdown file that git does not ignore
[group('repo')]
lint-markdown:
    @{{ repo_check }} markdown

# Check the shell scripts with shellcheck: every *.sh file, and every file with an sh or bash
# shebang under .githooks/, tools/ and scripts/
[group('repo')]
lint-shell:
    @{{ repo_check }} shell

# Check the Python under spikes/ with ruff: its format check, then its lint
[group('repo')]
lint-python:
    @{{ repo_check }} python

# Check that each suppression in C# names its rule and gives a reason
[group('repo')]
lint-suppressions:
    @{{ repo_check }} suppressions

# Check the GitHub workflows with actionlint
[group('repo')]
lint-actions:
    @{{ repo_check }} actions

# Check the files in assets/ against assets/MANIFEST.tsv and the brand rules, and run the checks' tests
[group('repo')]
lint-brand:
    @{{ repo_check }} brand

# Run the tests of tools/models/check.py, which runs the models in spec/models/; they need no Java
[group('repo')]
lint-models:
    @{{ repo_check }} models

# Run the tests of the git hooks: which checks each one starts, and that a failure stops git
[group('repo')]
lint-hooks:
    @{{ repo_check }} hooks

# Check Markdown links: local files and anchors only, or `just links online` to fetch URLs too
[group('repo')]
links mode="offline":
    @{{ repo_check }} links '{{ mode }}'

# Use the repository's git hooks (.githooks) in this clone
[group('repo')]
hooks-install:
    @echo "The hooks run from whichever branch is checked out, and a branch can add one that runs during the checkout: before checking out a branch you do not trust, run git config --unset core.hooksPath."
    @echo "Replacing this clone's core.hooksPath, if set (its value follows; nothing if unset):"
    -@git config --get core.hooksPath
    git config core.hooksPath .githooks
    @echo "Git hooks installed: core.hooksPath = .githooks."

# `just lint`, then the tests of the git hooks, which take too long on Windows to run before every commit
[group('repo')]
[doc('Every repository-wide check: just lint, then just lint-hooks')]
repo-check: lint lint-hooks
