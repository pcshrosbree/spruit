# 0022. Brand assets: authorship, licence and use

- **Status:** Superseded by [0024](0024-brand-assets-ownership-licence-and-use.md)
- **Date:** 2026-12-19
- **Deciders:** Peter Shrosbree
- **Issue:** none

## Context

`docs/brand/` holds Spruit's logo (the mark, the wordmark and the lockups), the app and package icon,
documentation glyphs, integration pictograms, documentation-site assets, a social preview and presentation boards.
They were designed outside the repository, in Figma, and copied in byte for byte. The documentation site uses
several of them, the repository uses the social preview, and both NuGet packages ship one: the icon
`spruit-icon-128.png` (`PackageIcon`, set in `dotnet/Directory.Build.props`).

[Decision 0003](0003-licensing.md) licenses the project's own material in `docs/`, the brand assets included,
under its "Everything else" row: `MIT OR Apache-2.0`. Until now, nothing recorded who
made them, or that the project may license and distribute them. [The brand README](../../assets/README.md) asks for
the assets not to be altered, redrawn or recoloured; that is guidance for changes submitted to Spruit, not a limit
on what the licences let recipients do.

## Decision

- Peter Shrosbree made the artwork in `docs/brand/` and licenses it to the project.
- The brand assets keep decision 0003's terms for the project's own material: `MIT OR Apache-2.0`, at the
  recipient's option. MIT requires the copyright notice and the permission notice in all copies or substantial
  portions. Apache-2.0 requires a copy of the licence with each distribution (section 4(a)); a distributed
  derivative work keeps the pertinent copyright and attribution notices in its source form (4(c)) and, where
  the work has a NOTICE file, reproduces the attributions in it that pertain (4(d)). Neither asks for visible credit wherever an asset is shown. The NuGet packages ship the icon
  under MIT, as they ship the rest of the package. This decision changes nothing in decision 0003 and
  supersedes no part of it.
- The brand README gains a short section that keeps two things apart: the copyright licence, whose full terms are
  in the licence a recipient chooses; and the project's policy on its name and logo. Under that policy, anyone may
  use them to refer to Spruit or to say that something works with it, as long as the use does not suggest that the
  project endorses another product. The README's request not to alter the assets stays guidance for changes
  submitted to Spruit.
- No artwork changes.

## Consequences

- The brand assets' authorship and terms are on record, so the packages and the site distribute them with clear
  permission.
- The brand assets need no special case: they follow the same rule as the rest of the project's own material
  outside `dotnet/`. Third-party material keeps its own licence, as decision 0003 says.
- Recipients may alter the assets, as MIT and Apache-2.0 allow. Neither licence grants trademark rights: MIT says
  nothing about them, and Apache-2.0 section 6 gives no permission to use trade names or marks except as needed for
  reasonable and customary use in describing where the work comes from and in reproducing the NOTICE file. The
  name-and-logo policy is the project's own permission, beyond the licences.

## Alternatives considered

### CC BY 4.0 for `docs/brand/`

Creative Commons Attribution 4.0 is the usual licence for artwork that others may reuse with credit, and it states
the attribution it requires. Decision 0003 already lets third-party material, the code of conduct, keep CC BY 4.0;
using it for the project's own artwork would be a new exception. It would need a record that supersedes 0003's row
for `docs/brand/`, and a note in each NuGet package that its icon is under CC BY 4.0 rather than the package's MIT.
Copies already distributed would keep the terms they were given. CC BY 4.0 would ask for credit whenever the
artwork is shared publicly, adapted or not, in a manner reasonable for the medium and context, which MIT and
Apache-2.0 do not; in exchange the brand assets
would become the one part of the project's own material outside `dotnet/` with a licence of their own. This
record keeps the one rule.

## References

- [0003. Licensing](0003-licensing.md): the licence rows this decision keeps.
- [Brand assets](../../assets/README.md): the assets, their uses, and the guidance on using them.
