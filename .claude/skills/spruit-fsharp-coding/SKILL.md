---
name: spruit-fsharp-coding
description: "Use before you write, change or review F# in Spruit (.fs, .fsi and .fsx files and .fsproj projects under dotnet/, such as the Spruit.FSharp package and its tests). Lists the rules most often broken, the changes that need the maintainers' decision, formatting with Fantomas, errors and nulls, the opt-in compiler warnings, the test libraries, and the recipes to run before finishing."
---

# Spruit F# coding

> *Check the sixteen rules below before you write, change or review F#, and again before you hand over. When the only fix is one that rule 2 lists, such as a change to a public signature, stop and report instead of fixing. Finish with the checks under "Before you finish"; that section also lists what your summary must report.*

The full rules are in `docs/contributing/dotnet.md`: the shared .NET sections and "F# conventions". Where this skill and that page differ, the page wins. Behaviour is set by `spec/` and `docs/decisions/`, which win over any coding rule. The F# package is a surface over the C# core; it wraps the core and does not reimplement it.

## The rules most often broken

1. **Run `just dotnet-format` before every commit.** Fantomas is configured only in the root `.editorconfig`. Do not add F# settings or `.fantomasignore` entries for product code.
2. **Stop and report, do not fix,** when the only fix changes a public signature, a record's fields, a union's cases or a struct's layout, or changes anything the spec or golden data specifies. Do the same when it adds to a hot path an allocation, lock or boxing step, or an interface or virtual dispatch the design does not name, or needs `NativePtr`, `NativeInterop`, `Unsafe.*`, `MemoryMarshal`, `Marshal`, a P/Invoke or a safety `#nowarn` (one that silences a warning about unverifiable code, such as FS0009). All new unsafe code needs a maintainer's approval, and each site needs a comment proving its obligations.
3. **Do not grow a long function.** Over 50 code lines, extract to a module- or class-level helper first; no new function over 80. A test function over 100 code lines may not grow (extract first); no new test function over 150. Nested functions count toward the function that encloses them.
4. **Comments say why, about the code as it is.** Write them in plain sentences, with no history, dates, review references or names. `///` doc comments on every public item, with XML tags and no Markdown headings or bold. Every function and member with code, private ones too, has an `<exception>` tag for each exception that can really leave it, from its own `raise` or from a call; tests are exempt ([what counts](../../../docs/contributing/dotnet.md#exception-comments)). The compiler does not check the type that the tag names.
5. **Errors:** expected failures are values (a union or `Result`, never nested). No `failwith` or `failwithf` in product code. A specific failure, one that must be an exception rather than a value ([Errors and nulls](../../../docs/contributing/dotnet.md#errors-and-nulls)), is raised with an F# `exception` declaration with named fields and an `Exception` suffix, or with `invalidArg`, `invalidOp` or `nullArg`. For example, raise an invalid argument with `invalidArg`, and return an expected gap as a value. For exceptions that consumers see, follow the [five principles](../../../docs/contributing/dotnet.md#exceptions-that-consumers-see); above all, no error holds a secret, such as a signed URL, or an event's contents, even in an error it wraps.
6. **Match every case** of a union defined in this repository where each case does something different. A wildcard is fine in a one- or two-case predicate (one that picks out one or two cases; see [Match exhaustively](../../../docs/contributing/dotnet.md#types-and-pattern-matching)), and over enums and primitives. Never suppress FS0025.
7. **Nulls stay at the edges:** check incoming .NET values on the first line (`Option.ofObj`, `ValueOption.ofObj`); no `null` and no `[<AllowNullLiteral>]` in domain code.
8. **Public functions and members annotate every parameter, and the return type unless it is `unit`.** No partial application or point-free definitions in public APIs. No custom operators.
9. **Seams** (places where an implementation can be substituted) are function parameters or records of functions, with the reason written at the seam; an interface is for a capability several types implement.
10. **Mutable locals:** `let mutable` when no closure captures it; unless unsafe code passes its address on, no other thread can reach it, so it needs no `Interlocked` or `Volatile`. An explicit `ref` cell when a closure shares it; that is where `Interlocked` and `Volatile` apply. A mutable struct reached through a byref is bound with `&`, never copied.
11. **Borrowed buffers** handed to a callback are valid only until it returns; copy what you keep. Disposables have one owner.
12. **Hot paths** (per event, per record, per merge step): `voption`, struct tuples, `for` loops or `Array` functions; no `Seq`, `sprintf`, `%A`, boxing, closure-captured `mutable` or lock per item.
13. **Opt-in warnings are errors in F# libraries:** FS3180, FS0052, FS3559, FS3366 (`arr[i]`, not `arr.[i]`), FS1182, FS3560, FS3390. Build Debug and Release when you check FS3180: it can appear in one and not the other.
14. **Tests:** Unquote's `test <@ ... @>` where the expression can be quoted, xUnit `Assert` where it cannot (FS3155); no new Shouldly; CsCheck for properties. Tests are backtick-named functions. A test counts only once you have seen it fail.
15. **CsCheck members declared in a C# 14 extension block** (such as `Gen<T>.Array`) are invisible from F# (FS0039): call the compiled static accessor or add a forwarding type extension.
16. **Every F# project references `FSharp.Core`** through `dotnet/Directory.Build.props`; do not add a version in the project file.

## Before you finish

From the repository root, run `just dotnet-check`, or run these three steps:

- `just dotnet-format`, then `just dotnet-format-check` (`fantomas check` exits 99 when a file needs formatting);
- `just dotnet-build` (Release, both target frameworks, warnings as errors);
- `just dotnet-test-method <project> <substring>` for what you touched, then `just dotnet-test`; filter with xUnit's flags after `--` and read the exit code.

Check function length on every function you changed. In your summary, list any allocation, lock or boxing step you added on a hot path, and every suppression, each with its reason. Say how you saw each new test fail.
