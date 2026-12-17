---
name: spruit-rust-coding
description: "Use before you write, change or review Rust in Spruit (anything under rust/). Lists the rules most often broken, the changes that need the maintainers' decision, the hot-path rule, the untrusted-input rules for decoders, when to add a seam, and the recipes to run before finishing."
---

# Spruit Rust coding

The full rules are in `docs/contributing/rust.md`. This skill lists the ones most often broken; check them before you write and before you hand over. Behaviour is set by `spec/` and `docs/decisions/`, which win over any coding rule.

## The rules most often broken

1. **Do not grow a long function.** A product function over 50 code lines may not grow; extract first. No new product function over 80 code lines. Tests: 100 and 150. Nesting past four levels needs a note in the pull request.
2. **Stop and report, do not fix,** when the only fix changes a type's ownership shape (adds `Arc`, `Rc`, `RefCell`, `Mutex`, `Box` or a lifetime to a struct), changes a public signature, adds an allocation, lock or clone to a hot path, or needs `unsafe`. Report the conflict, what you tried, and the options with their costs. Widening a closure bound (`Fn` to `FnMut`, `FnMut` to `FnOnce` where called once) is allowed with a one-line note.
3. **Hot paths: no heap allocation, no lock, no clone of anything owning heap memory, no `dyn`,** unless the design says so. Hot means per event, per Avro record or block, per AMQP message, or per merge step, plus anything marked `// HOT`. When in doubt, treat it as hot and ask.
4. **Every `clone()`, `to_owned()`, `to_string()`, `to_vec()`, `collect()` and `into_owned()` has a reason;** on a hot path it goes in a `// clone: <why>` comment. Write `Arc::clone(&x)`, never `x.clone()` on an `Arc`.
5. **Never fix a borrow error with a wrapper or a clone first.** Walk the ladder: reorder or shrink scopes, borrow, split borrows, `mem::take`, transfer ownership, `Cow` or indices, then shared ownership, interior mutability, and clone last.
6. **No new `unwrap` in product code.** Refactor the panic away or write `.expect("<the invariant>")`. Never panic on external input; return an error. `let _ =` on a `Result` needs a comment.
7. **Every `allow` or `expect` attribute carries `reason = "..."`.** Use `#[expect]` only where the lint fires in every configuration. Never weaken a lint crate-wide.
8. **Untrusted bytes** (Capture blobs, AMQP frames, HTTP and storage responses): decode from borrowed slices, checked arithmetic on every size before allocating or slicing, a budget for allocation and decompression, bounded loops and recursion, and the module-level deny profile (`unwrap_used`, `expect_used`, `panic`, `indexing_slicing`, `arithmetic_side_effects`, `cast_possible_truncation`).
9. **No `HashMap` or `HashSet` iteration order may reach output, ordering or a checkpoint.** Merge order must be deterministic.
10. **Never hold a lock across `.await`** or a blocking call.
11. **Add a seam only for a named, present need** (a named test, a verification tool, a build-enforced boundary, a second implementation), in the cheapest form: pass the value, then a closure, an enum, a `cfg` swap, a narrow generic trait, and `dyn` last. Write the reason in its doc comment and land the test that uses it in the same change. Do not design the connector interface in advance.
12. **A test counts once you have seen it fail.** One guard per test case. Never skip, filter or `#[ignore]` a failing test.

House style: file-per-module (`foo.rs` plus `foo/`, never `mod.rs`), one major type per file, `///` docs on every public item with `# Errors` and `# Panics` sections, `Debug` on every public type, `thiserror` for errors, `tracing` for logging, no glob imports outside tests, no magic numbers.

## Before you finish

Run the recipes from the repository root, not bare Cargo commands:

- `just rust-fmt-check` and `just rust-clippy` (`-D warnings`, all targets and features);
- `just rust-test` (nextest, then the doctests, which nextest skips; count failures only with `--no-fail-fast`);
- `just rust-doc` (rustdoc warnings denied);
- `just rust-deny` after any dependency change; dependencies go in `[workspace.dependencies]`, crates.io only, permissive licences only;
- or `just rust-check` for all five.

In your summary, list every clone, allocation, wrapper, `unwrap`, `expect` and `unsafe` you added on a hot path, with its reason, and say how you saw each new test fail.
