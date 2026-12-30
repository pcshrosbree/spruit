---
name: spruit-rust-coding
description: "Use before you write, change or review Rust in Spruit (anything under rust/). Lists the rules most often broken, the changes that need the maintainers' decision, the hot-path rule, the untrusted-input rules for decoders, when to add a seam, and the recipes to run before finishing."
---

# Spruit Rust coding

> *Check the twelve rules below before you write, change or review Rust, and again before you hand over. When the only fix is one that rule 2 lists, such as a change to a public signature, stop and report instead of fixing; rule 2 names the one exception. Finish with the checks under "Before you finish" (`just rust-check` runs all but `just rust-test-release`). In your summary, report the hot-path additions listed under "Before you finish" and say how you saw each new test fail.*

The full rules are in `docs/contributing/rust.md`. This skill lists the ones most often broken; check them before you write and before you hand over. Behaviour is set by `spec/` and `docs/decisions/`, which win over any coding rule.

## The rules most often broken

1. **Do not grow a long function.** A product function over 50 code lines may not grow; extract first. No new product function over 80 code lines. For test functions, the same rules apply at 100 and 150 code lines. Clippy reports a function over 80 lines and most nesting past four levels, in tests too: where it is right, add an `#[expect]` with the reason.
2. **Stop and report, do not fix,** when the only fix does one of these:
   - changes a type's ownership shape (adds `Arc`, `Rc`, `RefCell`, `Mutex`, `Box` or a lifetime to a struct);
   - changes a public signature;
   - adds to a hot path an allocation, a clone, or a lock the design does not specify (rule 3);
   - needs `unsafe`.

   Report the conflict, what you tried, and the options with their costs. One kind of public-signature change is allowed with a one-line note instead: widening a closure bound (`Fn` to `FnMut`, or `FnMut` to `FnOnce` where the closure is called once).
3. **Hot paths: no heap allocation, no clone of anything owning heap memory, and no lock or `dyn` call unless the design specifies it:** a document under `docs/design/` or an accepted decision record names that lock or call at that place. Cite it in the pull request and your summary; if you cannot, stop and report. Hot means per event, per Avro record or block, per AMQP message, or per merge step, plus anything marked `// HOT`. When in doubt, treat it as hot and ask.
4. **Every `clone()`, `to_owned()`, `to_string()`, `to_vec()`, `collect()` and `into_owned()` has a reason;** on a hot path, put the reason in a `// clone: <why>` comment. Cheap clones need no comment: `Copy` types, `Arc::clone(&x)` and `Rc::clone`. Write `Arc::clone(&x)`, never `x.clone()` on an `Arc`, so it is visibly a reference-count bump.
5. **Never fix a borrow error with a wrapper or a clone first.** Walk the ladder: reorder or shrink scopes, borrow, split borrows, `mem::take`, transfer ownership, `Cow` or indices, then shared ownership, interior mutability, and clone last.
6. **No new `unwrap` in product code.** Refactor the panic away or write `.expect("<the invariant>")`; in `spruit-eventhubs` that needs an exemption with its reason. Never panic on external input; return an error. `let _ =` or `.ok();` on a `Result` needs an `#[expect]` with its reason.
7. **Every `allow` or `expect` attribute carries `reason = "..."`.** Use `#[expect]` only where the lint fires in every configuration. Never weaken a lint crate-wide.
8. **Untrusted bytes** (Capture blobs, AMQP frames, HTTP and storage responses): decode from borrowed slices. Use checked arithmetic on every size before allocating or slicing. Set a budget for allocation and decompression. Bound loops and recursion. `spruit-eventhubs` denies the lints for this at its root (`docs/contributing/rust.md`, "Untrusted input", which also lists what they do not see); any other crate that decodes untrusted bytes does the same.
9. **No `HashMap` or `HashSet` iteration order may reach output, ordering or a checkpoint.** Merge order must be deterministic. Time comes from a clock that a test can replace, and every buffer is bounded. `rust/clippy.toml` forbids the common calls that break these rules, and `spruit-eventhubs` adds calls that panic on a wrong place, range or length; review looks for the rest. An exception is an `#[expect]` with its reason.
10. **Never hold a lock across `.await`** or a blocking call.
11. **Add a seam only for a named, present need** (a named test, a verification tool, a build-enforced boundary, a second implementation), in the cheapest form: pass the value, then a closure, an enum, a `cfg` swap, a narrow generic trait, and `dyn` last. Write the reason in its doc comment and land the test that uses it in the same change. Do not design the connector interface in advance.
12. **A test counts once you have seen it fail.** One guard per test case. Never skip, filter or `#[ignore]` a failing test.

House style: file-per-module (`foo.rs` plus `foo/`, never `mod.rs`), one major type per file, `///` docs on every public item with `# Errors` and `# Panics` sections where they apply, `Debug` on every public type, `thiserror` for errors, `tracing` for logging, no glob imports except in tests or for enum variants within a block, no magic numbers.

## Before you finish

Run the recipes from the repository root, not bare Cargo commands:

- `just rust-fmt-check` and `just rust-clippy` (`-D warnings`, all targets and features, and Cargo's own warnings fail too);
- `just rust-forbidden-uses` after any change to a `clippy.toml` or to `rust/forbidden-uses/`: each forbidden call needs a use in `rust/forbidden-uses/src/lib.rs`;
- `just rust-test` (nextest, then the doctests, which nextest skips; report a total failure count only from a run with `--no-fail-fast`);
- `just rust-test-release` after a change to arithmetic or to a hot path: the unit and integration tests, optimised and with overflow checks;
- `just rust-samples-check` after a change to `rust/samples/`, to `testdata/samples/`, or to the lints in `rust/Cargo.toml`, which `rust/samples/apache-avro/Cargo.toml` repeats;
- `just rust-doc` (rustdoc warnings denied);
- `just rust-deny` after any dependency change; dependencies go in `[workspace.dependencies]`, crates.io only, permissive licences only;
- or `just rust-check` for all of these but `just rust-test-release`.

In your summary, list every clone, allocation, wrapper, `unwrap`, `expect` and `unsafe` you added on a hot path, with its reason, and say how you saw each new test fail.
