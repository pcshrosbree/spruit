# Spruit brand assets

> **TL;DR:** This folder holds Spruit's logos, icons and design boards, copied byte for byte from
> the design file's exports. Changes submitted to Spruit must not alter them; import new exports
> with `tools/brand/import.py`.
> [Where each asset is used](#where-each-asset-is-used) gives the file for each use.

These assets were designed outside this repository, in Figma. They are copied here byte for
byte. Only the file names change. The new names are plain ASCII without spaces, so that they work
in URLs, package manifests and Markdown links. [`tools/brand/import.py`](../../tools/brand/import.py)
does the copying. It holds the mapping from each exported name to its file name here. Run it on a new
export folder rather than copying by hand.

In changes submitted to Spruit, do not alter, redraw or recolour an asset. If something is missing, ask the
maintainers for it rather than making one.

## Usage

The *mark* is the symbol on its own. The *wordmark* is the name "spruit" in its lettering. A
*lockup* combines the mark and the wordmark.

From the Brand usage board ([`boards/07-brand-usage.png`](boards/07-brand-usage.png)):

| Topic | Guidance |
| --- | --- |
| Message | **Multiple sources. One continuous stream.** The archive and the live feed are examples, not a limit. |
| Logo choice | Use the horizontal lockup by default. Use the stacked lockup in narrow spaces. Use the mark alone when the name is already clear or space is tight. |
| Clear space and small sizes | A channel is one of the mark's two bands, drawn on its construction grid on [board 01](boards/01-identity.png). Leave at least one channel thickness of clear space around the mark or lockup. At 16 px, use the dedicated favicon (`icon/spruit-icon-16.svg` or `.png`) rather than shrinking a lockup. |
| Colour | Use the approved light and dark pairings below. Keep the mark flat and single-colour; use Sandstone as an accent. |
| Type and icons | Use IBM Plex Sans for headings and body, and IBM Plex Mono for code. Use the 24 px documentation icons at their native size where practical. |
| Avoid | Don't stretch, rotate, outline or add effects to the mark. Don't place it on a busy or low-contrast background. |

## Using the name and logo

Peter Shrosbree made these assets. Like the rest of the project's own material outside `dotnet/`, they are
licensed under `MIT OR Apache-2.0` ([decision 0022](../decisions/0022-brand-assets-authorship-and-use.md)); the
full terms are in the licence you choose. The NuGet packages ship the icon under MIT. Separately from the
licence, the project lets anyone use the name and logo to refer to Spruit, or to say that something works with
it, as long as the use does not suggest that the project endorses another product. The guidance above shows how
the assets are meant to look.

## Colour

Two themes, each with five roles: a Base and four others. The design file checks each of those
four against its theme's Base for WCAG AA contrast.

| Role | Light theme | Dark theme |
| --- | --- | --- |
| Base (background) | `#F5F4EE` | `#102B2C` |
| Water (the mark, primary) | `#17625A` | `#B9E8DB` (*Foam*) |
| Sandstone (accent) | `#885037` | `#E6AD8A` |
| Text | `#102B2C` | `#F5F4EE` |
| Muted | `#4F6260` | `#A9C1BC` |

The Brand usage board calls the dark theme's Water colour *Foam*: the light mint `#B9E8DB`. The
app icon is the dark pairing: Foam `#B9E8DB` on Base `#102B2C`.

## Type

- **IBM Plex Sans:** SemiBold for headings, Regular for body text.
- **IBM Plex Mono:** Regular for code and technical labels.

Both typefaces are under the SIL Open Font License.

## Logo (`logo/`)

The mark is called *the confluence*. Every logo file is provided as SVG and as a 1× PNG; prefer
the SVG wherever it is accepted.

| File (`.svg` and `.png`) | Exported as | Size (px) | Theme |
| --- | --- | --- | --- |
| `lockup-horizontal` | `Horizontal lockup` | 232 × 76 | Light: Water mark, Text wordmark |
| `lockup-horizontal-dark` | `spruit-horizontal-dark` | 232 × 76 | Dark: Foam mark, off-white wordmark |
| `lockup-stacked` | `lockup-stacked-light` | 136 × 119 | Light: Water mark, Text wordmark |
| `lockup-stacked-dark` | `Stacked lockup` | 136 × 119 | Dark: Foam mark, off-white wordmark |
| `wordmark` | `Wordmark · spruit` | 200 × 72 | Light |
| `wordmark-dark` | `spruit-wordmark-dark` | 200 × 72 | Dark |
| `confluence-mark` | `Confluence mark` | 120 × 98 | Light: the mark alone |
| `confluence-mark-dark` | `spruit-confluence-mark-dark` | 120 × 98 | Dark: the mark alone |

All logo files have transparent backgrounds.

## App and package icon (`icon/`)

A Foam mark on a deep-teal square tile. The tile carries its own background, so the icon works
on light and dark backgrounds alike.

| File (`.svg` and `.png`) | Exported as | Size (px) |
| --- | --- | --- |
| `spruit-icon-16` | `spruit-icon-16`, and also `Favicon · 16 × 16` (byte-identical, stored once) | 16 × 16 |
| `spruit-icon-32` | `spruit-icon-32` | 32 × 32 |
| `spruit-icon-64` | `spruit-icon-64` | 64 × 64 |
| `spruit-icon-128` | `spruit-icon-128`, and also `Package icon · 128 × 128` (byte-identical, stored once) | 128 × 128 |
| `spruit-icon-192` | `spruit-icon-192` | 192 × 192 |
| `spruit-icon-256` | `spruit-icon-256` | 256 × 256 |
| `spruit-icon-512` | `spruit-icon-512` | 512 × 512 |

## Documentation icons (`docs-icons/`)

The design file calls these "A line vocabulary for event streams". There are nine 24 × 24
glyphs, drawn with a 1.75 px stroke, one per idea in the stream model. Each comes as SVG and PNG
on a transparent background. `<name>-24` is the light-theme glyph in Water; `<name>-24-dark` is
the dark-theme glyph in Foam. Use them at their native size where practical.

| Name | Exported as (light / dark) | Meaning (from the design file) |
| --- | --- | --- |
| `partition` | `Partition · 24px` / `spruit-partition-dark` | Independent lane of events |
| `archive` | `Archive · 24px` / `spruit-archive-dark` | Stored event history |
| `live-stream` | `Live stream · 24px` / `spruit-live-stream-dark` | Incoming event feed |
| `seam` | `Seam · 24px` / `spruit-seam-dark` | Join between archive and live |
| `gap` | `Gap · 24px` / `spruit-gap-dark` | Missing range of events |
| `watermark` | `Watermark · 24px` / `spruit-watermark-dark` | Progress boundary in event time |
| `group` | `Group · 24px` / `spruit-group-dark` | Set of related items. In Spruit the glyph stands for a partition group: a set of partitions merged into one stream |
| `merge` | `Merge · 24px` / `spruit-merge-dark` | Multiple inputs joined into one |
| `checkpoint` | `Checkpoint · 24px` / `spruit-checkpoint-dark` | Saved consumer position |

## Integration icons (`docs-icons/`)

Source-system pictograms for the documentation: one for Azure Event Hubs and one for Kafka. The
design file says they are "Spruit documentation pictograms, not vendor logos". They follow the
glyphs' drawing rules: a 1.75 px stroke at 24 px, with round caps and joins, on a transparent
background. Each comes at eight sizes (16, 24, 32, 64, 128, 192, 256 and 512 px), as SVG and PNG:

- Light theme, in Water `#17625A`: `<name>-<size>`, for example `azure-event-hubs-24.svg`,
  exported as `spruit-<name>-light-<size>px`.
- Dark theme, in Foam `#B9E8DB`: `<name>-<size>-dark`, for example `kafka-24-dark.png`, exported
  as `spruit-<name>-dark-<size>px`.

| Name | Source system | Meaning (from the design file) |
| --- | --- | --- |
| `azure-event-hubs` | Azure Event Hubs | Multiple producers feeding an ingestion hub |
| `kafka` | Kafka | Ordered event records across partitions |

One known flaw: at 16 px the Kafka PNGs render soft, because each 1 px dash straddles two pixel
rows at about 60 % opacity. In documentation, prefer the Kafka pictogram at 24 px or larger.

## Documentation site (`docs-site/`)

| File (`.svg` and `.png`) | Exported as | Size (px) | Theme |
| --- | --- | --- | --- |
| `docs-site-header` | `Docs site header` | 840 × 128 | Light; a mock-up of the documentation site's header bar, used as the design reference |

## Social (`social/`)

| File (`.svg` and `.png`) | Exported as | Size (px) | Theme |
| --- | --- | --- | --- |
| `github-social-preview-1280x640` | `GitHub social preview · 1280 × 640` | 1280 × 640 | Dark: carries its own Base background. GitHub needs the PNG. |

## Presentation boards (`boards/`)

The design file's boards, as PNG, for an overview of the identity. The SVG exports of the boards
are not stored here.

| File | Board |
| --- | --- |
| [`01-identity.png`](boards/01-identity.png) | 01 · Spruit identity: the confluence, its construction, the wordmark and the lockups |
| [`02-color-and-type.png`](boards/02-color-and-type.png) | 02 · Color and type: the light and dark palettes with contrast ratios, and the typefaces |
| [`03-documentation-icons.png`](boards/03-documentation-icons.png) | 03 · Documentation icons: the nine glyphs, enlarged and at actual size |
| [`03-integration-icons.png`](boards/03-integration-icons.png) | 03 · Iconography / Integrations: the two integration pictograms in both themes |
| [`04-applications.png`](boards/04-applications.png) | 04 · Applications: social preview, package icon, documentation site header and favicon |
| [`05-brand-icons.png`](boards/05-brand-icons.png) | 05 · Spruit brand icons: the app icon at its seven sizes |
| [`06-dark-theme-assets.png`](boards/06-dark-theme-assets.png) | 06 · Dark-theme assets: the twelve dark-theme files for GitHub and DocFX (horizontal lockup, wordmark, confluence mark and the nine glyphs) |
| [`07-brand-usage.png`](boards/07-brand-usage.png) | 07 · Brand usage: the guidance under [Usage](#usage) |

## Where each asset is used

| Use | Asset |
| --- | --- |
| README header | `logo/lockup-horizontal.svg`, and `logo/lockup-horizontal-dark.svg` in dark mode |
| NuGet package icon | `icon/spruit-icon-128.png` (NuGet needs a PNG or JPEG) |
| Rust documentation logo | `icon/spruit-icon-128.png` |
| Rust documentation favicon | `icon/spruit-icon-32.png` |
| GitHub repository social preview | `social/github-social-preview-1280x640.png` (uploaded in the repository settings) |
| Documentation site | `docs-site/docs-site-header.svg` as the design reference; icons from `icon/` and `docs-icons/` |
| Documentation site logo | `logo/lockup-horizontal.svg`, and `logo/lockup-horizontal-dark.svg` in the dark theme |
| Documentation site glyphs | `docs-icons/<name>-24.svg`, and `docs-icons/<name>-24-dark.svg` in the dark theme; the home page shows all nine |
| Documentation site favicon | `icon/spruit-icon-32.png` |
| Documentation site type | IBM Plex Sans Regular, Italic and SemiBold (`@ibm/plex-sans@1.3.6`), and IBM Plex Mono Regular (`@ibm/plex-mono@2.5.0`). `docs/site/template/public/fonts/` holds the unmodified WOFF2 files from IBM's releases and their licence, the SIL Open Font License 1.1. |

## Missing

Nothing known. Every logo has a light and a dark variant, in SVG and PNG.
