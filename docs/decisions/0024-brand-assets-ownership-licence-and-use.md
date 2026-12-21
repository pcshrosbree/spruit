# 0024. Brand assets: ownership, licence and use

- **Status:** Accepted
- **Date:** 2026-12-19
- **Deciders:** Peter Shrosbree
- **Issue:** none

## Context

`docs/brand/` holds Spruit's brand assets: the logo (the mark, the wordmark and the lockups), the app and
package icons, documentation glyphs and integration pictograms, documentation-site assets, social images, a
README banner, slide backgrounds, a brand sheet and presentation boards, copied in byte for byte; two
`.ico` files pack exported PNGs unchanged ([the brand README](../../assets/README.md)). The
documentation site uses several of them, and both NuGet packages ship one: the icon `spruit-icon-128-dark.png`
(`PackageIcon`, set in `dotnet/Directory.Build.props`).

[Decision 0022](0022-brand-assets-authorship-and-use.md) records that Peter Shrosbree licenses the assets to
the project. It does not record that he owns them, and his ownership is what gives him the right to license
them.

## Decision

- Peter Shrosbree owns the artwork in `docs/brand/` and licenses it to the project.
- The brand assets keep decision 0003's terms for the project's own material: `MIT OR Apache-2.0`, at the
  recipient's option. Decision 0022's account of what each licence requires, and of what neither grants, still
  holds. The NuGet packages ship the icon under MIT, as they ship the rest of the package.
- The project's policy on its name and logo is unchanged: anyone may use them to refer to Spruit or to say that
  something works with it, as long as the use does not suggest that the project endorses another product. The
  brand README's request not to alter the assets stays guidance for changes submitted to Spruit.
- This record supersedes decision 0022. It changes nothing in decision 0003.

## Consequences

- The record identifies the owner and the source of his right to license the assets.
- The brand README says that Peter Shrosbree owns these assets and licenses them to the project.
- Decision 0022 stays as written, with its status set to *Superseded by 0024*; its reasoning on the licences, on
  trademarks and on CC BY 4.0 explains the terms this record keeps.

## References

- [0003. Licensing](0003-licensing.md): the licence rows this decision keeps.
- [Decision 0022](0022-brand-assets-authorship-and-use.md): the record this one supersedes.
- [Brand assets](../../assets/README.md): the assets, their uses, and the guidance on using them.
