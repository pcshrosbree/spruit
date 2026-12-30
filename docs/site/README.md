# Documentation site

> *This folder holds the DocFX source of Spruit's documentation site. The recipe
> `just docs-check` runs the docs tests, builds the site and checks it in a browser. A new page
> also needs an entry in its section's `toc.yml` and a line in `urls.txt`.*

This folder holds the source of Spruit's documentation site, published on GitHub Pages at
<https://pcshrosbree.github.io/spruit/>. The site is built with [DocFX](https://dotnet.github.io/docfx/)
and publishes the design, the specification, the decision records and the API reference of both
implementations.
It has been from the start; no comparison with other tools is on record. DocFX builds the
Markdown pages and the .NET reference, from the code, into one site, and publishes rustdoc's
output beside them.
The design, the specification and the decision records each have one copy in
this repository, and the site reads them where they are: from `docs/design/`, `spec/` and
`docs/decisions/`. This folder holds only the pages
written for the site, the navigation, the template, and the files that build and test the site.
The writing conventions, and the rules for guide pages and their examples, are in the
[documentation guide](../contributing/documentation.md).

The site's workflow is [`.github/workflows/pages.yml`](../../.github/workflows/pages.yml). It
builds and checks the site on every pull request that touches the documentation, the code the
API reference is built from, or the shared build files, and deploys it on a push to `main`.
Before the first deployment, set the repository's GitHub Pages source to **GitHub Actions**
(*Settings → Pages → Build and deployment → Source*); until then the deploy job fails.

## Layout

Paths in the first table are relative to this folder, `docs/site/`. In the second table, `src/`
is `docs/site/src/`, the other source paths start at the repository root, and the published paths
are relative to the site's root.

| Path | What it is |
| --- | --- |
| `src/` | The pages that exist only on the site, and the navigation. `src/toc.yml` is the top bar; each section's `toc.yml` (`src/concepts/toc.yml` and so on) is its sidebar. |
| `template/` | Extends DocFX's modern template with Spruit's palette, the IBM Plex typefaces, the light and dark lockups (the logo mark set with the Spruit wordmark), an icon link to the repository, the link rewriting described below, the look of a page's summary and status, and the drawing of the reader's states (`states-lane.js`). The fonts are self-hosted in `template/public/fonts/`, with their licence, the SIL Open Font License. `template/public/main.js` adds the dark lockup, sets the layout that Mermaid uses, remembers the language of the home page's example, adds the drawing's "Next state" button, and marks the tables that become lists on a narrow screen. The stylesheet shows the lockup that matches the theme. |
| `docfx.json` | The DocFX build: which folders become which section, the .NET API metadata, and the resources. The metadata's format is `mref`: with `apiPage`, names in the running text of the .NET reference are not links. In turn, `mref` leaves out the `?` of a reference type that can be null, such as `string?`, except in the declaration. |
| `api-filter.yml` | What the .NET reference leaves out: an attribute that silences an analyzer. |
| `.config/dotnet-tools.json` | The DocFX version the build uses, restored with `dotnet tool restore`. It is separate from the repository's own `.config/dotnet-tools.json`, so that the .NET checks do not download DocFX, and an update to DocFX alone does not touch their cache. It is in a `.config/` folder because Dependabot looks for a tool manifest at `.config/dotnet-tools.json`, in the directories it is given and their parents. |
| `Spruit.Docs.Tests/` | The docs tests (xUnit v3 on Microsoft.Testing.Platform): the navigation, `urls.txt`, and every relative link, anchor and code include. The `Directory.Build.props` and `Directory.Packages.props` in `docs/site/` give the test project the build settings and package versions of `dotnet/`. It is not part of `dotnet/Spruit.slnx`. |
| `urls.txt` | The page URLs the site must keep serving: add to it, never remove from it. `UrlInventoryTests` keeps its own list of the site's first URLs. It requires `urls.txt` to hold every URL on that list and the URL of every page now in the build. It cannot notice when a later page and its line are deleted together. |
| `check-site.mjs` | Serves `_site/` under `/spruit/`, as GitHub Pages does, and checks it in headless Chrome. See below. |

| Section | Built from | Published at |
| --- | --- | --- |
| Guide | `src/guide/` | `guide/` |
| Samples | `src/samples/`, with code from `dotnet/samples/` and `rust/`, and outputs from `testdata/samples/expected/` | `samples/` |
| Concepts | `docs/design/` | `concepts/` |
| Specification | `spec/` | `specification/` |
| Decisions | `docs/decisions/`, except the template | `decisions/` |
| API reference: landing page | `src/api/` | `api/` |
| API reference: .NET | `dotnet/src` | `api/dotnet/` |
| API reference: Rust | rustdoc's output for `rust/crates` | `api/rust/` |

## Build and check

Every recipe needs `just`, and on Windows PowerShell 7 (`pwsh`). Beyond that:

| Recipe | Needs |
| --- | --- |
| `just docs-test` | the .NET SDK named in `global.json`, the .NET 10 runtime, git and a clone of the repository |
| `just docs-serve` | the .NET SDK |
| `just docs-build` | the .NET SDK and the Rust toolchain |
| `just docs-check` | all of those, Node 22 or later, and Chrome or Chromium |

The build restores DocFX itself. The build is the `docs-build` task of
[`tools/tasks.cs`](../../tools/tasks.cs), a C# program that the .NET SDK runs, so it needs no Bash
on Windows, no GNU sed, and no git: it also builds from a source archive.

```sh
just docs-test      # the docs tests
just docs-build     # build the site into docs/site/_site
just docs-check     # both, then check-site.mjs in Chrome (just docs-check chromium for Chromium)
just docs-serve     # serve the built site at http://localhost:8080/
```

Without a browser argument, `docs-check` runs Chrome from its standard place on Windows and
macOS, and `google-chrome` from the path elsewhere. To run another browser, pass its name or
full path, such as `just docs-check chromium`.

`check-site.mjs` takes the site folder first. Its optional arguments, in order, are the browser to
run, a Chrome profile folder and a folder for screenshots:

```sh
node docs/site/check-site.mjs docs/site/_site google-chrome
```

## Adding a page

1. Add the page in its folder, from the repository root: `docs/site/src/` for a page written only
   for the site, `docs/design/` for a design page, `docs/decisions/` for a decision record,
   `spec/` for part of the specification.
2. List it once in its section's `toc.yml`, `docs/site/src/<section>/toc.yml` (for a design
   page, `docs/site/src/concepts/toc.yml`).
3. Add its URL to `docs/site/urls.txt`.

`just docs-test` fails until all three are done.

## The build

`just docs-build` runs these steps:

1. **Rust API reference.** `cargo doc --workspace --all-features --no-deps` writes to
   `obj/cargo/doc/`, with rustdoc warnings as errors. DocFX publishes that folder as
   `api/rust/`. The docs tests check that each link into it names a crate in `rust/crates`;
   they do not check the page within the crate.
2. **DocFX.** The metadata step generates the .NET API reference from the projects in
   `dotnet/src`, for `net10.0`, into `obj/api/dotnet/`. The build step then builds the site with
   `--warningsAsErrors`. Before both, the build restores DocFX and compares two versions of
   Markdig, the Markdown parser: the one inside DocFX and the one the docs tests use
   (`Directory.Packages.props`). It fails if they differ, because the tests could then read links
   and heading ids differently from the site, or if it cannot tell which version DocFX contains.
   Dependabot leaves Markdig alone, so when a DocFX update brings another version, move Markdig
   by hand in the same pull request.
3. **Elk layout chunk.** Every file in `public/` whose name starts with `elk-` is removed: the
   template ships elkjs for mermaid's elk layout, and its licence terms are ones the site cannot
   meet ([decision 0021](../decisions/0021-third-party-code-on-the-documentation-site.md)).
   The build names each file it removes. `check-site.mjs` fails if one is served again, or if
   a page asks for the elk layout.
4. **Clean-up.** The template's other source maps, which no page loads, are removed.
5. **Empty code boxes.** DocFX gives no error when it does not find the region that a page includes: the page shows an empty
   box. The build reads the pages that DocFX wrote, names each one with an empty code box, and fails.
6. **404 page.** GitHub Pages answers every missing address under the site, such as
   `/spruit/concepts/missing.html`, with `404.html`, so that page's links must work from any
   address. The build sets the page's base URL to `/spruit/` and makes its two paths to the
   tables of contents (`docfx:navrel` and `docfx:tocrel`) absolute. If a change to the
   template's 404 page prevents any of these edits, the build fails.
7. **Content hashes.** GitHub Pages lets a browser keep each file for ten minutes. So somebody who comes back soon after an
   update could get the new page with the old styles. The build therefore adds a hash of the content to the addresses of
   `main.css`, `main.js`, `docfx.min.css` and `docfx.min.js` in every DocFX page. An import map does it for `main.js`, which a
   script of the template loads. If a DocFX page cannot be changed in this way, the build fails. A first visit
   with a new browser profile never shows the fault, since the cache is empty.

**Links to repository files.** A design page may link to a file that is not on the site, such
as a contributor guide. DocFX leaves such a link as written and gives an `InvalidFileLink`
warning. `docfx.json` lowers that warning to information, and the template
(`template/conceptual.extension.js`) points the link at the file on GitHub. To make up for the
lowered warning, `LinkTests` checks that every relative link names a published page, a rustdoc
page of a crate that exists (the crate only, not the page within it), or a file or folder in
the repository. What git ignores, such as build output, counts as missing, because a link to it works
on one machine only. `LinkTests` also checks every anchor into a Markdown page,
and that every code include names a file that exists and, when it names a region, a file that
has that region once and complete: its opening and closing markers, in order and in a form that DocFX reads in
the include's language (`CodeRegion.cs` lists the languages).

## The browser checks

`check-site.mjs` checks the built site:

- every URL in `urls.txt` is served. A DocFX page must hold one article with text and must not
  redirect; a URL under `api/rust/` must be a rustdoc page;
- no file whose name starts with `elk-` is served anywhere on the site, and no page or site
  script asks for mermaid's elk layout or loads an `elk-` file;
- every DocFX page says that it is in English (`lang="en"`);
- DocFX could link every name in the .NET reference;
- every DocFX page names its main styles and scripts with a hash of their content, and the browser asks for them that way on the home page and on a page one folder down;
- on the home page and the page of the reader, each choice under the drawing shows the text that has its name, and each language its own example;
- a flowchart and a state diagram on a page made for the check are drawn, and so is every diagram that
  a page of the site shows;
- the third-party notices are served, and every DocFX page's footer links to them;
- the top bar lists the six sections in the order of `toc.json`, and each link is visible;
- in windows from 768 pixels on, each name in the top bar stands on one line, and nothing goes beyond the edge;
- in windows up to 640 pixels, a wide table with longer texts is a list, with every column in sight. The browser still reports
  the same tables, rows and cells to a screen reader. Four pages are measured, at 320, 640 and 641 pixels, two of them with a table that stays as it is;
- the palette, the logo and the documentation glyphs follow the reader's light or dark preference.
  IBM Plex Sans, the logo and the glyphs load, and each glyph on the home page is the expected one, by name;
- in both themes, each kind of word in code that the template's styles name has a contrast of at least 4.5 to its ground,
  and keywords, strings, comments and plain code differ in colour. Two pages are measured, with every kind put into a block;
- once the search index is ready, a search for "invariants" lists the invariants page;
- at a nested missing address, the 404 page is served with status 404, and its styles,
  scripts, fonts, logo and top bar all load.
