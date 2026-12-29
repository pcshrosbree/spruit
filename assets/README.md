<p>
  <a href="../README.md">
    <picture>
      <source media="(prefers-color-scheme: dark)" srcset="logo/spruit-lockup-horizontal-dark.svg">
      <img alt="Spruit" src="logo/spruit-lockup-horizontal.svg" width="232">
    </picture>
  </a>
</p>

# Spruit brand assets

> *This folder holds Spruit's logos, icons, social images and design boards. Changes
> submitted to Spruit must not alter them. [Where each asset is used](#where-each-asset-is-used)
> gives the file for each use, and [File names](#file-names) says how to read a name.*

These assets were designed outside this repository, in Figma. The exported files are copied here
byte for byte.
Apart from two `.ico` files, the files in `source/`, `logo/`, `icon/`, `social/`, `readme/`,
`slides/` and `brand/` keep the names they were exported with; the documentation icons, the documentation site header and the
boards keep the names they were given when they were added. `icon/favicon.ico` and
`icon/favicon-dark.ico` are not exports: each packs the exported 16, 32 and 48 px PNGs,
unchanged, into one file. In changes submitted to Spruit, do not alter, redraw, recolour,
optimise or re-encode an asset. If something is missing, ask the maintainers for it rather than
making one.

The *mark* is the symbol on its own, called *the confluence*. The *wordmark* is the name
"spruit" in its lettering. A *lockup* combines the mark and the wordmark.

## Brand sheet (`brand/`)

`spruit-brand-sheet` is the identity on one page, 2400 × 1600, light only, as SVG, PNG and PDF:
the mark, the wordmark and the lockups in both themes, the palette, the typefaces, the tagline
and the clear-space rule.

![The Spruit brand sheet: the mark, the wordmark and the lockups in both themes, the palette, the typefaces, the tagline and the clear-space rule](brand/spruit-brand-sheet.png)

## Where each asset is used

| Use | Asset |
| --- | --- |
| README banner | `readme/spruit-readme-banner-1280x640.svg`, and `readme/spruit-readme-banner-1280x640-dark.svg` in dark mode, full width. The alt text gives the words on the banner, so change it if they change |
| Package READMEs | `social/spruit-linkedin-cover-1128x191.png`, and `social/spruit-linkedin-cover-1128x191-dark.png` in dark mode, full width, by their full addresses on `main`. NuGet doesn't list HTML as supported, so a NuGet README gets one of them for both themes |
| This guide's header | `logo/spruit-lockup-horizontal.svg`, and `logo/spruit-lockup-horizontal-dark.svg` in dark mode, linked to the README |
| NuGet package icons | one for each package, listed under [NuGet package icons](#nuget-package-icons); a package without its own ships `icon/spruit-icon-128-dark.png` (NuGet needs a PNG or JPEG) |
| Rust documentation logo | `icon/spruit-icon-128-dark.png` |
| Rust documentation favicon | `icon/spruit-icon-32-dark.png` |
| GitHub repository social preview | `social/spruit-github-social-preview-1280x640-dark.png` is the image to upload. GitHub takes the preview from the repository settings, not from this folder, so uploading it is a separate step. |
| Documentation site | `docs-site/docs-site-header.svg` as the design reference; icons from `icon/` and `docs-icons/` |
| Documentation site logo | `logo/spruit-lockup-horizontal.svg`, and `logo/spruit-lockup-horizontal-dark.svg` in the dark theme |
| Documentation site glyphs | `docs-icons/<name>-24.svg`, and `docs-icons/<name>-24-dark.svg` in the dark theme; the home page shows all nine |
| Documentation site favicon | `icon/spruit-icon-32-dark.png` |
| Documentation site type | IBM Plex Sans Regular, Italic and SemiBold (`@ibm/plex-sans@1.3.6`), and IBM Plex Mono Regular (`@ibm/plex-mono@2.5.0`). `docs/site/template/public/fonts/` holds the unmodified WOFF2 files from IBM's releases and their licence, the SIL Open Font License 1.1. |

The packages, the site and the Rust documentation use dark icon PNGs, on the deep-teal tile. The
Rust documentation links them on `main`, in this folder, so documentation built before the folder
moved here from `docs/brand/` links paths that are no longer on `main`.

## Colour

Two themes, each with five roles: a Base and four others. Board 02
([`boards/02-color-and-type.png`](boards/02-color-and-type.png)) shows each of the four against
its theme's Base, with its contrast ratio.

| Role | Light theme | Dark theme |
| --- | --- | --- |
| Base (background) | `#F5F4EE` | `#102B2C` |
| Water (the mark, primary) | `#17625A` | `#B9E8DB` (*Foam*) |
| Sandstone (accent) | `#885037` | `#E6AD8A` |
| Text | `#102B2C` | `#F5F4EE` |
| Muted | `#4F6260` | `#A9C1BC` |

There is no pure white and no pure black. Three supporting colours, also on board 02, appear in
some artwork:

| Supporting colour | Value | Example |
| --- | --- | --- |
| Line, dark | `#2E4D4C` | the grid and rule lines on the dark GitHub social preview |
| Line, light | `#CED8D0` | the border of the documentation site header |
| Surface, light | `#E6EEE8` | a panel in the documentation site header |

The light app icon is Water `#17625A` on a Base `#F5F4EE` tile; the dark app icon is Foam
`#B9E8DB` on a Base `#102B2C` tile.

## Type

- **IBM Plex Sans:** SemiBold for headings, Regular for body text.
- **IBM Plex Mono:** Regular for code and technical labels.

Both typefaces are under the SIL Open Font License. The lettering in every asset is outlined, so
no asset needs the fonts installed.

## Usage

From the Brand usage board ([`boards/07-brand-usage.png`](boards/07-brand-usage.png)):

| Topic | Guidance |
| --- | --- |
| Message | **Multiple sources. One continuous stream.** Event Hubs Capture and the live feed are the sources today. |
| Logo choice | Use the horizontal lockup by default. Use the stacked lockup in narrow spaces. Use the mark alone when the name is already clear or space is tight. |
| Clear space and small sizes | A channel is one of the mark's two bands, shown on its construction grid on [board 01](boards/01-identity.png). Leave at least one channel thickness of clear space around the mark or lockup. At 16 px, use the dedicated favicon rather than shrinking a lockup. |
| Colour | Use the approved light and dark pairings above. Keep the mark flat and single-colour; use Sandstone as an accent. |
| Type and icons | Use IBM Plex Sans for headings and body, and IBM Plex Mono for code. Use the 24 px documentation icons at their native size where practical. |
| Avoid | Don't stretch, rotate, outline or add effects to the mark. Don't place it on a busy or low-contrast background. |

The tagline, exactly: **Multiple sources. One continuous stream.**

## File names

- Names are lower case, with hyphens and no spaces, so that they work in URLs, package manifests
  and Markdown links.
- **`-dark`** means the file is for a dark background, and the same name without it is for a
  light one. It comes after a size (`spruit-icon-128-dark`), except in `spruit-symbol-simple`,
  where it comes before one (`spruit-symbol-simple-dark-16`), and it comes before `@2x`. For an
  icon on a square tile, the name without `-dark` is the light tile and `-dark` the dark tile. The
  one-colour files below have no `-dark` versions.
- **`-mono-ink`** has every shape in Text `#102B2C`; **`-mono-white`** has every shape in
  `#F5F4EE`. Use them where only one colour is possible.
- **`@2x`** is a logo PNG at twice the size of the file without it.
- A size in the name, such as `-128` or `-1280x640`, is the image's size in pixels.

Prefer the SVG wherever it is accepted. A PNG with an SVG of the same name has that SVG's size,
unless its name gives another.

## Masters (`source/`)

SVG only, each on a 512 × 512 canvas: the starting point for any new size.

| File | Content |
| --- | --- |
| `spruit-symbol.svg` | The mark in Water, placed as in the 512 px icon, with no background |
| `spruit-symbol-tight.svg` | The same mark, 480 px wide, centred |
| `spruit-symbol-mono-ink.svg`, `spruit-symbol-mono-white.svg` | The mark in one colour |
| `spruit-icon.svg` | The light app icon: Water on a Base tile |
| `spruit-icon-dark.svg` | The dark app icon: Foam on a deep-teal tile |

## Logo (`logo/`)

The five logos in the table come as SVG, a 1× PNG and an `@2x` PNG, in the light and `-dark`
versions. The lockups also come as `-mono-ink` and `-mono-white`. All logo files have transparent backgrounds.

| Base name | Size (px) | Versions |
| --- | --- | --- |
| `spruit-lockup-horizontal` | 232 × 76 | light, `-dark`, `-mono-ink`, `-mono-white` |
| `spruit-lockup-horizontal-tagline` | 359 × 100 | light, `-dark`, `-mono-ink`, `-mono-white` |
| `spruit-lockup-stacked` | 136 × 119 | light, `-dark`, `-mono-ink`, `-mono-white` |
| `spruit-wordmark` | 200 × 72 | light, `-dark` |
| `spruit-symbol` | 120 × 98 | light, `-dark` |

The **simple mark** is a heavier version of the mark for small sizes, the one the 16 and 32 px
icons use. `spruit-symbol-simple` comes as a 48 × 48 SVG and as PNGs 16, 32, 48 and 96 px wide
(for example `spruit-symbol-simple-32.png`), in the light, `-dark`, `-mono-ink` and `-mono-white`
versions (for example `spruit-symbol-simple-dark-32.png`).

## App and package icons (`icon/`)

Every icon is a square with its own opaque tile. Most come in the light version and the `-dark`
version, as SVG and PNG. `favicon.svg` comes only as a light SVG, the two `.ico` files hold PNGs
only, and the NuGet package icons come only in the `-dark` version.

| Base name | Size (px) | Use |
| --- | --- | --- |
| `spruit-icon-16` … `spruit-icon-512` | 16, 32, 64, 128, 192, 256 and 512 | the app icon; 16 and 32 use the simple mark |
| `favicon-48` | 48 × 48 | favicon, with the simple mark |
| `favicon.svg` | 48 × 48 | SVG favicon, with the simple mark |
| `favicon.ico`, `favicon-dark.ico` | 16, 32 and 48 in one file | favicon for sites that need an `.ico` |
| `apple-touch-icon-180` | 180 × 180 | home-screen icon; full bleed, no rounded corners |
| `spruit-maskable-512` | 512 × 512 | maskable app icon; the whole mark inside the centred circle of 80 % of the width |
| `spruit-profile-1024` | 1024 × 1024 | profile picture; the mark inside the centred circle, since profile pictures are cropped round |

### NuGet package icons

Each is the dark app icon at 128 px, unchanged, with one small Sandstone sign above the mark's
lower channel. They come as SVG and PNG, in the dark version only, because a NuGet package holds
one icon. A project names its icon in one line of its project file, in a `PropertyGroup`; for example,
`<PackageIcon>spruit-icon-core-128-dark.png</PackageIcon>`. Without that line, its package ships
`spruit-icon-128-dark.png`.

| Package | Base name | Sign | Why |
| --- | --- | --- | --- |
| `Spruit.Core` | `spruit-icon-core-128-dark` | a disc | the one centre that the other packages build on |
| `Spruit.EventHubs` | `spruit-icon-eventhubs-128-dark` | two offset bars | events from files and live events, joined into one stream |
| `Spruit.EventHubs.Testing` (planned) | `spruit-icon-eventhubs-testing-128-dark` | three staggered bars | the offset bars of `Spruit.EventHubs`, with a third bar for an extra event in a simulated stream |
| `Spruit.Coordination.Blobs` (planned) | `spruit-icon-coordination-blobs-128-dark` | a hollow square | one owner for a partition group, and its checkpoints |
| `Spruit.FSharp` (planned) | `spruit-icon-fsharp-128-dark` | two squares on a diagonal | one value in, the next value out: a function |
| `Spruit.FSharp.Testing` (planned) | `spruit-icon-fsharp-testing-128-dark` | three staggered squares | the squares of `Spruit.FSharp`, now three and staggered, for sample events that F# tests run through the real reader in a simulated Event Hubs |
| `Spruit.Reactive` (planned) | `spruit-icon-reactive-128-dark` | an upright on a base line | an event arriving on a timeline |
| `Spruit.Tool` (planned) | `spruit-icon-tool-128-dark` | a stepped funnel | a whole stream goes in, and the part you asked for comes out |
| `Spruit.Trill` (planned) | `spruit-icon-trill-128-dark` | three steps | a result that builds up as time passes |

## Social images (`social/`), README banner (`readme/`) and slides (`slides/`)

Each comes as SVG and PNG, in the light version and the `-dark` version, with its own opaque
background.

| File | Size (px) | Meant for |
| --- | --- | --- |
| `social/spruit-github-social-preview-1280x640` | 1280 × 640 | the repository's social preview; GitHub needs the PNG |
| `social/spruit-docs-open-graph-1200x630` | 1200 × 630 | link previews of the documentation site; what matters is inside the centred 1200 × 600 |
| `social/spruit-link-card-1200x630` | 1200 × 630 | a simpler link card: the lockup and the tagline |
| `social/spruit-linkedin-cover-1128x191` | 1128 × 191 | a LinkedIn page cover, and the banner of the package READMEs |
| `social/spruit-social-header-1500x500` | 1500 × 500 | a social profile header |
| `readme/spruit-readme-banner-1280x640` | 1280 × 640 | the README's banner, in the GitHub social preview's design: the wordmark and the tagline, and the mark on its construction grid as a diagram of Event Hubs Capture and a live feed joining into one stream |
| `slides/spruit-slide-title-background-1920x1080` | 1920 × 1080 | a title-slide background with room for a title |
| `slides/spruit-slide-content-background-1920x1080` | 1920 × 1080 | a background for content slides |

## Documentation icons (`docs-icons/`)

*A line vocabulary for event streams*: nine 24 × 24 glyphs with a 1.75 px stroke, one per
idea in the stream model. Each comes as SVG and PNG on a transparent background. `<name>-24` is
the light-theme glyph in Water; `<name>-24-dark` is the dark-theme glyph in Foam. Use them at
their native size where practical.

| Name | Meaning |
| --- | --- |
| `partition` | Independent lane of events |
| `archive` | Stored event history |
| `live-stream` | Incoming event feed |
| `seam` | Join between archive and live |
| `gap` | Missing range of events |
| `watermark` | Progress boundary in event time |
| `group` | Set of related items. In Spruit the glyph stands for a partition group: a set of partitions merged into one stream |
| `merge` | Multiple inputs joined into one |
| `checkpoint` | Saved consumer position |

## Integration icons (`docs-icons/`)

Source-system pictograms for the documentation: one for Azure Event Hubs and one for Kafka.
They are Spruit's own documentation pictograms, not vendor logos. They follow the glyphs'
rules: a 1.75 px stroke at 24 px, with round caps and joins, on a transparent
background. Each comes at eight sizes (16, 24, 32, 64, 128, 192, 256 and 512 px), as SVG and PNG:

- Light theme, in Water `#17625A`: `<name>-<size>`, for example `azure-event-hubs-24.svg`.
- Dark theme, in Foam `#B9E8DB`: `<name>-<size>-dark`, for example `kafka-24-dark.png`.

| Name | Source system | Meaning |
| --- | --- | --- |
| `azure-event-hubs` | Azure Event Hubs | Multiple producers feeding an ingestion hub |
| `kafka` | Kafka | Ordered event records across partitions |

One known flaw: at 16 px the Kafka PNGs render soft, because each 1 px dash straddles two pixel
rows at about 60 % opacity. In documentation, prefer the Kafka pictogram at 24 px or larger.

## Documentation site (`docs-site/`)

| File (`.svg` and `.png`) | Size (px) | Theme |
| --- | --- | --- |
| `docs-site-header` | 840 × 128 | Light; a mock-up of the documentation site's header bar, used as the design reference |

## Presentation boards (`boards/`)

The identity's boards, as PNG, for an overview.

| File | Board |
| --- | --- |
| [`01-identity.png`](boards/01-identity.png) | 01 · Spruit identity: the confluence, its construction, the wordmark and the lockups |
| [`02-color-and-type.png`](boards/02-color-and-type.png) | 02 · Color and type: the light and dark palettes with contrast ratios, the supporting colours, and the typefaces |
| [`03-documentation-icons.png`](boards/03-documentation-icons.png) | 03 · Documentation icons: the nine glyphs, enlarged and at actual size |
| [`03-integration-icons.png`](boards/03-integration-icons.png) | 03 · Iconography / Integrations: the two integration pictograms in both themes |
| [`04-applications.png`](boards/04-applications.png) | 04 · Applications: social preview, package icon, documentation site header and favicon |
| [`05-brand-icons.png`](boards/05-brand-icons.png) | 05 · Spruit brand icons: the dark app icon at its seven sizes |
| [`06-dark-theme-assets.png`](boards/06-dark-theme-assets.png) | 06 · Dark-theme assets: the dark-theme files for GitHub and the documentation site (horizontal lockup, wordmark, confluence mark and the nine glyphs) |
| [`07-brand-usage.png`](boards/07-brand-usage.png) | 07 · Brand usage: the guidance under [Usage](#usage) |

## Missing

Nothing known. Every logo and icon in `logo/` and `icon/` has a light and a `-dark` version, except the
one-colour `-mono-ink` and `-mono-white` files, `icon/favicon.svg`, which is light only, and the NuGet
package icons, which are dark only.

## Checks

[`MANIFEST.tsv`](MANIFEST.tsv) lists every file here that git tracks or would add, except this
README and the manifest itself, with its size and sha256. `just repo-check` runs
[`tools/brand/check.py`](../tools/brand/check.py), which fails if a file differs from its
line, is missing or is not listed. Where no `python3` command runs Python 3.9 or later, `just
repo-check` skips it with a warning; CI always runs it. When the maintainers add or replace an asset, they
update the manifest in the same commit: `python3 -I tools/brand/check.py --print` prints it for
the files as they are.

`just repo-check` also runs [`tools/brand/check_assets.py`](../tools/brand/check_assets.py),
which checks what the files contain: their names; that every required file is here and every
other file is one it allows; that SVGs carry no text, fonts, images, scripts, links outside the
file or editor metadata, and use only the palette, apart from the contents of a clip path that
nothing outside it draws; PNG sizes and corners; and light and dark pairs. It runs
[`tools/brand/pack_favicon.py`](../tools/brand/pack_favicon.py) with `--check` too, which fails
if either `.ico` file differs from the PNGs it packs. After those PNGs are re-exported,
`python3 -I tools/brand/pack_favicon.py` packs both `.ico` files again.

## Using the name and logo

Peter Shrosbree owns these assets and licenses them to the project. Like the rest of the project's own material outside `dotnet/`, they are
licensed under `MIT OR Apache-2.0` ([decision 0024](../docs/decisions/0024-brand-assets-ownership-licence-and-use.md)); the
full terms are in the licence you choose. Each NuGet package ships its icon under MIT. Separately from the
licence, the project lets anyone use the name and logo to refer to Spruit, or to say that something works with
it, as long as the use does not suggest that the project endorses another product. The guidance above shows how
the assets are meant to look.
