# Documentation site

The source of Spruit's documentation site, published on GitHub Pages at
<https://pcshrosbree.github.io/spruit/>. The site is built with [DocFX](https://dotnet.github.io/docfx/)
and publishes the design, the specification, the decision records and the API reference of both
implementations. Each text has one copy in this repository: the site reads `docs/design/`,
`spec/` and `docs/decisions/` where they are. Only the pages that exist solely on the site, and
the navigation, live here. The writing conventions, and the rules for guide pages and their
examples, are in the [documentation guide](../contributing/documentation.md).

The site's workflow is [`.github/workflows/pages.yml`](../../.github/workflows/pages.yml). It
builds and checks the site on every pull request that touches the documentation or the code the
API reference is built from, and deploys it on a push to `main`.

## Layout

| Path | What it is |
| --- | --- |
| `src/` | The pages that exist only on the site, and the navigation. `src/toc.yml` is the top bar; each section's `toc.yml` (`src/concepts/toc.yml` and so on) is its sidebar. |
| `template/` | Extends DocFX's modern template with Spruit's palette and type, IBM Plex (self-hosted in `template/public/fonts/` with its licence, the SIL Open Font License), the light and dark lockups (`template/public/main.js` adds the dark one, and the stylesheet shows the one that matches the theme), an icon link to the repository, and the link rewriting described below. |
| `docfx.json` | The DocFX build: which folders become which section, the .NET API metadata, and the resources. |
| `dotnet-tools.json` | The DocFX version the build uses, restored with `dotnet tool restore`. It is kept apart from the repository's `.config/dotnet-tools.json`, so that the .NET checks do not download DocFX, and a DocFX update does not touch their cache. |
| `Spruit.Docs.Tests/` | The docs tests (xUnit v3 on Microsoft.Testing.Platform): the navigation, `urls.txt`, and every relative link, anchor and code include. `Directory.Build.props` and `Directory.Packages.props` here give it the settings and package versions of `dotnet/`. It is not in `dotnet/Spruit.slnx`. |
| `urls.txt` | The page URLs the site must keep serving: add to it, never remove from it. `UrlInventoryTests` requires it to hold the site's first URLs, which the test lists itself, and the URL of every page now in the build. It cannot tell when a later page's line and the page are deleted together. |
| `build.sh` | Builds the site into `_site/`. See below. |
| `check-site.mjs` | Serves `_site/` under `/spruit/`, as GitHub Pages does, and checks it in headless Chrome. See below. |

| Section | Built from | Published at |
| --- | --- | --- |
| Guide | `src/guide/` | `guide/` |
| Concepts | `docs/design/` | `concepts/` |
| Specification | `spec/` | `specification/` |
| Decisions | `docs/decisions/`, except the template | `decisions/` |
| API reference | `src/api/`; the .NET reference from `dotnet/src`; rustdoc's output for `rust/crates` | `api/`, `api/dotnet/`, `api/rust/` |

## The build

`build.sh` runs these steps:

1. **Rust API reference.** `cargo doc --workspace --all-features --no-deps` writes to
   `obj/cargo/doc/`, with rustdoc warnings as errors. DocFX publishes that folder as
   `api/rust/`, so it checks the site's links into it.
2. **DocFX.** The metadata step generates the .NET API reference from the projects in
   `dotnet/src`, for `net10.0`, into `obj/api/dotnet/`. The build step then builds the site with
   `--warningsAsErrors`.
3. **Clean-up.** The template's source maps, which no page loads, are removed.
4. **404 page.** GitHub Pages answers every missing address under the site, such as
   `/spruit/concepts/missing.html`, with `404.html`, so that page's links must not depend on
   the address. The build gives it the base `/spruit/` and makes its two contents paths
   absolute, and fails if the template's 404 page changes so that it cannot.

**Links to repository files.** A design page may link to a file that is not on the site, such
as a contributor guide. DocFX leaves such a link as written and warns about it, so `docfx.json`
lowers that warning (`InvalidFileLink`) to information, and the template
(`template/conceptual.extension.js`) points the link at the file on GitHub. In return,
`LinkTests` checks that every relative link names a published page, a rustdoc page of a crate
that exists, or a file or folder in the repository; and every anchor and code include.

## The checks

`check-site.mjs` checks the built site:

- every URL in `urls.txt` is served. A DocFX page must hold one article with text and must not
  redirect; a URL under `api/rust/` must be a rustdoc page;
- the top bar lists the five sections in order, as `toc.json` does, and each link shows;
- the palette, the logo and the home page's nine documentation glyphs follow the reader's light
  or dark preference, and IBM Plex Sans, the logo and the glyphs load;
- once the search index is ready, a search for "invariants" lists the invariants page;
- at a nested missing address, the 404 page is answered with status 404, and its styles,
  scripts, fonts, logo and top bar all load.

## Build and check

Prerequisites: the .NET SDK named in `global.json` and the .NET 10 runtime, the Rust toolchain,
`just`, Node 22 or later, and Chrome or Chromium. `build.sh` restores DocFX itself.

```sh
just docs-test      # the docs tests
just docs-build     # build the site into docs/site/_site
just docs-check     # both, then check-site.mjs in Chrome (just docs-check chromium for Chromium)
just docs-serve     # serve the built site at http://localhost:8080/
```

`check-site.mjs` takes the site folder, then optionally the browser to run, a Chrome profile
folder and a folder for screenshots:

```sh
node docs/site/check-site.mjs docs/site/_site google-chrome
```

## Adding a page

1. Add the page under `src/`, or, for a design page, a decision or part of the specification,
   in its own folder.
2. List it once in its section's `toc.yml`.
3. Add its URL to `urls.txt`.

`just docs-test` fails until all three are done.
