# 0025. Brand assets: the `assets/` folder, laid out and checked as in codicil

- **Status:** Accepted
- **Date:** 2026-12-21
- **Deciders:** Peter Shrosbree
- **Issue:** none

## Context

Spruit's brand assets are in `docs/brand/`. [Decision 0002](0002-single-repository.md) lists that folder in the
repository's layout, and decisions [0022](0022-brand-assets-authorship-and-use.md) and
[0024](0024-brand-assets-ownership-licence-and-use.md) name it. `tools/brand/check.py` checks the files there
against `MANIFEST.tsv`, which lists the size and sha256 of every file there that git tracks or would add, except the
folder's README and the manifest itself.

[codicil](https://github.com/pcshrosbree/codicil), another of the maintainer's projects, keeps its brand assets in
`assets/` at the repository root, with:

- an asset README of a set shape: the lockup, a summary, the brand sheet, which file to use where, the palette, the
  type, usage in brief, file names, checks and licence;
- rules for file names: lower-case words joined by hyphens, starting with the project's name (favicons apart), with
  a variant suffix (none for light, then `-dark`, `-mono-ink` or `-mono-white`), and a size token that gives a
  PNG's size in pixels, or `@2x` for a PNG at twice its SVG's size;
- a manifest check, and a content check of every file: the expected set of files, the names, the palette, SVG
  hygiene, PNG size and transparency, and light and dark pairs.

Spruit's manifest check has guards and tests that codicil's manifest script lacks, among them symbolic links, files
that are not regular, paths outside the folder and line endings. Spruit has no content check. Spruit also has three
folders that codicil doesn't: `boards/`, `docs-icons/` and `docs-site/`.

## Decision

- The brand assets move from `docs/brand/` to `assets/` at the repository root. Every asset and the manifest keep
  their bytes and their names. Only the folder's README changes: its two relative links now start from the new
  place, and its paragraph on the Rust documentation's icon links describes the move.
- `assets/` follows codicil's approach: its layout, its asset README's shape, its file-name rules and its checks.
  Spruit keeps its own identity: the confluence mark, its palette, IBM Plex and its tagline.
- The checks:
  - `tools/brand/check.py` stays the manifest check, pointed at `assets/`.
  - codicil's content check and its `.ico` packer are ported beside it, with Spruit's name and palette.
    `boards/`, `docs-icons/` and `docs-site/` get their own expected lists and rules. Colours inside a
    `<clipPath>` are not checked against the palette, and the palette has no pure white.
  - A failure known when the content check lands is listed. The check reports each listed failure on every run,
    and fails on any failure not in the list.
  - The only files the tools produce are the two `.ico` files, which hold the folder's PNGs unchanged.
- No file is renamed under this record. The content check takes the files as they are named now: codicil's rules
  for the folders codicil has, and their own lists for Spruit's three extra folders. A rename needs its own approval.
- The work lands in this order: first the move, with every reference to the folder updated; then the content check
  and the packer; then the README banner and the asset README in codicil's shape.
- Where decisions 0002, 0022 and 0024 name `docs/brand/`, read `assets/`. Their wording and their statuses are
  unchanged. The links in 0022 and 0024 that point into the folder are updated to the new path, as the
  documentation guide allows link fixes in an accepted record.

## Consequences

- Once the content check is ported, Spruit's brand assets are laid out, named and checked as codicil's are, apart
  from Spruit's three extra folders and its stricter manifest check.
- The move updates every reference to the folder. Among them:
  - the NuGet package icon's path in `dotnet/Directory.Build.props`;
  - the Rust documentation's logo and favicon URLs;
  - the documentation site's configuration and pages, which still publish the assets under `brand/`;
  - the brand check and its tests;
  - the repository's checks and the Pages workflow's path filters;
  - links in the README, the guides and the two records.
- The Rust crates' logo and favicon URLs point at files on `main`, so the new URLs work once the move is on
  `main`:
  - no version of either crate has been published, so no documentation on docs.rs uses the old URLs;
  - the Rust documentation on the documentation site is rebuilt when the move reaches `main`, and picks up the new
    URLs;
  - documentation built elsewhere from an earlier commit keeps linking `docs/brand/` on `main` and loses its icons.
    A link pinned to an earlier commit keeps working.
- Links to `docs/brand/` on `main` from outside the repository stop working. `git log --follow` traces a file's
  history across the move.

## Alternatives considered

### Keep `docs/brand/` and add only the checks

This would give Spruit the content checks without a move. It was not chosen, because the maintainer wants the
two projects laid out the same way.

### Use codicil's manifest script in place of `tools/brand/check.py`

Not chosen. Spruit's check lists files with git and guards against links, special files and paths outside the
folder, with tests for each guard, and codicil's script has none of these.

### Extend `tools/brand/check.py` with the content checks

Not chosen. The content checks already exist in codicil's checker. Porting it keeps the two projects' checks the
same and avoids writing them a second time.

## References

- [0002. One repository for both implementations](0002-single-repository.md): the layout that listed
  `docs/brand/`.
- [0022](0022-brand-assets-authorship-and-use.md) and [0024](0024-brand-assets-ownership-licence-and-use.md): the
  records that name the folder; their wording and statuses are unchanged.
- [codicil](https://github.com/pcshrosbree/codicil): the model for the folder, its README, its names and its checks.
- [Brand assets](../../assets/README.md): the assets and how to use them.
- [Writing decision records](../contributing/documentation.md#style): link fixes in an accepted record.
