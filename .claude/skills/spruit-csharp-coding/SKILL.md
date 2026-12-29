---
name: spruit-csharp-coding
description: "Use before you write, change or review C# in Spruit (the projects under dotnet/src and dotnet/tests). Lists the rules most often broken, the changes that need the maintainers' decision, the hot-path rule, the untrusted-input rules for decoders, the test conventions, and the recipes to run before finishing."
---

# Spruit C# coding

> *Check the fifteen rules below before you write, change or review C#, and again before you hand over. When the only fix is one that rule 1 lists, such as a change to a public signature, stop and report instead of fixing. Finish with the checks under "Before you finish"; that section also lists what your summary must report.*

The full rules are in `docs/contributing/dotnet.md`: the shared .NET sections and "C# conventions". This skill lists the ones most often broken; check them before you write and before you hand over. Behaviour is set by `spec/` and `docs/decisions/`, which win over any coding rule.

## The rules most often broken

1. **Stop and report, do not fix,** when the only fix does one of these:
   - changes a public signature (including any line in `PublicAPI.Shipped.txt` or `PublicAPI.Unshipped.txt`);
   - changes a data shape other code depends on;
   - changes a wire or file format, or anything the spec or golden data specifies;
   - adds to a hot path an allocation, lock or boxing step, or an interface or virtual dispatch the design does not name;
   - needs new unsafe code.

   Report the conflict, what you tried, and the options with their costs.
2. **Do not grow a long function.** A function over 50 code lines may not grow; extract first. No new function over 80. A test function over 100 code lines may not grow; no new test function over 150. Nested functions and lambdas count toward the enclosing function.
3. **Hot paths** (per event, per Avro record or block, per AMQP message, per merge step): no allocation (no boxing, capturing lambda, LINQ, string formatting, `params`, iterator or `async` per item) and no thrown exception; no lock and no interface or virtual dispatch (a call through an interface-typed field is dispatch, whatever type implements it) unless the design says so. A hot-path seam (a place where an implementation can be substituted) is a struct passed as a constrained generic argument. Every new hot method gets a steady-state allocation test.
4. **Untrusted bytes** (Capture blobs, AMQP frames, HTTP and storage responses): check every length, offset and count with checked arithmetic before allocating, indexing or slicing; cap allocation and decompression with a budget; test each refusal (each case where the decoder rejects input).
5. **Comments say why, about the code as it is.** No history, dates, review references or names. Doc comments on every public item; the build fails without one. Every member with code, private ones too, has an `<exception>` tag for each exception that can really leave it, from its own `throw` or from a call; tests are exempt. The build fails on most missing tags; the guide lists what it does not see ([what counts](../../../docs/contributing/dotnet.md#exception-comments)). Document how long a borrowed buffer stays valid and who owns it.
6. **`ConfigureAwait(false)` on every `await` in library code; never in tests.** Never block on a task. Public async methods take a `CancellationToken` last.
7. **`var` only when the right-hand side makes the type plain** (a `new`, or a call such as `TimeSpan.FromSeconds(1)`). Otherwise write the type, including in `foreach`, and always a built-in one such as `int` or `string`. The build enforces it (IDE0008).
8. **Seal** every non-static class not designed for derivation (MA0053); prefer `internal`.
9. **The null-forgiving operator `!` only with a stated reason** on that line or the one above, except `null!` in argument-validation tests. In a library the build refuses `null!` and `default!` (MA0191). Public entry points call `ArgumentNullException.ThrowIfNull`.
10. **A catch-all (`catch` or `catch (Exception)`) only at a containment boundary,** even one that ends in `throw;`, with a comment naming it (user callback dispatch, the top of a thread or loop the library owns, a best-effort dispose path). Clean-up goes in `finally` (for an async method, see below), and logging in a `when` filter. One that does not throw again needs a suppression of CA1031, which names the boundary. A catch of a specific exception that ends in `throw;` is fine. If memory runs out while an async method sets up a wait, it can skip a surrounding plain `finally` or ordinary `using` while the work continues. Follow [the rule on clean-up in async methods](../../../docs/contributing/dotnet.md#exceptions) to end the work's access to anything you lent it. Expected failures such as gaps are returned, not thrown. For exceptions that consumers see, follow the [five principles](../../../docs/contributing/dotnet.md#exceptions-that-consumers-see); above all, no error holds a secret, such as a signed URL, or an event's contents, even in an error it wraps.
11. **Every `#pragma warning disable` names its rule IDs and a reason, and is restored.** Never a bare disable. Severity changes go in the root `.editorconfig` with a comment. The build refuses what is in `dotnet/src/BannedSymbols.txt` in a library, and in `dotnet/tests/BannedSymbols.txt` in a test (RS0030); an approved exception is a suppression where it is used.
12. **Instance fields are `_camelCase`, static fields `s_camelCase`, thread-static fields `t_camelCase`** (with a reasoned IDE1006 suppression), constants PascalCase. Always pass a `StringComparison`. New locks are `System.Threading.Lock`.
13. **Each unsafe operation has a `// SAFETY:` comment** proving that site's obligations. New unsafe code is a stop-and-report case (rule 1) and needs a maintainer's approval. So does a call that goes round the runtime's checks without `unsafe`, such as `MemoryMarshal`, `Marshal` or `GC.AllocateUninitializedArray` ([the list](../../../docs/contributing/dotnet.md#stop-and-report)).
14. **Tests: Shouldly, not `Assert.Equal`; CsCheck for properties, not FsCheck; names are `Method_Scenario_Expected`; no `Thread.Sleep`, and `Task.Delay` only with a `TimeProvider` that the test controls.** Skip only for an environmental precondition, named in the suppression of RS0030 that `Assert.Skip` needs. A test counts only once you have seen it fail, and each case isolates one guard.
15. **Filter tests with xUnit's flags after `--`** (`--filter-method`, `--filter-class`); never mix `--filter` with a `--filter-*` flag. Read the exit code: 8 means the filter matched nothing, 5 an unknown option, 2 a failed test.

## Before you finish

From the repository root, run `just dotnet-check`, or run these three steps:

- `just dotnet-format`, then `just dotnet-format-check` (CSharpier, Fantomas);
- `just dotnet-build` (Release, both target frameworks, warnings as errors);
- `just dotnet-test-class <project> <class>` for the test classes that cover your change, then `just dotnet-test`.

The three steps leave out two that `just dotnet-check` has: `just dotnet-tasks-build`, for a change in `tools/`, and `just dotnet-forbidden-uses`, for a change to a `BannedSymbols.txt` or to a rule in `.editorconfig`. Either way, read the remaining build warnings: MSBuild task warnings do not fail the build. `just dotnet-coverage` writes a coverage report.

If you added a public member, check that it is listed in `PublicAPI.Unshipped.txt`. In your summary, list every allocation, lock or boxing step you added on a hot path, and every null-forgiving `!` and suppression, each with its reason. Say how you saw each new test fail.
