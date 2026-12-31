# Rust coding conventions

> *These are the rules for writing and reviewing Rust in Spruit, everything under `rust/`. Read "Rules at a glance" first; the other sections give each rule in full. "Stop and report" lists the changes that are the maintainers' decision, not the author's. "Before you finish" lists the `just` recipes to run before opening a pull request.*

The rules are written to be followed literally, by people and by coding tools alike. Where a rule gives a number, the number is the rule.

Behaviour (the event model, the rules for the seam between files and live and for the merge, gaps and watermarks) is set by the specification in `spec/` and the records in `docs/decisions/`, not by this page. Where code and specification disagree, the specification wins until it is changed.

## Rules at a glance

- **Which rule wins.** The specification and decision records, then this page, then the upstream guides. See [Which rule wins](#which-rule-wins).
- **Stop and report.** Some changes are the maintainers' to decide. See [Stop and report](#stop-and-report).
- **Hot paths.** No heap allocation or heap-owning clone on a hot path, and no lock or `dyn` call unless the design specifies one. Every clone has a reason. See [Efficiency](#efficiency).
- **Function length.** A product function over 50 code lines may not grow; no new product function over 80. See [Function length](#function-length).
- **Panics.** Never panic on external input. No new `unwrap` in product code; an `expect` states its invariant. See [Panics](#panics).
- **Untrusted input.** Capture blobs, AMQP frames and HTTP responses are untrusted bytes. See [Untrusted input](#untrusted-input).
- **Time and buffers.** Time comes from a clock that a test can replace, and every buffer is bounded. See [Time and buffers](#time-and-buffers).
- **Seams.** Add a trait or other seam only for a need that exists now, in the cheapest form. See [Seams](#seams).
- **Tests.** A test counts once you have seen it fail. See [Tests](#tests).
- **Lints.** Set in `rust/Cargo.toml`; every `allow` carries a reason. See [Lints](#lints).
- **Before you finish.** Run the recipes, not bare Cargo commands. See [Before you finish](#before-you-finish).

## Which rule wins

When two rules disagree, the one higher in this list wins:

1. The specification in `spec/` and the decision records in `docs/decisions/`.
2. This page.
3. The [upstream guides](#upstream-references).

## Stop and report

Data structure and ownership design is decided by the maintainers. Stop and report, instead of fixing, when the only fix you can find:

- changes the ownership shape of a type (adds `Arc`, `Rc`, `RefCell`, `Mutex`, `Box` or a lifetime parameter to a struct);
- changes a public signature;
- adds to a hot path an allocation, a clone, or a lock that the design does not [specify](#hot-paths); or
- needs `unsafe`.

Report the conflict, the fixes you tried, and the options with their costs, in the issue or pull request. Do not build the disputed shape first.

- **Never escalate silently.** If a reviewer rejects a clone, do not answer with `Arc<Mutex<T>>`. Go back to the [ladder](#when-the-borrow-checker-objects), or report.
- **Local refactors stay yours:** regrouping private fields, destructuring a struct, extracting a helper that takes disjoint borrows.
- **One kind of public-signature change needs no report:** widening a closure bound, from `Fn` to `FnMut`, or from `FnMut` to `FnOnce` where the closure is called once. Say so in one line in the pull request.
- **Copying a value out of a lock guard** so that the lock is released sooner is a design choice, not a borrow-checker bypass.

## Efficiency

Code that compiles is not evidence that its ownership is right. Fixing a borrow error by copying or wrapping data is the commonest way to make Rust slow.

### Hot paths

Hot means code that runs per event, per Avro record or block, per AMQP message, or per step of the merge. Anything marked `// HOT` is hot too.

On a hot path: no heap allocation, no lock unless the design specifies one, no `clone()` of anything that owns heap memory, and no `dyn` dispatch unless the design specifies it.

The design *specifies* a lock or a `dyn` call when a design document under `docs/design/` or an accepted decision record names that lock or that call at that place. A general permission, an example or silence is not enough. When you add one the design specifies, cite the document and section in the pull request and in your summary; if you cannot cite one, stop and report.

Not hot: configuration, attaching to a hub, listing blobs and building the blob index, coordination and checkpoint writes, tests, benchmarks, build scripts and tools. Off hot paths clarity wins, and a justified clone is fine.

When the crates have code, the hot modules and functions are listed here. A pull request proposes changes to the list, and the maintainers approve them. For code the list does not name, treat it as hot when in doubt, and ask.

### Shared rules

1. **Borrow by default.** Parameters take `&T`, `&mut T`, `&str`, `&[T]` or `impl AsRef<_>`, not `String`, `Vec<T>` or `T`, unless the function stores or consumes the value. Return owned values only when the caller needs ownership.
2. **Every `clone()`, `to_owned()`, `to_string()`, `to_vec()`, `collect()` and `into_owned()` has a reason.** On a hot path the reason goes in a `// clone: <why>` comment. Cheap clones need no comment: `Copy` types, `Arc::clone(&x)` (written that way, not `x.clone()`, so it is visibly a reference-count bump) and `Rc::clone`.
3. **Wrappers are design decisions, not compiler fixes.** Never introduce `Arc`, `Rc`, `Mutex`, `RwLock`, `RefCell`, `Cell`, `Box` or a `'static` bound just to make an error go away. `Rc<RefCell<T>>` and `Arc<Mutex<T>>` in new code need a stated sharing model: who owns it, who mutates it, and why plain ownership or borrowing cannot work.
4. **Locks.** Prefer an atomic to a `Mutex` around a single counter or flag, but only when the lock guards that one value: splitting one lock into several atomics lets another thread see the fields half-updated. Keep lock scopes minimal. Never hold a lock across `.await` or a call that can block. Do not choose `RwLock` over `Mutex` without a stated reason.
5. **Allocation hygiene.** Use `Vec::with_capacity` and `String::with_capacity` when the size is known or bounded. Reuse buffers across iterations (`clear()` rather than reallocate). Do not call `format!` or `to_string()` just to compare or look up. Iterate instead of `collect()`-then-iterate. Use `Cow<'_, T>` when a value is usually borrowed and occasionally modified. Use `mem::take` and `mem::replace` to move out of `&mut` instead of cloning. The value `mem::take` leaves behind is empty, so refilling it may allocate again.
6. **No needless indirection.** No `Box<Vec<T>>`, `Box<String>`, `Vec<Box<T>>` for sized `T`, or `Box<dyn Trait>` where a generic or an enum works and the set of types is known.
7. **Threads.** Use `std::thread::scope` instead of `'static` + `Arc` + `clone` when the threads do not outlive the data.
8. **Graphs and trees** use indices into a `Vec` or arena, not references or `Rc` links, unless the design says otherwise.
9. **Escape hatches are not fixes.** No `unsafe` to avoid a borrow-checker error. See [Panics](#panics) for `unwrap` and `expect`.
10. **Use current stable idioms** (`let ... else`, `LazyLock`, `OnceLock`, `impl Trait` in return position) where they make ownership simpler. If adopting one implies a design change, raise it.

### Types, derives and errors

- **Derive `Debug` on every public type** (the `missing_debug_implementations` lint enforces it). Derive `Clone`, `Copy` and `Default` only when the type's design calls for them: `Clone` on a type that owns heap memory puts a deep copy one call away, `Copy` exempts every copy from rule 2 of [Shared rules](#shared-rules), and `Default` on an identifier invents a meaningless value. Adding one to an existing public type changes its API, so propose it first.
- **Keep error types small.** The largest variant of an error enum sets the size of every `Result` that carries it. Box a large payload or leave it out. Do not silence `clippy::result_large_err` on a hot path.
- **Errors** are `Result<T, E>` with an error enum derived with `thiserror`. Never swallow an error; propagate it with `?`. Keep secrets, such as a signed URL, and an event's contents out of every error's fields, message and sources: if an error from below may hold either, return a safe one that does not keep it. There is one exception: an error that the program's own function gave may be inside. It is the program's, and Spruit says nothing of what is in it ([decision 0168](../decisions/0168-how-a-send-in-rust-tells-what-became-of-its-events.md)).
- **Logging** uses `tracing`, never `println!` or `eprintln!` in library code. Metrics go through the core's own interface ([Telemetry](../design/telemetry.md)).

### When the borrow checker objects

Name the conflict (which borrow, which lifetime, which mutation), then try fixes in this order:

1. Reorder statements or shrink scopes so borrows end earlier.
2. Borrow instead of own; pass references down instead of values.
3. Split borrows: destructure the struct, borrow disjoint fields, or use `split_at_mut_checked` or `iter_mut` instead of indexing.
4. Move out with `mem::take`, `mem::replace` or `Option::take`.
5. Transfer ownership deliberately (consume the value, return it back).
6. `Cow`, indices or an arena.
7. Shared ownership (`Rc` or `Arc`) for genuinely shared immutable data.
8. Interior mutability, only with a stated sharing model.
9. `clone()`, last. Off hot paths it needs a reason; on a hot path it is allowed only where [Hot paths](#hot-paths) allows it, and rule 2 of [Shared rules](#shared-rules) says when it needs a comment.

Two edition 2024 details often decide the fix:

- **A returned `impl Trait` captures every lifetime in scope.** When that keeps alive a borrow the value does not use, add a `use<..>` bound naming only what it captures. Do not clone to end the borrow.
- **Lock guards and temporaries.** A guard created in an `if let` condition is released before the `else` branch; one created in a `match` scrutinee is held to the end of the `match`. When later statements need the lock to stay held, bind the guard to a named local.

### Reviewing for efficiency

Scan the diff for added `clone`, `to_owned`, `to_string`, `to_vec`, `collect`, `into_owned`, `format!`, `Box`, `Arc`, `Rc`, `Mutex`, `RwLock`, `RefCell`, `Cell`, `'static`, `dyn`, `unwrap`, `expect`, `unsafe`, and owned-type parameters (`String`, `Vec<T>`, `PathBuf`, large `T` by value). For each, ask whether it is on a hot path, whether the source is used again (if not, it should be a move), whether the callee could borrow, and whether a wrapper expresses a real sharing model or only satisfies the compiler.

Do not flag clones of `Copy` types, `Arc::clone`, or clones in tests, benchmarks, examples, build scripts and one-time configuration code, unless they are egregious.

For each finding, give the location and whether it is on a hot path, and give the ownership-correct alternative as concrete code unless it needs a design decision (see the end of this section). Give its cost labelled **estimated** or **measured**; never present an estimate as a measurement. Give a severity: **blocker** (hot-path allocation or clone, or a hot-path lock or `dyn` call without the design specification and citation that [Hot paths](#hot-paths) requires; unjustified `unsafe`; a silent ownership-shape change), **should fix** (wasteful but cold; an unjustified wrapper) or **nit**. If the right fix changes an ownership shape or a public signature, mark it **design decision needed** and do not prescribe it.

## Function length

- **A product function already over 50 code lines may not grow.** To add behaviour, extract a named helper first.
- **A new product function over 80 code lines is not allowed.**
- **Test functions** have higher limits: one already over 100 code lines may not grow, and a new one may not exceed 150.
- **A code line** is a body line with a Rust token on it. Blank lines and comment-only lines do not count.
- **Nesting deeper than four levels** in a product function needs a reason.
- **Clippy reports** a function of more than 80 code lines (`too_many_lines`: blank lines and comments do not count) and deep nesting (`excessive_nesting`), in tests too. Outside inline modules, Clippy reports the fifth level in methods and the sixth in free functions. Each enclosing inline module counts as another level. Reviewers check the fifth level in free functions too. A longer test, or deeper nesting that is right, gets an `#[expect]` with its reason. The other limits, 50 and 100 for a function that grows and 150 for a new test, are checked in review.

Split by cohesion: a helper should do one nameable thing. A split that only shortens a function by adding parameters is mechanical, and reviewers flag it. When a helper taking disjoint borrows grows a long parameter list, a short-lived struct of borrows (`struct Parts<'a> { ... }`) is one option; a reasoned local `allow` of `clippy::too_many_arguments` is another. Extracting a helper is not a seam and needs no seam reason.

## Panics

A panic is for a programming bug or a broken internal invariant. Never panic on untrusted or external input; return an error.

- **No new `unwrap`** in product code (`clippy::unwrap_used` is on). Refactor so the panic is not needed, or write `.expect("<invariant>")`, where the message says why the value cannot be absent or the call cannot fail. In `spruit-eventhubs` and `spruit-envelopes`, an `expect` also needs an exemption ([Untrusted input](#untrusted-input)). Tests may unwrap.
- **`unreachable!` and `panic!` stand-ins count as `expect`,** including `panic!` in a `let ... else`. They need the same stated invariant.
- **Discarding a `Result` on purpose** (`let _ = ...` or `.ok();`) needs an `#[expect]` whose reason says why. Clippy reports both.
- **A `debug_assert!` is not a safety check.** An invariant that matters must hold in release builds.
- **Document every panic of a public function** in its `# Panics` section.

## Untrusted input

Capture blobs, AMQP frames, management responses and anything read from storage or the network are untrusted bytes, whatever their source claims to be.

- **Decode from borrowed byte slices** with explicit readers (`u64::from_le_bytes`, checked slice splits, `split_first_chunk`). Never cast or transmute over input bytes.
- **Never panic on malformed input:** truncated blocks, bad varints, oversized lengths, unknown codecs, a writer schema that cannot be read ([CAP-14](../../spec/capture-file.md#the-schema)). A schema that can be read but is not expected is not malformed: report it, and stop the read with an error unless another decoder accepts it (decisions [0035](../decisions/0035-an-unexpected-capture-schema-stops-the-read.md) and [0037](../decisions/0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md)). Return a structured error that carries the offset or the field, not an opaque string.
- **Compute every size from input with checked arithmetic** before allocating, indexing or slicing.
- **Charge allocation and decompression to a budget,** cumulative across stages, and cap what compressed data may expand to, for each block and for a whole file. Bounding recursion and iteration does not prevent memory exhaustion.
- **Bound recursion and loops explicitly,** so corrupt input ends in an error, not a stack overflow or an endless loop.

A crate that decodes untrusted bytes carries this lint profile at its root, so that a new module has it from its first line. `spruit-eventhubs` and `spruit-envelopes` do:

```rust
#![deny(
    clippy::unwrap_used,
    clippy::expect_used,
    clippy::panic,
    clippy::unreachable,
    clippy::indexing_slicing,
    clippy::string_slice,
    clippy::arithmetic_side_effects,
    clippy::cast_possible_truncation,
    clippy::cast_possible_wrap,
    clippy::cast_sign_loss,
    clippy::panic_in_result_fn
)]
```

Give each exemption a narrow reason, and re-allow these lints in tests where needed. A module that handles neither outside bytes nor sizes taken from them may allow a lint for itself, with that as its reason. **The profile does not see** a shift by too many bits, `.pow()`, `.sum()`, `abs()` of the smallest number, `map[&key]`, an `assert!` in a function that returns no `Result`, or a size that goes straight to `with_capacity` or `vec![0; n]`: look for these in review. The common calls that panic on a wrong place, range, length or size, such as `split_at` and `copy_from_slice`, are [forbidden](#forbidden-calls) in both. `clippy::panic_in_result_fn` belongs in this profile only, never workspace-wide, because it also flags `assert!` in ordinary functions that return `Result`. A lint profile supplements validation and tests; it does not prove the decoder free of panics.

## Time and buffers

- **Time comes from a clock that a test can replace.** A function takes the time as a value, or takes the clock. Only the outermost code reads the real one, with an [exception](#forbidden-calls) that says so. Never wait by sleeping: wait on the condition itself.
- **Every buffer is bounded** ([the invariants](../design/invariants.md)). A channel or a queue has a limit, and the code says what happens when it is full: the sender waits, and nothing is dropped.

## Requests

- The reader's rules do no I/O and read no clock. They are told what arrived and what time it is.
- Every request to the outside goes through the one place where a layer for faults can stand. Do not call the client library from anywhere else.
- The layer for faults only decides: go ahead, wait, refuse, or send the request and lose its reply. The code through which the answer passes stays in one place, and as short as it is.

This is for requests, and not for code that runs for each event.

## Seams

A seam is a place where behaviour can be substituted without editing the code around it: a closure parameter, a trait, a `cfg` swap, a test hook.

**Do not add a seam just in case.** A seam is earned by something that exists now: a named test that needs it, a verification tool that cannot see through the production type, a boundary the build enforces, or a second implementation in the tree. The planned in-memory blob store and AMQP source for the tests are examples of a second implementation that earns a transport trait. The connector interface between `spruit-eventhubs` and `spruit-core` is not designed in advance; it is extracted when a second connector exists.

The procedure:

1. **Name the need.** If you cannot, add no seam.
2. **Try no seam.** Test pure logic with values. Where an effect (I/O, clock, environment) is buried in logic, extract the logic into a function that takes the fetched value, and leave the effect in a thin wrapper.
3. **Classify the path.** On a hot path a seam adds no allocation or heap-owning clone, and no lock or `dyn` call unless the design [specifies](#hot-paths) it.
4. **Choose the lowest-numbered form** in the table below that serves.
5. **Keep it narrow:** private or `pub(crate)`; `FnOnce` or `FnMut` before `Fn`; only the methods the far side uses.
6. **Write the reason in the seam's doc comment:** what varies, which need, what substitutes it, which test uses it.
7. **Land the test that uses the substitute in the same change,** and show that it fails with the substitution undone.
8. **Keep the substitute honest.** A double runs the production logic, not a copy of it. Where it differs from production, add a test of the composed path.

| # | Form | When | Cost |
|---|---|---|---|
| 0 | Pass the value; extract a pure function | The test needs the logic, not the effect | None; not a seam |
| 1 | Closure parameter | One operation varies | One compiled copy per closure type; an `Fn` bound forces callers into `Cell` |
| 2 | Closed enum | A small fixed set, every variant production code | A branch; never a test-only variant |
| 3 | `cfg` swap on an existing flag (`test`, `loom`) | A tool must replace a family of primitives | None in production; a composed-path test is owed |
| 4 | Generic over a narrow trait | Several operations vary together, or the path is hot | One copy per instantiation; on a struct it changes the type's shape |
| 5 | `#[cfg(test)]` hook | A window inside a function that cannot take a parameter | Global test state |
| 6 | `dyn Trait` | Cold paths, or a hot-path call the design names | A virtual call; `Box<dyn>` allocates |
| 7 | Module or crate boundary | The compiler must enforce a dependency rule | Public surface and build graph |

**You may add a seam on your own** when all of these hold:

- its form is 0 to 3 or 5, or 4 with a `pub(crate)` trait whose generic parameter sits on a function, off the [hot path](#hot-paths);
- no `pub` signature changes;
- no `unsafe` is added;
- its test is in the same change.

Anything wider goes to the maintainers, under [Stop and report](#stop-and-report), as does a seam that adds a build flag or a crate.

Signs of a missing seam, in tests: `std::env::set_var`, a sleep aimed at a timing window, a `Cell` that exists only to get state out of a closure, or an error branch no test reaches.

## Types

- **A new identifier domain gets a newtype** (`struct SequenceNumber(i64)`), so values that can be confused cannot be passed in each other's place.
- **`TryFrom` for fallible conversions.** Implement `From` only for conversions that cannot fail; never panic inside `From`.
- **Replace `bool` flag parameters and stringly typed states** with small enums.
- **No magic numbers or magic strings,** in tests too. Use named constants, enum variants or domain types.
- **Deterministic output.** Never let `HashMap` or `HashSet` iteration order reach output, ordering or a checkpoint. Use `BTreeMap`, `BTreeSet`, a sorted `Vec` or an index-preserving table. Lookup maps are fine. Clippy reports a `for` loop over one, and the methods that go through one are [forbidden](#forbidden-calls). `into_iter()` outside a loop, `retain`, and printing one are for review.

## Tests

- **A passing test is not evidence until you have seen it fail.** Delete or undo the guard it tests and watch it go red. [cargo-mutants](https://mutants.rs/) does this mechanically.
- **One guard per test case.** An input that trips several guards at once lets a broken guard go unnoticed, because the others still reject it.
- **Property tests** (`proptest`) for new logic whose input space is large. Each one's doc comment says what it proves, why random inputs matter, and its parameters.
- **Never skip, filter or `#[ignore]` a failing test** to make a change pass. Fix the bug.
- **Compare failure counts only between runs with `--no-fail-fast`.** Nextest's default profile stops at the first failure.
- **Say what an allocation test proves.** Comparing allocation counts for two workload sizes is a growth test. "Zero allocations" needs a measured, warmed interval with a count of zero on every participating thread.
- **Test the composed path,** not only each part. When parts are verified one by one, also verify the whole, and report any difference the parts do not explain as a finding of its own. The golden files under `testdata/` are shared with the .NET implementation, and both must produce identical item streams from them, except where the specification states a freedom ([Testing strategy](../design/testing-strategy.md#cross-implementation)).
- **Layout.** Unit tests sit in the same file, in a `#[cfg(test)] mod tests`, or in a sibling file for a large module. Integration tests go in the crate's `tests/` directory.

### Fuzzing

A function that decodes untrusted bytes gets a [cargo-fuzz](https://rust-fuzz.github.io/book/cargo-fuzz.html) target.

- Targets live in `rust/crates/<crate>/fuzz/`, a cargo-fuzz package excluded from the workspace, one file per target in `fuzz_targets/`, named `fuzz_<domain>_<operation>.rs`.
- Each target's header doc comment states its crash contract: no panic, a round-trip invariant, idempotency, or a graceful error.
- Seed inputs have descriptive names, not hashes. They are the shared cases in `testdata/`, or small files in the package's `seeds/`.
- `just rust-fuzz-seeds` builds every target and runs it over its seeds, without cargo-fuzz; it needs a C++ compiler, and doesn't run on Windows. CI does the same if Rust code changed, and searches for no new ones. A new target gets a line in that recipe.
- Each fuzz package has a `Cargo.lock` of its own. If the recipe stops because it is out of date, run `cargo update --workspace` in the package's folder and commit the result.
- `fuzz_deflate_decompress` compares our decompressor with `miniz_oxide` and `zlib-rs`. Run it when our copy changes. No other target runs a decompressor but Spruit's.
- `fuzz_envelopes_read` compares `spruit_envelopes::read` with a second reading of [the format's rules](../../spec/envelopes.md), in its package's `src/rules.rs`. Run it when the crate or those rules change, and change that reading with the rules.
- **An input that breaks a target can show a fault that nobody has mended yet.** Report it as [SECURITY.md](../../SECURITY.md) says, not in an issue or a pull request. If the fault may be in somebody else's code, stop there and say so in the report.
- A crash found by fuzzing is minimised and becomes a regression test, which comes with the fix.

### Miri and Loom

The crates forbid `unsafe` code. If the maintainers approve an `unsafe` module, its tests also run under Miri. A synchronisation protocol built on atomics is modelled with [Loom](https://docs.rs/loom), through a `crate::sync` alias swapped under `cfg(loom)`; register `loom` beside `docsrs` in the workspace's `unexpected_cfgs` check-cfg list in `rust/Cargo.toml`, or Clippy fails on the unknown `cfg`. Each tool checks only the paths it executes; say what it covered.

### Kani

The decoder's integer and bounds arithmetic on untrusted bytes (variable-length integers, block lengths, index bounds) may be proved with [Kani](https://model-checking.github.io/kani/), a model checker. It is optional and run by hand, not in CI. The proofs are in `rust/crates/spruit-eventhubs/src/capture/proofs.rs`, and those of the decompressor in `miniz/core.rs` beside it. A proof shows its property only within its bounds and only for the inputs its harness allows; report both. Proofs can use a great deal of memory, so bound every one (an unwind bound on each loop), set the number of parallel jobs explicitly, and run it under a memory limit. Harnesses go under `#[cfg(kani)]`. Kani's [installation guide](https://model-checking.github.io/kani/install-guide.html) lists the systems it runs on.

Kani brings its own Rust compiler (Kani 0.67 has Rust 1.93), and Cargo refuses the crates while that is older than their `rust-version`. In that case, copy `rust/`, lower `rust-version` in the copy's `Cargo.toml` to Kani's, and run the proofs there. Never lower the line in the repository.

## Readability

- **Flat control flow.** Use `let ... else`, early `?` returns and small named helpers instead of nested `match` or `if let` pyramids.
- **Concrete types first.** Avoid deeply nested `impl Trait`, gratuitous lifetimes and complex generic bounds when a concrete struct or small enum is clearer.
- **Macros are a last resort.** Prefer functions, generics and traits; if a macro is needed, prefer `macro_rules!` to a procedural macro.
- **Imports.** No glob imports (`use foo::*;`) outside `#[cfg(test)]` modules or a scoped block of enum variants. Import types unqualified (`HashMap`, `AtomicU64`); qualify free functions by their module (`mem::replace`).
- **`a.min(b)` and `a.max(b)`;** `size_of` and `align_of` unqualified, from the prelude.
- **Matching.** Match an enum explicitly, with no `_ =>` arm, so a new variant forces a review of every match. Clippy reports such an arm, but not one inside an `Option`, a `Result` or a tuple. An external `#[non_exhaustive]` enum needs a wildcard. Clippy reports it only if known variants are left out: then add an `#[expect]` with the reason. To pick out one variant, use `matches!` or `if let`.
- **Comments say why:** invariants and trade-offs, not what the syntax already says.
- **Formatting** is rustfmt's defaults, unconfigured.

## Files and naming

- **File-per-module style:** `foo.rs`, plus a `foo/` directory for its child modules; never `mod.rs`. A module with children keeps its declarations and `pub use` re-exports in `foo.rs`.
- **One major type per file.** Tightly coupled types may share a file.
- **Keep files under 500 lines** as a soft target; split a file approaching 1,000 lines into submodules, by cohesion.
- **Names:** `UpperCamelCase` for types, traits and enum variants; `snake_case` for functions, variables, fields, modules and file names; `SCREAMING_SNAKE_CASE` for constants and statics. Crates are named `spruit-<area>`. Public names also follow [decision 0023](../decisions/0023-naming-rules-for-the-public-interface.md): no type carries the brand name, none is named bare `Stream`, and no protocol word appears outside the Event Hubs connector.
- **No copyright or licence header** is needed on source files; the licence files at the repository root cover them.

## Unsafe code

The workspace denies `unsafe_code`, and each crate forbids it. No `allow` can override `forbid`, so an `unsafe` module first needs its crate's `#![forbid(unsafe_code)]` lowered to `deny`. Needing `unsafe` is a [Stop and report](#stop-and-report) case. If the maintainers allow an `unsafe` module:

- an `unsafe fn` has a `/// # Safety` section stating what the caller must uphold;
- each `unsafe {}` block holds one unsafe operation and a `// SAFETY:` comment proving that site's obligations. Generic or copied safety text is not a proof.

## Lints

The lint tables are in `rust/Cargo.toml`; each crate opts in with `[lints] workspace = true`. Add a lint to a table; never replace a table, and never weaken a lint crate-wide to quiet one site. `just rust-clippy` runs Clippy with `-D warnings`, so every warning below fails CI. It also sets Cargo's `build.warnings` to `deny`, so that other warnings fail it too: a crate that leaves out `[lints]`, a lint's name misspelt in `rust/Cargo.toml`, or a dependency that its crate does not use (dev-dependencies are not checked). A plain `cargo build` only warns. The recipe does not see code under `cfg(fuzzing)` or `cfg(kani)`.

| Lint | Setting | Why |
|---|---|---|
| `missing_docs` | warn | Every public item is documented |
| `missing_debug_implementations` | warn | Every public type derives or implements `Debug` |
| `unsafe_code` | deny (forbid in each crate) | The crates are safe Rust; see [Unsafe code](#unsafe-code) |
| `unexpected_cfgs` | warn, with `docsrs`, `fuzzing` and `kani` declared | A misspelt or unknown `cfg` name is reported |
| `rustdoc::broken_intra_doc_links` | deny | A broken doc link fails the docs build |
| `rustdoc::private_intra_doc_links` | warn | Public docs must not link to private items |
| `clippy::allow_attributes_without_reason` | warn | Every `allow` and `expect` carries `reason = "..."` |
| `clippy::unwrap_used` | warn | No `unwrap` in product code; tests are exempt (`rust/clippy.toml`) |
| `clippy::expect_used` | off; denied in `spruit-eventhubs` and `spruit-envelopes` | An `expect` that states its invariant is allowed |
| `clippy::undocumented_unsafe_blocks`, `clippy::multiple_unsafe_ops_per_block` | warn | One operation and one proof per `unsafe` block |
| `clippy::redundant_clone`, `implicit_clone`, `clone_on_ref_ptr`, `assigning_clones`, `needless_pass_by_value`, `large_types_passed_by_value`, `unnecessary_to_owned`, `inefficient_to_string` | warn | Ownership and copying ([Efficiency](#efficiency)) |
| `clippy::redundant_allocation`, `box_collection`, `vec_box`, `rc_buffer` | warn | Needless indirection |
| `clippy::let_underscore_must_use`, `unused_result_ok` | warn | `let _ =` on a `Result` or another value that must be used, and `.ok();` on a `Result`, have a reason ([Panics](#panics)) |
| `clippy::wildcard_enum_match_arm` | warn | An enum's variants are named, so a new one forces a review ([Readability](#readability)) |
| `clippy::significant_drop_in_scrutinee` | warn | Drop temporary lock guards and similar values before the end of a `match` when they are no longer needed |
| `clippy::iter_over_hash_type` | warn | No `for` loop in a hash collection's order ([Types](#types)) |
| `clippy::missing_errors_doc`, `missing_panics_doc` | warn | Public functions need `# Errors` if they return `Result` and `# Panics` if Clippy detects a possible panic in the body |
| `clippy::todo`, `unimplemented`, `dbg_macro`, `print_stdout`, `print_stderr` | warn | None of these macros in a crate |
| `clippy::ignore_without_reason`, `should_panic_without_expect` | warn | An ignored test says why, and a `#[should_panic]` test says which panic it expects |
| `clippy::too_many_lines` at 80, `excessive_nesting` | warn | [Function length](#function-length); the limits are in `rust/clippy.toml` |
| `clippy::wildcard_imports`, `mod_module_files` | warn | No glob imports ([Readability](#readability)) and no `mod.rs` ([Files and naming](#files-and-naming)) |
| `clippy::pedantic` | not enabled | Too noisy as a group; individual lints are added instead |

**`#[expect]` and `#[allow]`.** Both carry `reason = "..."`. Use `#[expect(lint, reason = "...")]` where the lint fires in every configuration in which the attribute is active, so the attribute is flagged once it is no longer needed. Use `#[allow(lint, reason = "...")]` where it fires only in some configurations, or use `cfg_attr`.

### Forbidden calls

`rust/clippy.toml` lists calls that no crate in the workspace may use, each with its reason (`clippy::disallowed_methods`). `spruit-eventhubs` and `spruit-envelopes` have lists of their own.

- **A crate's clippy.toml replaces the shared one:** Clippy reads only the nearest. So the crate's file repeats all of `rust/clippy.toml`, and a new shared entry goes into every one.
- **An approved exception** is an `#[expect(clippy::disallowed_methods, reason = "...")]` on the statement or the arm with the call.
- **A misspelt entry only warns, and then forbids nothing.** So each entry has one use in `rust/forbidden-uses/src/lib.rs`, under a comment that names it. `just rust-forbidden-uses` fails if Clippy does not report it there, if an entry or a use is missing, if the crate's file lacks something of the shared one, or if there is another settings file. It also fails if the storage library there has another version than in the workspace: raise both together.
- **Two of the three rules on [requests](#requests) are checked.** The calls of the storage library that a reader needs are on the list of `spruit-eventhubs`, and only `storage/container.rs` has an exception. The senders are in the same file. `rust/forbidden-uses/tests/rules.rs` fails if another file names a client of that library. It also fails if a file with the reader's rules names a clock or something that sends. Every source file of the crate outside the tests counts as one with rules, unless the test names it as an exception. So a new file that waits or sends has to be added there. It looks for names, so it finds a slip and not every way round. Both checks are about requests, and not meant for code that runs for each event.

### What gets past the checks

These mistakes can get past the compiler, Clippy and the lists. Look for them in review, and write the test where one is named.

| What can go wrong | What to ask, or test |
|---|---|
| A size from outside goes to `with_capacity` or `vec![0; n]` | Which limit does it meet first? A test for each limit |
| A shift, `.pow()` or `abs()` with a number from outside overflows, or a `.sum()` of such numbers | Is it the `checked_` form? For a sum: `checked_add` in a `try_fold`. `checked_shl` does not notice bits that are lost: use `checked_mul`, or compare first |
| A call that is not on the lists panics on a wrong place, such as `String::remove` or `select_nth_unstable` | What if the place is wrong? |
| A buffer or a queue grows without a limit, such as a `Vec` that is only pushed to | What is its limit, and who waits when it is full? |
| Time is read, or waited for, in a way that is not on the lists, such as `Condvar::wait_timeout` | Can a test replace the clock here? |
| `map[&key]`, or an `assert!`, on something from outside | What if it is missing, or false? |
| A loop or a recursion on outside bytes does not end | What gets smaller each time? Fuzzing |
| A hash collection's order gets out through `into_iter()` outside a `for` loop, `retain` or `{:?}` | What order is this in? |
| A wildcard hides a new variant inside an `Option`, a `Result` or a tuple | Which variants does it stand for? |
| A future is dropped halfway and leaves work undone | A test that drops it at each `.await` |
| `Rc<RefCell<T>>`, `Arc<Mutex<T>>` or `RwLock` | Who shares it, and who changes it? |
| An error holds a secret or an event's contents | A test for each public error |
| The reason in an `expect` message or an `#[expect]` is not true | Would it hold after the next change here? |

## Documentation

- **Every public item has a `///` doc comment.** Use the standard sections where they apply: `# Errors` for every error a function returns, `# Panics`, `# Safety`, and `# Examples`.
- **Examples are doctests** and are compiled and run (`just rust-test` runs them; nextest does not). Use `no_run` for an example that needs Azure, and `ignore` only when it cannot compile in a test.
- **Link with intra-doc syntax** (``[`SequenceNumber`]``). When a one-word label already names the target, do not repeat the target: rustdoc warns about a redundant explicit link, and `-D warnings` makes that fatal.
- **Each crate's root** has crate-level docs and the Spruit logo and favicon (`#![doc(html_logo_url = ..., html_favicon_url = ...)]`).

## Dependencies

- **A core crate takes a dependency that reaches its users only when its function needs it,** or when it is a small convenience under decision 0027's conditions, such as `thiserror` or `tracing`. `spruit-core` and `spruit-eventhubs` are core crates; support for anything else goes in a separate optional crate. Dev-dependencies are outside this rule ([decision 0027](../decisions/0027-core-packages-take-only-needed-dependencies.md)).
- **Declare a shared dependency once** under `[workspace.dependencies]` in `rust/Cargo.toml`, and take it in a crate with `name.workspace = true`.
- **Use the latest stable release** of a crate when adding it, and check its licence first: `rust/deny.toml` allows only permissive licences compatible with `MIT OR Apache-2.0`.
- **crates.io for external dependencies.** No git dependencies, except the original of our decompressor in the fuzz package ([decision 0046](../decisions/0046-our-own-copy-of-a-decompressor-for-rust.md)); path dependencies only within the workspace.
- **Run `just rust-deny`** after any dependency change. An advisory may be ignored only with a reason and an `expiry` date in `rust/deny.toml`.
- **`Cargo.lock` is committed,** and the recipes pass `--locked`.

## Toolchain

The toolchain is pinned in `rust-toolchain.toml` at the repository root, and `rust-version` in `rust/Cargo.toml` has the same major and minor version, without the patch level ([decision 0006](../decisions/0006-rust-toolchain-and-msrv.md)). Bumping the pin is a change of its own: update both, and the `MINIMUM_RUST` constant in each crate's smoke test when the minor version changes; read the release notes for new lints that `-D warnings` turns into errors, and run `just rust-check`.

Building the crates needs a C compiler on Linux and macOS, for the encryption library `aws-lc`. On Windows, only the tests need one: their server uses `aws-lc` too. The tests there use objects that come prebuilt in that library's package, unless NASM is installed. On Windows for ARM, the library asks for `clang-cl` ([its page on Windows](https://aws.github.io/aws-lc-rs/requirements/windows.html)).

## Before you finish

Run the recipes, not bare Cargo commands; each chooses the flags the bare command would get wrong. `just rust-check` runs all the recipes below but `rust-test-release` and `rust-storage-log` in one command; you can also run them one by one.

- [ ] **Format and lint:** `just rust-fmt-check` and `just rust-clippy`.
- [ ] **Forbidden calls:** `just rust-forbidden-uses` after any change to a `clippy.toml` or to `rust/forbidden-uses/`.
- [ ] **Tests:** `just rust-test`. It runs nextest and then the doctests.
- [ ] **Without storage:** `just rust-without-storage`. It lints and tests `spruit-eventhubs` without its feature `storage`, which the other recipes turn on.
- [ ] **Without numbering:** `just rust-without-numbering`. It lints and tests `spruit-envelopes` without its feature `numbering`, as a crate has it that only reads.
- [ ] **Samples:** `just rust-samples-check` after a change to `rust/samples/`, to the lints in `rust/Cargo.toml` or to `testdata/samples/`. It lints and tests the comparisons with Apache Avro in `rust/samples/`, which repeat those lints.
- [ ] **A change to how a request to storage gets its token:** also `just rust-storage-log`, on Linux or macOS. It checks that the log of Microsoft's library has no token, also with that library's feature `debug`. `rust-check` leaves it out, and CI runs it on Linux.
- [ ] **Arithmetic or a hot path touched:** also `just rust-test-release`, which `rust-check` leaves out. It runs the unit and integration tests, optimised and with overflow checks, as CI does on Linux.
- [ ] **Docs:** `just rust-doc`, with rustdoc warnings denied.
- [ ] **Dependencies:** `just rust-deny` after any dependency change.
- [ ] **Hot path touched:** list in the pull request every clone, allocation, wrapper, `unwrap`, `expect` and `unsafe` you added on a hot path, with its reason.
- [ ] **New tests:** say how you saw each one fail.

## Upstream references

These rank below the rules above:

- [Rust API Guidelines](https://rust-lang.github.io/api-guidelines/)
- [Microsoft Pragmatic Rust Guidelines](https://microsoft.github.io/rust-guidelines/)
- [Rust Design Patterns](https://rust-unofficial.github.io/patterns/)
- [Effective Rust](https://effective-rust.com/)
- [The Rustonomicon](https://doc.rust-lang.org/nomicon/)
