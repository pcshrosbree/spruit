# Documentation

> *Document every public item. In Markdown, use sentence-case headings, a language on
> every code fence and relative links. Record design decisions by copying the template in
> `docs/decisions/`. `just repo-check` checks spelling and Markdown style, `just links` checks
> local links and anchors, and `just docs-check` builds and checks the documentation site.*

## Where documentation lives

| What | Where |
| --- | --- |
| Project overview, building, licence | [`README.md`](../../README.md) |
| How to contribute | [`CONTRIBUTING.md`](../../CONTRIBUTING.md) and the guides in this folder |
| The design: goals, invariants, architecture, reader, merge, coordination | [`docs/design/`](../design/README.md) |
| Design decisions | [`docs/decisions/`](../decisions/README.md), one numbered record each |
| The specification both implementations follow | [`spec/`](../../spec/README.md) |
| Golden test data and its provenance | [`testdata/`](../../testdata/README.md) |
| Brand assets | [`assets/`](../../assets/README.md) |
| Rust API | `///` and `//!` comments, published by rustdoc |
| .NET API | XML doc comments (`///`) |
| Each package's own page on crates.io or NuGet | The `README.md` beside the crate or project |
| Change logs | [`dotnet/CHANGELOG.md`](../../dotnet/CHANGELOG.md), and a `CHANGELOG.md` beside each crate |
| The documentation site: its own pages, navigation, build and checks | [`docs/site/`](../site/README.md) |

## API documentation

- Every public item has a doc comment: what it does, its errors or exceptions, and anything a
  caller must uphold. `just rust-clippy` fails on a missing one, and so does the build of a C# library project.
  F# libraries generate documentation, but missing comments are checked in review until an
  F# package exists to configure that check for.
  .NET test classes and methods are exempt: their names say what they check.
- Include a short example where it helps. Rust examples in doc comments are doctests: they must
  compile and run, or be marked `no_run` or `ignore` with the reason.
- Document ownership and lifetime rules wherever a caller can get them wrong, such as how long
  an event body stays valid.
- Comments explain *why*, and describe the code as it is now. History belongs in commits, pull
  requests and decision records, not in comments.

The [Rust](rust.md) and [.NET](dotnet.md) guides give each language's conventions.

## Writing conventions

- **English** is British: *colour*, *behaviour*, and *licence* as a noun. Names in code, and
  quotations, keep their own spelling. `typos` accepts both spellings, so look for this in review.
- **Headings** in sentence case, one `#` heading per page, and no skipped levels (for example,
  `##` straight to `####`).
- **Voice:** imperative in instructions ("Run `just check`", not "You can run `just check`").
- **Code blocks** always name their language, such as `rust`, `csharp`, `fsharp`, `sh`, `toml`,
  `json`, `yaml` or `text`.
- **Links** between files in this repository are relative (`../decisions/README.md`), so they
  work on GitHub and in a clone.
- **Constraint language.** Say which kind of rule you mean. *Must*, *never* and *always* are
  hard rules: breaking one breaks something. *Prefer*, *by default* and *usually* are
  conventions: a reasoned exception is fine.
- **Status.** A page that describes something not yet built says so near the top, for example
  `> **Status:** design; not implemented yet.` Update it in the same pull request that
  implements what the page describes.
- **What is built and not yet public:** the table in the [roadmap](../../ROADMAP.md#where-to-start) has the full list. The README of a package or crate
  names the main parts of its own. The main README and the site's home page name only the larger steps, and link to the
  table. So they change only when a larger step is done, or when a sentence there is no longer true.
- **Summary.** A page that opens with a summary puts it in a quote block, in italics, with no
  label:

  ```markdown
  > *Read the invariants before you change behaviour; they are design decisions.*
  ```

  Each paragraph of the block, or each item of a list in it, is in italics of its own. Write the
  emphasis with `*`, as elsewhere. Inline code, links and bold inside it keep their own marks. A
  term the summary itself emphasises keeps its `*` too, and so stays in italics. This holds on
  every Markdown page, `AGENTS.md` and the skills included.
- **Line endings** are LF, which [`.gitattributes`](../../.gitattributes) enforces.
- **Code examples** are self-contained, use the current API, and say which target framework
  or crate feature they need when it matters.
- Spell the project **Spruit**, with a capital S, in prose. Package names keep their own form:
  `Spruit.Core`, `spruit-core`.

## The documentation site

The site at <https://pcshrosbree.github.io/spruit/> is built with [DocFX](https://dotnet.github.io/docfx/)
and published from `main` by the Docs workflow, [`pages.yml`](../../.github/workflows/pages.yml).
[`docs/site/README.md`](../site/README.md) describes its build and its checks.

| Section | Source |
| --- | --- |
| Guide | `docs/site/src/guide/` |
| Samples | `docs/site/src/samples/`, with code from `dotnet/samples/` and `rust/`, and outputs from [`testdata/samples/`](../../testdata/samples/README.md) |
| Concepts | [`docs/design/`](../design/README.md) |
| Specification | [`spec/`](../../spec/README.md) |
| Decisions | [`docs/decisions/`](../decisions/README.md), except the template |
| API reference | `docs/site/src/api/`, with the .NET reference generated from `dotnet/src` and the Rust reference generated by rustdoc |

- **One copy of each text.** The site publishes the design, the specification and the
  decisions from their own folders. Never copy a page into `docs/site/`. Pages that exist only on the site, and
  every `toc.yml`, live under `docs/site/src/`.
- **Links** stay relative, as everywhere. A link to a published page becomes a link on the site;
  a link to any other file in the repository, such as a contributor guide, becomes a link to that
  file on GitHub.
- **A new page** on the site needs one entry in its section's `toc.yml`, where each page appears
  exactly once. It also needs a line with its URL in [`docs/site/urls.txt`](../site/urls.txt).
  Lines are added to `urls.txt` and never removed, because other sites link to those URLs. Open
  an issue before you move or delete a published page.
- **The API reference** on the site is built from `main`, so it describes unreleased code.
  Released crates are documented on docs.rs.
- **Documentation glyphs** from [`assets/docs-icons/`](../../assets/README.md) are published with
  the site, in a light and a dark variant. A page includes both variants of a glyph, and the site
  shows the one that matches the reader's theme:

  ```html
  <img class="glyph only-light" src="../../../assets/docs-icons/seam-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../../assets/docs-icons/seam-24-dark.svg" alt="" width="24" height="24">
  ```

  The `src` path is relative to the page: `../../../assets/` is right for a page directly in
  `docs/site/src/`. Add or remove one `../` for each folder deeper or shallower. The link tests
  report a path that does not resolve.
- **Mermaid diagrams** on the site cannot use the `elk` layout. The site does not ship elkjs, the
  library behind it, because its licence terms are ones the site cannot meet
  ([decision 0021](../decisions/0021-third-party-code-on-the-documentation-site.md)). The site check fails on a page that asks for it.
  The site's Mermaid takes `elk` for a flowchart or a state diagram, among others, if no layout is set, so
  [`main.js`](../site/template/public/main.js) sets `dagre` for the whole site. An author has nothing to set. The site check also
  fails if a diagram on a page is not drawn.

### The look of a page

- **The top of a page.** The site shows the opening summary, a block quote in italics, as a list with one sentence to a line,
  and the block quote that begins with "Status:" as a dashed box. Write both as plain Markdown, as every page does. The template
  does the rest ([`conceptual.extension.js`](../site/template/conceptual.extension.js)). A status that is an item of a list, as in the
  decision records, stays as it is.
- **Wide tables.** On a narrow screen, a table with four or more columns becomes a list if a cell below its headings has more than 60 characters. Each row is then a block
  with its first cell as the heading, so let that cell say what the row is about. Put no link into the headings: such a table stays a table, and scrolls sideways.
- **References.** A link whose whole text is `decision 0054`, `invariant 4` or `ITEM-19` looks like a reference without any mark-up.
- **The drawings of the stream.** The home page has one with nine ideas, and [the page of the reader](../design/reader.md) one with its five
  states. A border is **solid only for what a program can use from `main` today,** and dashed for what is planned. The pull
  request that finishes a part makes its border solid, and takes its "Planned" away.
- **The reader's drawing is not in the page's source,** where GitHub would show its labels as loose words. The comment `<!-- states-lane -->`
  marks its place, and its text is in [`states-lane.js`](../site/template/states-lane.js).
- **Two tests keep the drawings in step** (`ModelTests`): the nine ideas are the nine glyphs of the brand, each with its name and one text; and the names of the
  states are those of the list on the page, and each sentence of the drawing is in the rule of its state. They compare words. Whether a text
  is still true, and a border still right, is for the review.

### Examples in C#, F# and Rust

> **Status:** the site has a section with samples, and the home page shows the first of them. The guide
> is not written yet; its landing page says so.

For each example on a page in the site's Guide or Samples section, show C#, F# and Rust in DocFX tabs, in
that order. The home page has tabs of its own, which work without scripts. Pull each snippet with
DocFX's code include from a file that CI compiles; never paste it into the page. The three `#` lines below, such as `# [C#](#tab/csharp)`, are DocFX tab
markers, not page headings; DocFX turns them into tabs:

```markdown
# [C#](#tab/csharp)

[!code-csharp[](../../../../dotnet/samples/Spruit.Samples/ReadPartition.cs#read-from-start)]

# [F#](#tab/fsharp)

[!code-fsharp[](../../../../dotnet/samples/Spruit.Samples.FSharp/ReadPartition.fs#read-from-start)]

# [Rust](#tab/rust)

[!code-rust[](../../../../rust/crates/spruit-eventhubs/examples/read_partition.rs#read-from-start)]

---
```

- **Tabs.** Use the tab ids `csharp`, `fsharp` and `rust` on every page, so that a reader's
  choice of language carries across all the tab groups on the page. A tab group ends with `---`.
  Markdownlint takes the markers for headings. A page with more than one group therefore has the line
  `<!-- markdownlint-disable MD024 -->` before its first one.
- **Regions.** Mark each snippet in its source file: `#region name` and `#endregion` in C#, inside the method;
  `// <name>` and `// </name>` in F# and Rust. Where the page shows a test, the C# region holds the whole types. Names are lower case with hyphens, and unique
  within a file. In a region that shows Spruit, the first line is a comment with the page's address, since people often find or copy the code without the page:
  `// Before you use this in production: https://pcshrosbree.github.io/spruit/samples/NAME.html`.
- **Where the code lives.** C# samples go in `dotnet/samples/Spruit.Samples`, and F# samples in
  `dotnet/samples/Spruit.Samples.FSharp`. Both projects are in `dotnet/Spruit.slnx`, so `just dotnet-build` compiles them with
  warnings as errors, and neither is packable. Rust examples go in the `examples/` folder of the crate they
  use. `just rust-clippy` compiles that folder (`--all-targets`).
- **A sample is a whole program for one task.** Each has a file of its own, and in .NET a line in `Program.cs` or `Program.fs`, which starts a sample
  by its name. It reads a file in [`testdata/samples/`](../../testdata/samples/README.md).
- **What a sample prints is tested.** The expected output is a file in `testdata/samples/expected/`. The tests run the sample
  and compare, and the page includes the same file. They are `Spruit.Samples.Tests` in .NET, and in Rust `tests/samples.rs`,
  and `tests/output.rs` for the comparisons.
  A program that didn't do its whole task ends with an exit code other than 0, also if it has printed what went wrong. The test of that failure
  checks the exit code and what was printed.
- **The examples in the READMEs of `Spruit.EventHubs` and `Spruit.Envelopes`** are the programs `Spruit.Samples.Readme` and
  `Spruit.Samples.Envelopes` in `dotnet/samples/`. `Spruit.Samples.Tests` compares the code and the output of each with its README, so change
  both together. The example in the README of a crate is compiled by the doctests. That of `spruit-envelopes` is the program `read_numbers` in its `examples/`,
  and a test of the crate compares the code and the output with the README.
  The second example in the README of `Spruit.Envelopes` sends events with another library's client: `Spruit.Samples.Envelopes.EventHubs`. A test runs it with a stand-in for that client.
- **A sample that is a test** runs as itself, with the other tests: `Spruit.Samples.Handler.Tests` and `Spruit.Samples.FSharp.Handler.Tests`
  in `dotnet/samples/`, and `tests/test_your_handler.rs` in Rust.
- **Comparisons without Spruit** have projects of their own, so that no package of Spruit depends on what they use:
  `Spruit.Samples.ApacheAvro` and `Spruit.Samples.FSharp.ApacheAvro` in `dotnet/samples/`, and `rust/samples/apache-avro/`. They are tested in the same way.
  The Rust one is a workspace with a `Cargo.lock` of its own, which `just rust-samples-check` lints and tests.
- **The checks.** `just docs-test` fails if an included file is missing or has no region with
  the name given; DocFX itself does not fail on a missing region, so `just docs-build` fails if a page shows an empty code box. `just docs-test` also checks each sample's page: it has the section on production, with one to four points
  and a link to *From a sample to production*, and each region that shows Spruit begins with the page's address. Whether the points are the right ones is for the review. The Docs workflow runs on
  changes to `dotnet/samples/`, `rust/crates/`, `rust/samples/` and `testdata/samples/`, so a pull request that renames
  a region or moves an example also checks the pages that include it.

### What a sample says about production

Somebody who copies a sample has to learn what they must add. And no sample may quietly teach a mistake that repeats a payment or loses events.
The samples stay short all the same.

- **A sample may leave something out, but never shows it wrong.** A warning doesn't repair wrong code. A sample about reading a body can leave checkpoints out.
  One about checkpoints saves only when the work is durable. It also makes the work safe to repeat, since a save can fail, or its reply can get lost.
- **Each piece of advice has one place:**

  | Place | What belongs there |
  | --- | --- |
  | In the code | Cheap safeguards that every program needs: release resources, await work, let unexpected errors out, respect a stop where there is one, hold no secrets, and report an incomplete result as incomplete |
  | Beside the line | A short comment, where copying that line could lose data, repeat a payment, expose private data or use up a resource. Above a save, for example: "A crash before this line repeats the batch, so the work above must be safe to repeat." Use such comments sparingly |
  | On the sample's page | What follows from this sample's own choices |
  | In [From a sample to production](../site/src/samples/production.md) or [Act on events safely](../site/src/samples/act-safely.md) | What many samples share. Link to the exact heading |
  | In a worked example | What a paragraph can't teach, such as saving results and progress together. A test shows the failure and the recovery |

- **The page has the section `## Before you use this in production`** with two or three points, four at most, the most serious first. Each says what the sample does, what can go wrong,
  and what to do instead. If Spruit doesn't offer something yet, say so. Where C#, F# and Rust differ, say what applies to which.
- **Say what a run doesn't prove,** in one or two sentences under the points, where a sample could give false confidence. That matters most for tests, single files and runs that save no progress.
- **What a sample claims about failure is tested.** For an important safeguard, a test fails if somebody takes the safeguard out.

**To find the points,** imagine that somebody copies only the central loop into a service, and leaves it running for a year. The questions where a wrong answer does the most harm
give the points. Author and reviewer both ask them:

1. What counts as success? Can a partial result be used, and does the caller learn that it is partial?
2. What if the program stops just after a write?
3. What if a reply is lost? A time-out alone doesn't show that a write failed.
4. What if the input is plausible but wrong: units, ranges, versions, a missing value taken for zero?
5. What if one event fails? Does the order allow the program to go on?
6. What if another service stays down?
7. What grows with the input or with time?
8. What if two copies run together, also during a deployment?
9. What happens at a stop, and at a sudden end?
10. What comes from somebody who isn't trusted?
11. How would anybody notice that work is missing?
12. What changes at an upgrade, a rollback or a replay?

**The last check:** one reviewer reads only the code, and says what they would believe is guaranteed. The most serious wrong belief is corrected in the code, or in a comment beside it.

### Diagrams from golden data

> **Status:** planned; not built yet.

Seams, gaps, watermarks and merges are easiest to explain as events on a timeline. These
diagrams will be drawn from the golden data, not by hand:

- **Source.** Each diagram is drawn from a scenario in [`testdata/`](../../testdata/README.md). The
  scenario holds its input (Capture blobs and live messages, or a group's partitions) and its
  expected stream items.
- **Kinds.** A seam diagram shows the overlap event at a switch between files and live. A gap
  diagram shows a gap item with its bounds and reason. A watermark diagram shows when events are
  released. A merge diagram shows the deterministic order in which the events of a group's partitions are
  merged.
- **Drawing.** A generator in `tools/` turns a scenario into an SVG at build time. A page
  includes the SVG as it includes code. Events are labelled, so a diagram never relies on colour
  alone, and the colours and glyphs come from [`assets/`](../../assets/README.md).
- **Test.** A cross-implementation test runs each diagram's scenario through both the .NET and
  the Rust implementation, and requires each to produce exactly the stream items the diagram
  shows. A diagram cannot then drift from either implementation.

## Checks

```sh
just repo-check   # typos, markdownlint, shellcheck, ruff, C# suppressions, actionlint, the brand check, the tests of tools/models/check.py and of the git hooks
just links        # local links and #anchors, offline
just docs-test    # the site: navigation, urls.txt, links, anchors and code includes
just docs-check   # docs-test, then build the site and check it in headless Chrome
```

- [`.markdownlint.json`](../../.markdownlint.json) holds the Markdown rules. Some rules are off or relaxed, for these reasons:
  - **Line length** (MD013): long lines are fine, and a table row cannot be broken.
  - **Repeated headings** (MD024) are allowed under different parents, such as "Naming" for C# and
    for F#.
  - **A blank line between two quote blocks** (MD028) keeps a page's summary apart from its status.
  - **List numbers** (MD029): a numbered list that goes on after a heading keeps counting, so that
    a decision's points have one number each.
  - **HTML** (MD033) is needed for an image with a light and a dark version, and to centre a logo or
    a row of images.
  - **The first line** (MD041) is not always a title: the issue and pull request templates start
    with a section, and two pages with a logo.
  - **Anchors** (MD051) are checked by `just links`, across files too.
- [`.typos.toml`](../../.typos.toml) holds the spelling exceptions. Add a word there only if it
  is correct.
- [`lychee.toml`](../../lychee.toml) configures the link checker. External URLs are checked
  daily in CI (`just links online`), not on every pull request.

## Decision records

Design decisions go in [`docs/decisions/`](../decisions/README.md), one numbered record per
decision. [Decision 0001](../decisions/0001-record-decisions.md) sets out the rules.

### When to write one

Write a record for any decision a later contributor could reasonably question: a behaviour
in the spec, a public interface, a dependency, a supported platform or version, a convention.
Implementation details that change no behaviour or interface do not need one.

### How to write one

1. Copy [`0000-template.md`](../decisions/0000-template.md) to the next free number:
   `docs/decisions/NNNN-short-title.md`. Numbers are never reused or changed.
2. Fill in the context, the decision and its consequences. Add the alternatives considered when
   there were real ones.
3. Set the status to **Proposed**, and add the record to the
   [index](../decisions/README.md). The record is also a new page on the site, so it needs the
   `toc.yml` entry and `urls.txt` line described under
   [The documentation site](#the-documentation-site).
4. Link the record from the issue that prompted it, and the issue from the record.
5. Open a pull request. The record becomes **Accepted** when the maintainer agrees: set its
   **Status** to Accepted and its **Date** to the day of the agreement. A record accepted in the
   pull request that adds it needs no link to the agreement, because that pull request is its
   record. The same holds for one accepted later, in a pull request made for that. Otherwise the
   status line links the comment or approving review, on the issue or on a pull request, where the
   maintainer agreed; if there is none, the maintainer first adds a comment that records the
   agreement. The founding records, 0001 to 0017, predate the issue tracker, so they have no such
   link.

### Style

- **One position, present tense.** State what is decided. If something is still open, say so.
  A reader must be able to act on the record without working out which paragraph is current.
- **An accepted record is not rewritten.** To change a decision, write a new record that
  supersedes it, and set the old record's status to *Superseded by NNNN*, or *Superseded in
  part by NNNN* when the new record replaces only some of its points; the new record names
  which. Typo and link fixes are fine, and so is bringing its summary block to the style above,
  which changes no word.
- **Keep the reasoning, drop the narrative.** Give the forces (the constraints and
  trade-offs) and the evidence; the history of the discussion stays in the issue.
