---
name: spruit-csharp-coding
description: "Use before you write, change or review C# in Spruit (the projects under dotnet/src and dotnet/tests). Lists the rules most often broken, the changes that need the maintainers' decision, the hot-path rule, the untrusted-input rules for decoders, the test conventions, and the recipes to run before finishing."
---

# Spruit C# coding

The full rules are in `docs/contributing/dotnet.md`: the shared .NET sections and "C# conventions". This skill lists the ones most often broken; check them before you write and before you hand over. Behaviour is set by `spec/` and `docs/decisions/`, which win over any coding rule.

## The rules most often broken

1. **Stop and report, do not fix,** when the only fix changes a public signature (including any line in `PublicAPI.Shipped.txt` or `PublicAPI.Unshipped.txt`), changes a data shape other code depends on, changes a wire or file format or anything the spec or golden data fixes, adds an allocation, lock or boxing step to a hot path, or needs new unsafe code. Report the conflict, what you tried, and the options with their costs.
2. **Do not grow a long function.** A function over 50 code lines may not grow; extract first. No new function over 80. Tests: 100 and 150. Nested functions and lambdas count toward the enclosing function.
3. **Hot paths** (per event, per Avro record or block, per AMQP message, per merge step): no allocation (no boxing, capturing lambda, LINQ, string formatting, `params`, iterator or `async` per item), no lock, no interface dispatch through an interface-typed field, no thrown exception, unless the design says so. A hot-path seam is a struct passed as a constrained generic argument. Every new hot method gets a steady-state allocation test.
4. **Untrusted bytes** (Capture blobs, AMQP frames, HTTP and storage responses): check every length, offset and count with checked arithmetic before allocating, indexing or slicing; cap allocation and decompression with a budget; test each refusal.
5. **Comments say why, about the code as it is.** No history, dates, review references or names. Doc comments on every public item; the build fails without one. Document how long a borrowed buffer stays valid and who owns it.
6. **`ConfigureAwait(false)` on every `await` in library code; never in tests.** Never block on a task. Public async methods take a `CancellationToken` last.
7. **`var` only when the type is named on the right-hand side** (a `new` or a cast), in a new file. Not in `foreach`.
8. **Seal** every non-static class not designed for derivation (CA1852 is silent here because of `InternalsVisibleTo`); prefer `internal`.
9. **`!` only with a stated reason** on that line or the one above, except `null!` in argument-validation tests. Public entry points call `ArgumentNullException.ThrowIfNull`.
10. **A catch-all only at a containment boundary,** with a comment naming it (user callback dispatch, the top of a thread or loop the library owns, a best-effort dispose path). `catch { ...; throw; }` is fine. Expected failures such as gaps are returned, not thrown.
11. **Every `#pragma warning disable` names its rule IDs and a reason, and is restored.** Never a bare disable. Severity changes go in the root `.editorconfig` with a comment.
12. **Fields are `_camelCase`, statics `s_camelCase`, thread-statics `t_camelCase`** (with a reasoned IDE1006 suppression), constants PascalCase. Always pass a `StringComparison`. New locks are `System.Threading.Lock`.
13. **Each unsafe operation has a `// SAFETY:` comment** proving that site's obligations.
14. **Tests: Shouldly, not `Assert.Equal`; CsCheck for properties, not FsCheck; names are `Method_Scenario_Expected`; no `Thread.Sleep` or `Task.Delay` to wait.** Skip only for a named environmental precondition. A test counts only once you have seen it fail, and each case isolates one guard.
15. **Filter tests with xUnit's flags after `--`** (`--filter-method`, `--filter-class`); never mix `--filter` with a `--filter-*` flag. Read the exit code: 8 means the filter matched nothing, 5 an unknown option, 2 a failed test.

## Before you finish

Run the recipes from the repository root:

- `just dotnet-format`, then `just dotnet-format-check` (CSharpier, Fantomas);
- `just dotnet-build` (Release, both target frameworks, warnings as errors), and read the remaining warnings: MSBuild task warnings do not fail the build;
- `just dotnet-test-class <project> <class>` for what you touched, then `just dotnet-test`;
- or `just dotnet-check` for all three. `just dotnet-coverage` writes a coverage report.

If you added a public member, check `PublicAPI.Unshipped.txt`. In your summary, list every allocation, lock or boxing step you added on a hot path, every `!` and suppression, with its reason, and say how you saw each new test fail.
