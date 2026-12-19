# 0021. Third-party code on the documentation site

- **Status:** Accepted
- **Date:** 2026-12-18
- **Deciders:** Peter Shrosbree
- **Issue:** none

## Context

The documentation site is built with DocFX and its modern template. The template ships its own JavaScript,
built from about 90 third-party components (mermaid, KaTeX, highlight.js, d3, MathJax, lunr and others), and
the site serves those files exactly as DocFX's package ships them, already minified by DocFX's own build. The
minified bundles keep few of the copyright lines their licences
require, and the site served no notices file, so the site was redistributing that code without the notices.

[Decision 0003](0003-licensing.md) covers Spruit's own code and names two pieces of third-party material, the
IBM Plex fonts and the code of conduct. It does not cover the template's code, which reaches users only through
the site. The packages contain none of it. Most of the components are under permissive licences: MIT, ISC,
BSD-3-Clause and Apache-2.0. Three offer or require weak-copyleft terms:

- **lunr-languages** (MPL-1.1): the search's language support, about 29 files.
- **DOMPurify**: offered under MPL-2.0 OR Apache-2.0.
- **elkjs** (EPL-2.0, with EPL-1.0 and EPL-2.0 code inside): the layout engine of mermaid's `elk` layout, in one
  chunk that loads only when a diagram asks for that layout. Its terms cannot be met here. The exact source it
  was built from cannot be identified, because elkjs builds from an unpinned checkout of its parent project:
  its [`build.gradle`](https://github.com/kieler/elkjs/blob/0.9.3/build.gradle) reads the sources from `../elk`,
  and its [CI](https://github.com/kieler/elkjs/blob/0.9.3/.github/workflows/ci.yml) checks out `eclipse/elk`
  at `master`. The
  minified chunk has lost the copyright notices those licences forbid removing. And EPL-1.0 asks the
  distributor to offer the source itself. No page uses the elk layout.

## Decision

- The site serves a notices file, `public/THIRD-PARTY-NOTICES.txt`, held in the site template
  (`docs/site/template/public/`) and linked from the footer of every DocFX page. It lists the third-party
  components identified in the served files, with their copyright lines, licence and source, and their version where
  known, and gives each licence's text once. It is regenerated when the DocFX version changes, from the
  bundles actually served. The Rust API pages are rustdoc's output, and rustdoc writes its own copyright and
  licence files beside them.
- **lunr-languages** is accepted under MPL-1.1. Its entry states that the source code of the exact version is
  available, and where (the upstream tag and the npm package), as MPL-1.1 section 3.6 requires for executable
  form.
- **DOMPurify** is used under Apache-2.0, one of its two licences.
- **elkjs is not served.** The site build deletes every file in `public/` whose name starts with `elk-`, and the
  site check fails if one is served again, or if a page asks for the elk layout or loads an `elk-` file. Mermaid diagrams on the site
  cannot use the `elk` layout.
- To use the elk layout in future, an author would have to bring the chunk's terms within reach first: identify
  the exact source, host it or offer it, and restore the notices to the served file, at every DocFX update. That
  needs a new decision.

## Correction to decision 0003

[Decision 0003](0003-licensing.md) says, among its consequences: "GitHub reports two licences for the
repository: MIT and Apache-2.0." That holds for the repository's web page, which shows "Apache-2.0, MIT
licenses found". GitHub's licence API (`GET /repos/pcshrosbree/spruit/license`) reports one licence,
`apache-2.0`, from `LICENSE-APACHE`, read on 2026-12-18; the community profile reports the same. Nothing
depends on either label, and no licence changes because of it. Decision 0003 itself is not edited:
accepted records are not rewritten, and this decision corrects one stated fact rather than superseding it.

## Consequences

- The site's third-party code travels with its notices, and one file says what the site contains.
- The notices file has to be regenerated at each DocFX update. A stale file would understate what the site
  serves.
- Spruit answers, as a distributor, for the lunr-languages source staying available for as long as MPL-1.1 asks;
  the links point to the upstream project and the npm registry.
- Mermaid's `elk` layout is unavailable on the site. No page uses it today, and the check makes the gap visible.

## Alternatives considered

### Keep serving elkjs

Find the exact ELK source, host it beside the site, and put the stripped notices back into the chunk, at every
DocFX update. The exact source cannot be identified today, and the work recurs, for a layout no page uses.

### Leave the site as it was

The site would keep redistributing third-party code without the notices its licences require.

## References

- [0003. Licensing](0003-licensing.md): the licences of Spruit's own code, and the consequence corrected here.
- `docs/site/template/public/THIRD-PARTY-NOTICES.txt`: the notices.
- `tools/tasks.cs` (`docs-build`) and `docs/site/check-site.mjs`: the removal and the check.
