# Spruit brand assets

These assets were designed separately, in Figma. They are copied here byte for byte; only the
file names change, to plain ASCII without spaces, so that they work in URLs, package manifests
and Markdown links. [`tools/brand/import.py`](../../tools/brand/import.py) does the copying and
holds the mapping from each exported name to its name here; run it on a new export folder rather
than copying by hand.

Do not alter, redraw or recolour an asset. If something is missing, ask for it rather than
making one.

## Usage

From the Brand usage board ([`boards/07-brand-usage.png`](boards/07-brand-usage.png)):

| Topic | Guidance |
| --- | --- |
| Message | **Multiple sources. One continuous stream.** The archive and the live feed are examples, not a limit. |
| Logo choice | Use the horizontal lockup by default, the stacked lockup in narrow spaces, and the mark alone when the name is already clear or space is tight. |
| Clear space and small sizes | Leave at least one channel thickness of clear space around the mark or lockup. At 16 px, use the dedicated favicon rather than shrinking a lockup. |
| Colour | Use the approved light and dark pairings below. Keep the mark flat and single-colour; use Sandstone as an accent. |
| Type and icons | Use IBM Plex Sans for headings and body, and IBM Plex Mono for code. Use the 24 px documentation icons at their native size where practical. |
| Avoid | Don't stretch, rotate, outline or add effects to the mark. Don't place it on a busy or low-contrast background. |

## Colour

Two themes, each with five roles. The design file checks every role against its theme's base
for WCAG AA contrast.

| Role | Light theme | Dark theme |
| --- | --- | --- |
| Base (background) | `#F5F4EE` | `#102B2C` |
| Water (the mark, primary) | `#17625A` | `#B9E8DB` |
| Sandstone (accent) | `#885037` | `#E6AD8A` |
| Text | `#102B2C` | `#F5F4EE` |
| Muted | `#4F6260` | `#A9C1BC` |

The Brand usage board names the light mint `#B9E8DB` *Foam*. The app icon is the dark pairing:
Foam `#B9E8DB` on Base `#102B2C`.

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

"A line vocabulary for event streams": nine 24 × 24 glyphs drawn with a 1.75 px stroke, one per
idea in the stream model, each as SVG and PNG on a transparent background. `<name>-24` is the light-theme glyph in Water;
`<name>-24-dark` is the dark-theme glyph in Foam. Use them at their native size where
practical.

| Name | Exported as (light / dark) | Meaning (from the design file) |
| --- | --- | --- |
| `partition` | `Partition · 24px` / `spruit-partition-dark` | Independent lane of events |
| `archive` | `Archive · 24px` / `spruit-archive-dark` | Stored event history |
| `live-stream` | `Live stream · 24px` / `spruit-live-stream-dark` | Incoming event feed |
| `seam` | `Seam · 24px` / `spruit-seam-dark` | Join between archive and live |
| `gap` | `Gap · 24px` / `spruit-gap-dark` | Missing range of events |
| `watermark` | `Watermark · 24px` / `spruit-watermark-dark` | Progress boundary in event time |
| `group` | `Group · 24px` / `spruit-group-dark` | Set of related items |
| `merge` | `Merge · 24px` / `spruit-merge-dark` | Multiple inputs joined into one |
| `checkpoint` | `Checkpoint · 24px` / `spruit-checkpoint-dark` | Saved consumer position |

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
| [`04-applications.png`](boards/04-applications.png) | 04 · Applications: social preview, package icon, documentation site header and favicon |
| [`05-brand-icons.png`](boards/05-brand-icons.png) | 05 · Spruit brand icons: the app icon at its seven sizes |
| [`06-dark-theme-assets.png`](boards/06-dark-theme-assets.png) | 06 · Dark-theme assets: the twelve dark-theme files for GitHub and DocFX (horizontal lockup, wordmark, confluence mark and the nine glyphs) |
| [`07-brand-usage.png`](boards/07-brand-usage.png) | 07 · Brand usage: the guidance under [Usage](#usage) |

## Where each asset is used

| Use | Asset |
| --- | --- |
| README header | `logo/lockup-horizontal.svg`, and `logo/lockup-horizontal-dark.svg` in dark mode |
| NuGet package icon | `icon/spruit-icon-128.png` (NuGet needs a PNG or JPEG) |
| Rust documentation logo and favicon | `icon/spruit-icon-128.png`, `icon/spruit-icon-32.png` |
| GitHub repository social preview | `social/github-social-preview-1280x640.png` (uploaded in the repository settings) |
| Documentation site | `docs-site/docs-site-header.svg` as the design reference; icons from `icon/` and `docs-icons/` |
| Documentation site logo | `logo/lockup-horizontal.svg`, and `logo/lockup-horizontal-dark.svg` in the dark theme |
| Documentation site glyphs | `docs-icons/<name>-24.svg`, and `docs-icons/<name>-24-dark.svg` in the dark theme; the home page shows all nine |
| Documentation site favicon | `icon/spruit-icon-32.png` |
| Documentation site type | IBM Plex Sans Regular, Italic and SemiBold, and IBM Plex Mono Regular: unmodified WOFF2 files from IBM's releases `@ibm/plex-sans@1.3.6` and `@ibm/plex-mono@2.5.0`, with their licence, the SIL Open Font License 1.1, in `docs/site/template/public/fonts/` |

## Missing

- **A light-theme stacked lockup.** Only the dark one exists, so the stacked lockup cannot be
  used on light backgrounds. Its name here would be `logo/lockup-stacked`. Nothing uses the
  stacked lockup yet.
