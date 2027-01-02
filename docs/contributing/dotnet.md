# .NET coding conventions (C# and F#)

> *These are the rules for writing and reviewing C# and F# in Spruit, everything under `dotnet/`. Apply them to new files and changed lines, and start with "Rules at a glance". "Stop and report" lists the changes that are the maintainers' decision, not the author's. "Before you finish" lists the `just` recipes to run before opening a pull request.*

The rules are written to be followed literally, by people and by coding tools alike. Where a rule gives a number, the number is the rule. A rule binds new files and changed lines; do not churn existing code only to meet it.

Behaviour (the event model, the rules for the seam between files and live and for the merge, gaps and watermarks) is set by the specification in `spec/` and the records in `docs/decisions/`, not by this page. Where code and specification disagree, the specification wins until it is changed.

## Rules at a glance

- **Which rule wins.** The specification and decision records, then this page, then the upstream guides. See [Which rule wins](#which-rule-wins).
- **Stop and report.** Some changes are the maintainers' to decide. See [Stop and report](#stop-and-report).
- **Hot paths.** No heap allocation (with one exception, for the default form of an event), boxing or thrown exception in steady state on a hot path, and no lock or interface or virtual dispatch unless the design says so. See [Hot paths](#hot-paths).
- **Function length.** A product function over 50 code lines may not grow; no new one over 80. A test function over 100 code lines may not grow; no new one over 150. See [Function length](#function-length).
- **Comments** say why, about the code as it is, with no history. See [Comments and documentation](#comments-and-documentation).
- **Untrusted input.** Capture blobs, AMQP frames and HTTP responses are bounded before use. See [Untrusted input](#untrusted-input).
- **Exceptions that consumers see.** Standard types first, no secret or event contents in any error, and no base class for all of Spruit's exceptions. See [Exceptions that consumers see](#exceptions-that-consumers-see).
- **Exception comments.** Every member with code, private ones too, says which exceptions can really leave it. See [Exception comments](#exception-comments).
- **C#:** `var` only when the right-hand side makes the type plain; seal classes not designed for derivation; `!` only with a reason; `ConfigureAwait(false)` on every `await` in a library; catch-all only at a containment boundary; suppressions name their rule and reason. See [C# conventions](#c-conventions).
- **F#:** Fantomas formats; errors are values or specific exceptions, with no `failwith` in product code; nulls stay at the edges; match every case of a repository union where each case does something different. See [F# conventions](#f-conventions).
- **Tests.** xUnit v3 on Microsoft.Testing.Platform; Shouldly in C#, Unquote in F#, CsCheck for properties; a test counts once you have seen it fail. See [Tests](#tests).
- **Before you finish.** Run the recipes. See [Before you finish](#before-you-finish).

## Which rule wins

When two rules disagree, the one higher in this list wins:

1. **The specification and the decision records** in `spec/` and `docs/decisions/`.
2. **This page.** For a language's style and idiom, its own section here wins over the shared sections.
3. **The upstream guides** listed under [Upstream references](#upstream-references). For C#, dotnet/runtime's coding style ranks above Microsoft's general conventions; for F#, Microsoft's F# style guide, then Fantomas's defaults.

Where this page departs from an upstream guide, it says so.

## Scope

| Area | What it is | How the rules apply |
| --- | --- | --- |
| Libraries | the packable projects under `dotnet/src/` | All rules, plus [Hot paths](#hot-paths) on the read and merge paths |
| Tests | the `*.Tests` projects under `dotnet/tests/` | The test rules, and the product rules where they make sense |

The libraries are C#. The F# package (`Spruit.FSharp`, a surface over the C# core) comes after the per-partition reader, and the F# rules here are ready for it.

## Stop and report

Data-structure and contract design is the maintainers' decision. Stop and report, instead of fixing, when the only fix you can find:

- **changes a public signature:** a public member's name, parameters, return type or accessibility, in any package. That includes every line in a `PublicAPI.Shipped.txt` or `PublicAPI.Unshipped.txt`, and an `internal` member granted to another product assembly by `InternalsVisibleTo` (a grant to a test project does not count);
- **changes a data shape other code depends on:** a struct's layout, a record's fields, a union's cases, or a field moved into a shared or lazily created wrapper;
- **changes a wire or file format,** or anything the specification or the golden test data fixes: the .NET and Rust implementations must produce identical item streams from the same inputs, except where the specification states a freedom ([Testing strategy](../design/testing-strategy.md#cross-implementation));
- **adds to a [hot path](#hot-paths) an allocation, lock or boxing step**, or an interface or virtual dispatch the design does not name; or
- **needs new unsafe code:** in C#, a pointer dereference, pointer arithmetic, `fixed`, `stackalloc` into a pointer, a call to `Unsafe.*`, `MemoryMarshal.*`, `NativeMemory.*`, `Marshal.*`, `CollectionsMarshal.*` or `GC.AllocateUninitializedArray`, or a use of `[UnsafeAccessor]`, `[UnsafeAccessorType]` or `[SkipLocalsInit]`, even inside a type already declared `unsafe`; in F#, `NativePtr`, `NativeInterop`, `Unsafe.*`, `MemoryMarshal` or `Marshal` code, a P/Invoke, or a `#nowarn` of a safety warning, one about unverifiable code such as [FS0009](https://learn.microsoft.com/dotnet/fsharp/language-reference/compiler-messages/fs0009).

Report the conflict, the fixes you tried, and the options with their costs. Local refactors stay yours: extracting a private helper, regrouping private fields, renaming a local.

**Two things need a maintainer's approval**, not only a reviewer's: any new unsafe code, each site of which still needs a comment that proves its obligations ([Unsafe code and interop](#unsafe-code-and-interop)); and a new allocation, lock or boxing step on a hot path (copying a large struct counts).

## Comments and documentation

Comments are for the reader of the code as it is now.

- **Say why:** the invariant, the trade-off, the reason a simpler form would be wrong. Do not restate what the code says.
- **Write plain, complete sentences**, with a capital letter and a full stop.
- **No history:** who wrote what, which review asked for it, what the code did before. That belongs in the commit message, the pull request and the decision records. When a reason is told as a story, keep the reason in the present tense and drop the story.
- **No dates**, and no "yet" or "now" that will silently go stale. State the condition instead.
- **No capitals for emphasis**, and no banner blocks.
- **No codes a reader cannot resolve from the repository**, such as review rounds or finding numbers.
- **Allowed references**, each written once: a decision record or a section of the specification that makes the behaviour correct, or the issue that tracks an open limitation (`See #123 for the archive-tier case.`). When the issue closes, the comment changes with the code that closes it.
- **A design that needs pages of prose** belongs in `spec/` or a decision record, linked once from the type's doc comment.
- **Doc comments on every public item**, saying what it is for and what it guarantees, in one to three sentences for most items. In C# library projects the build fails on a public item without one; F# is checked in review for now ([documentation guide](documentation.md)). Test classes and methods are exempt: their names say what they check. Internal and private members get a summary only when the name and signature do not tell the reader enough; the exceptions that can leave them are named either way ([Exception comments](#exception-comments)). C# uses XML doc comments (`<summary>`, `<inheritdoc/>` on implementations); F# uses `///` with the same XML tags and no Markdown headings or bold.
- **A borrowed buffer's lifetime is documented** where it is handed out: say how long a `ReadOnlyMemory<byte>`, span or array the caller receives stays valid, and who owns it.

Bring a whole file's comments into line in a comment-only pull request, not inside a behaviour change.

## Function length

- **A function already over 50 code lines may not grow.** To add behaviour, extract a named helper first, then add.
- **A new function over 80 code lines is not allowed.**
- **Test functions** have higher limits: one already over 100 code lines may not grow, and a new one may not exceed 150.
- **A code line** is a line of the function's body with a token on it. The body's own braces, blank lines and comment-only lines do not count. Methods, constructors, accessors, operators, module-level and class-level `let` functions, and tests count as functions. A value binding that is a data literal is not a function.
- **Nested functions and lambdas count toward the enclosing function**, so nesting a helper does not shorten anything; extracting means a member or a module-level helper.
- **Nesting deeper than four levels** in a changed product function needs an explanation in the pull request.

Split by cohesion: a helper does one nameable thing. Meziantou's MA0051 reports long methods as a suggestion only; this rule, checked in review, is the one that counts.

## Locks and callbacks

- **No `await` inside a lock**, and no lock held across a call that can block.
- **Do not call code you do not control while holding a lock**, unless the type's doc comment states the lock order and the callee's limits (it must be synchronous and bounded, retain no buffers and not re-enter).
- **Enter multiple locks in the same order** on every path.
- **Every shared mutable field has a stated threading model** in its doc comment or the type's: who writes it, who reads it, and what orders them.
- **Prefer atomics** for a counter or a flag: `Interlocked` for read-modify-write, `Volatile.Read` and `Volatile.Write` for publication. A protocol that spans several machine words takes a lock or a documented ordering argument.

## Hot paths

A hot path is code that runs per event, per Avro record or block, per AMQP message, or per merge step, and anything such code calls, except a branch the code marks and keeps cold (a failure path, or one-time setup). When in doubt, treat it as hot and ask.

On a hot path:

- **No heap allocation in steady state.** In C# that also means no boxing, no capturing or non-static lambda, no LINQ, no string formatting or interpolation, no `params` array, and no iterator or `async` state machine per item. In F#: `voption` rather than `option`, struct tuples for short returns, no `Seq` in the per-item loop, no `sprintf` or `%A`, no closure capturing a struct. One exception: where the default form of an event is made, the record that the consumer owns and the memory for what it holds, such as its body, may be allocated; the pooled form gets no exception ([decision 0036](../decisions/0036-who-owns-an-events-memory.md)).
- **No lock** unless the design says so.
- **No interface or virtual dispatch** unless the design says so. A seam on a hot path (a place where an implementation can be substituted) is a `struct` implementing the interface, passed as a constrained generic argument (`TSink : struct, ISink`), so the JIT specialises the call away. A call through an interface-typed field is dispatch, whatever type implements it.
- **No exception thrown in steady state.**
- **Every new hot method has a steady-state allocation test.** Measure with the tests' `Allocations.InRounds`, in a class with `[Collection(MeasuringTests.Name)]`: the runtime can allocate for itself on the test's thread, above all after a garbage collection, and a single measurement counts that too. The helper has the runtime not collect meanwhile, and fails if it did. It can miss an allocation that comes only once.
- **Cap every `stackalloc`** with a named constant, never `stackalloc` in a loop (CA2014), and use `Span<T>` for synchronous buffers and `Memory<T>` only where a buffer must be stored or survive an `await`. Pooled buffers (`ArrayPool<T>`) have one owner who returns them.

Off hot paths, clarity wins. Measure before optimising, with BenchmarkDotNet in Release, no debugger attached, consuming every result; `[MethodImpl(MethodImplOptions.AggressiveInlining)]` goes only where a benchmark shows the gain.

## Requests

- The reader's rules do no I/O and read no clock. They are told what arrived and what time it is.
- Every request to the outside goes through the one place where a layer for faults can stand. Do not call the client library from anywhere else.
- The layer for faults only decides: go ahead, wait, refuse, or send the request and lose its reply. The code through which the answer passes stays in one place, and as short as it is.

This is for requests, and not for code that runs for each event.

## Untrusted input

Capture blobs, AMQP frames, and HTTP and storage responses are untrusted bytes, and may be malformed or hostile.

- **Check every length, offset and count** read from the input against the bytes actually present, with checked arithmetic, before you allocate, index or slice.
- **Bound the work:** cap allocation, decompression, decoding and retained output, and charge the work to a budget that rejects the input when it runs out.
- **Keep the bounds through a refactor**, and test each refusal with a small injected budget.
- Never throw an unexpected exception type on bad input: return or throw the documented error.

## Exceptions that consumers see

These principles apply to C# and F#. For throwing and catching, see [Exceptions](#exceptions) for C# and [Errors and nulls](#errors-and-nulls) for F#.

1. **Use a standard .NET type where one fits.** Let an exception from a library underneath pass through unchanged, unless Spruit adds meaning to it; then make the original the inner exception. One limit comes first: **an error never holds a secret, such as a signed URL, or [an event's contents](../design/decoder-boundary.md#errors), even in an error it wraps.** If the original may hold either, throw a new exception that keeps nothing of the original, neither its message nor its data, and says only what is known to be safe. Give a blob's name, never a signed URL. There is one exception: an exception that the program's own function threw may be the inner one. It is the program's, and Spruit says nothing of what is in it ([decision 0158](../decisions/0158-how-a-send-in-dotnet-tells-what-became-of-its-events.md)).
2. **Add a type only where a consumer needs it:** to handle that failure differently, or to act on data that the exception carries. The type is public. It derives from the nearest standard type that says the same thing, or from `Exception` if there is none to derive from.
3. **No internal exception type crosses a public boundary,** not even as an inner exception, because a consumer cannot catch it by its type. Throw the documented public type instead, without the internal one. A change that could let one out brings a test that none gets out.
4. **Document every exception that can leave a public member,** as [Exception comments](#exception-comments) says. It is part of the contract: throwing a different type later can break a consumer's code.
5. **Add no base class for the name's sake.** There is no `SpruitException`. A .NET class has only one base class, and it should say what kind of failure happened, not which library met it.

For example, a consumer may want to tell a damaged Capture file from a failed download, and to report where the damage is. `InvalidDataException` says nearly the same thing, but it is sealed. So `CaptureFormatException` derives from `Exception`. It carries the kind of error, the file's name if it is known and, where there is one, the byte offset ([decision 0043](../decisions/0043-the-public-error-for-a-refused-capture-file.md)).

## Exception comments

**Every member with code has an `<exception>` tag for each exception that can really leave it.** A member is a method, constructor, property or operator, or an F# function. The exceptions are the ones it throws itself and the ones it lets through from a call, calls into the .NET library included. The rule applies to C# and F#, and to private members too: the list of a public member is only as good as the lists of the members that it calls. Tests are exempt.

| Exception | Has a tag? |
| --- | --- |
| One that the code has ruled out, such as for an index that it has checked | No. If it comes anyway, that is a bug |
| One that any code can meet, such as `OutOfMemoryException` | No, unless the member throws it itself |
| `OperationCanceledException` | Yes, if the member takes a cancellation token and lets the exception escape |
| What a caller's own delegate or stream throws | In words, since its type is not known: "An exception from `handler` comes out unchanged" |
| One that a base class or an interface already declares | `<inheritdoc/>` is enough, if it comes in the same cases |

The tag says when the exception comes, in the terms of this member. Where the name says enough about the rest, the tag stands alone, without a summary:

```csharp
/// <exception cref="CaptureFormatException">The size is damaged, negative, more than the bytes left or over its limit.</exception>
private int ReadSize(ref AvroCursor cursor)
```

When a change lets a new exception out of a member, or stops one, follow its callers and correct their tags too.

**The build of a C# library fails on most missing tags** (`Ex0100`, `Ex0101` and `Ex0103`, from an analyzer). When it does:

- If the exception can leave the member, add the tag, and check the callers. For `Ex0103`, write the constructor out, so that it can carry the tag.
- If the code rules the exception out, say why in a comment on the member, and add a line that tells the analyzer:

  ```csharp
  // The format is a constant and valid.
  // ExceptionAdjustment: M:System.Int32.ToString(System.String) -T:System.FormatException
  ```

  If the reason holds throughout Spruit, put the adjustment in [`dotnet/ExceptionAdjustments.txt`](../../dotnet/ExceptionAdjustments.txt) instead. Omit the `// ExceptionAdjustment:` prefix and explain the reason in a comment beginning with `#`. The [analyzer's README](https://github.com/Tetractic/ExceptionAnalyzers#exception-adjustments) describes the format.
- `Ex0000` means that the project has no documentation file, so the analyzer sees nothing. Set `GenerateDocumentationFile` to `true` again.

**Review also checks the following cases, which the analyzer can miss:**

- a tag for an exception that can no longer leave the member, and words that are not true;
- an exception that the language itself throws, from a cast or checked arithmetic, for example;
- an exception from a field's initializer, an iterator, an implicit conversion operator, or a call that the compiler adds, such as `Dispose` at the end of a `using`;
- an exception from a delegate whose type does not document it, or from a task that is not awaited at once;
- an exception that the called member does not document, or documents wrongly;
- `ArgumentException`, `InvalidCastException`, `IndexOutOfRangeException`, `DivideByZeroException` and `KeyNotFoundException`, and types derived from them, when they come from a call;
- `InvalidOperationException`, and types derived from it, when it comes from a public or protected member;
- `NullReferenceException`, `StackOverflowException` and `UnreachableException`, even if the member throws them itself;
- F# code. Its compiler does not check the type that a tag names either.

## Build settings

Everything below except the SDK, which `global.json` pins, is set in `dotnet/Directory.Build.props`, `dotnet/Directory.Packages.props` and the root `.editorconfig`, so a new project inherits it. A library can set its own package icon.

| Setting | Libraries (`dotnet/src`) | Tests (`dotnet/tests`) |
| --- | --- | --- |
| Target frameworks | `net10.0;net11.0` | `net10.0;net11.0` |
| SDK | 11.0.101. If it isn't installed, .NET uses the newest installed patch of 11.0.1xx that is later than that (`rollForward: patch` in `global.json`, [decision 0198](../decisions/0198-ci-asks-for-the-exact-dotnet-sdk.md)) | the same |
| `Nullable` | enable | enable |
| Warnings as errors | all | all |
| `AnalysisLevel` | `latest-all` | `latest-recommended` |
| `EnforceCodeStyleInBuild` | yes | yes |
| Third-party analyzers (C#) | Meziantou, IDisposableAnalyzers, VS Threading, BannedApiAnalyzers, PublicApiAnalyzers, Tetractic's ExceptionAnalyzers | Meziantou, IDisposableAnalyzers, VS Threading, BannedApiAnalyzers |
| `GenerateDocumentationFile` | yes | no |
| Package validation, AOT and trimming analysis | yes | no |

- **A test project** is any project whose name ends in `.Tests`. It is an executable on Microsoft.Testing.Platform and is never packed.
- **Severity changes** go in the root `.editorconfig`, each with a comment saying why. The `[*.cs]` section is for all C# in the repository, `[dotnet/**.cs]` for the libraries and their tests, and `[dotnet/tests/**.cs]` for the tests alone; the later one wins. For a single site, suppress it there with its reason instead (see [Suppressions](#suppressions)).
- **Forbidden calls (C#):** the build fails on a use of anything in [`dotnet/src/BannedSymbols.txt`](../../dotnet/src/BannedSymbols.txt), for libraries, or in [`dotnet/tests/BannedSymbols.txt`](../../dotnet/tests/BannedSymbols.txt), for tests (`RS0030`). An approved exception is a [suppression](#suppressions) where it is used. A misspelt entry reports nothing, so give each new one a use, once, in [`dotnet/ForbiddenUses/Uses.cs`](../../dotnet/ForbiddenUses/Uses.cs) (libraries) or [`dotnet/tests/ForbiddenUses.Tests/Uses.cs`](../../dotnet/tests/ForbiddenUses.Tests/Uses.cs) (tests), under a comment that names it. `just dotnet-forbidden-uses` fails if an entry has no use, or if a use does not report its own entry. It does the same for the rules in a list of its own, which `.editorconfig` raises to errors for this code. Add a rule shared by both projects to `s_raisedRules` in `tools/tasks.cs`, with a use in both files. For a rule that applies to only one project, extend `ForbiddenUses` to accept more than one such rule, add the rule to that project's call and give it a use in that project's file. The analyzer does not see an attribute on a local function, so `just lint` looks for `[UnsafeAccessor]`, `[UnsafeAccessorType]` and `[SkipLocalsInit]` in the libraries' text; an approved one takes a `#pragma`.
- **Two of the three rules on [requests](#requests) are checked.** The client types of the storage library are on the list of forbidden calls, and only `Storage/StorageContainer.cs` has exceptions. A reader takes the work of a request from there and runs that. `RequestRuleTests` fails if another file names one of these clients, or a method there that sends a single try, or if any file but `Tokens/CredentialCalls.cs` calls the program's credential. It also lists the files with the reader's rules, and fails if one of them names a clock, or something that waits, sends or reads. A new file with rules belongs in that list. It looks for names, so it finds a slip and not every way round. Both checks are about requests, and not meant for code that runs for each event.
- **Packages:** versions live in `dotnet/Directory.Packages.props` (central package management); a project file names a package without a version. Analyzer references use `PrivateAssets="all"`. The only package source is nuget.org (`NuGet.Config`). Check a new dependency's licence first: Spruit's .NET packages are MIT-licensed, so a dependency they ship with must have a licence compatible with MIT ([decision 0003](../decisions/0003-licensing.md)). A build tool may be under a copyleft licence on three conditions ([decision 0044](../decisions/0044-copyleft-build-tools-for-dotnet.md)).
- **A core package takes a dependency that reaches its users only when its function needs it,** or when it is a small convenience under decision 0027's conditions. `Spruit.Core` and `Spruit.EventHubs` are core packages; support for anything else goes in a separate optional package. Test projects' packages, and `PrivateAssets="all"` tools that add no package or library to what ships, are outside this rule ([decision 0027](../decisions/0027-core-packages-take-only-needed-dependencies.md)).
- **Package metadata** (authors, licence `MIT`, repository, Source Link) is set once for every packable project. Each packable project keeps a `README.md` beside its project file. That README becomes the package's page on nuget.org.
- **Package icon:** to give a package its own icon, set `PackageIcon` in a `PropertyGroup` of its project file. The value is the PNG's file name in [`assets/icon/`](../../assets/README.md#nuget-package-icons), without a folder. If you leave `PackageIcon` out, the package ships `spruit-icon-128-dark.png`.
- **Public API:** each C# library tracks its public surface in `PublicAPI.Shipped.txt` and `PublicAPI.Unshipped.txt`. A new public member goes into `PublicAPI.Unshipped.txt`; the build fails without it (RS0016).
- **Strong names:** every assembly is signed with `dotnet/Spruit.snk`, and the build fails if one is not. A project needs no setting of its own, and an `InternalsVisibleTo` item without a key gets Spruit's public key. The key pair is public on purpose. Never change it ([decision 0038](../decisions/0038-strong-names-for-the-dotnet-assemblies.md)).
- **Warnings raised by an MSBuild task** (`warning :` with no code, such as Source Link's "no remote" warning) are not made errors by `TreatWarningsAsErrors`. Read the build's warnings yourself.
- **Solution:** `dotnet/Spruit.slnx`.

## Formatting

- **C#** and the MSBuild files: [CSharpier](https://csharpier.com/), `printWidth: 120` (`.csharpierrc.yaml`). `.csharpierignore` lists only files that must not be reformatted.
- **F#:** [Fantomas](https://fsprojects.github.io/fantomas/), configured in one place, the root `.editorconfig`'s `[*.{fs,fsi,fsx}]` section. `.fantomasignore` lists only files that are not ours or whose bytes are pinned.
- **Both** are pinned in `.config/dotnet-tools.json`. `just dotnet-format` formats; `just dotnet-format-check` checks, and CI runs it. Do not hand-format against either tool; if the result reads badly, restructure the code.
- LF line endings, UTF-8 and four-space indentation everywhere (root `.editorconfig`); two spaces in MSBuild, JSON, YAML and Markdown files.

## C# conventions

### Naming

Public names in C# and F# also follow [decision 0023](../decisions/0023-naming-rules-for-the-public-interface.md): no type carries the brand name, none is named bare `Stream`, and no protocol word appears outside the Event Hubs connector.

| Element | Convention | Example |
| --- | --- | --- |
| Namespace | PascalCase, matching the folder | `Spruit.EventHubs` |
| Class, struct, record, enum, delegate | PascalCase | `CaptureBlobIndex` |
| Interface | PascalCase with an `I` prefix | `ICheckpointStore` |
| Method, local function, property, event | PascalCase | `ReadBlock` |
| Async method | PascalCase with an `Async` suffix | `ReadBlockAsync` |
| Constant (any visibility, fields and locals) | PascalCase | `MaxBlockSize` |
| Private or internal instance field | `_camelCase` | `_partitionId` |
| Private or internal static field | `s_camelCase` | `s_sharedPool` |
| Thread-static field | `t_camelCase` | `t_scratch` |
| Parameter, local | camelCase | `sequenceNumber` |
| Primary-constructor parameter | camelCase without a leading `_`, except PascalCase for positional record parameters | `options` |
| Type parameter | `T`, or `T` plus a descriptive name | `TSink` |
| Flags enum | plural | `ReaderOptions` |

- **The build enforces the capitals and prefixes** (IDE1006), and `Async` (VSTHRD200). Left to review are the thread-static prefix, the flags enum's plural, a namespace that does not match its folder, and whether a name describes its thing. The field prefixes are dotnet/runtime's convention. Naming rules cannot see `[ThreadStatic]`, so a `t_` field carries `#pragma warning disable IDE1006 // Thread-static fields are named t_camelCase.` and its restore.
- **Acronyms in Spruit's own names are PascalCase**, two letters included: `AmqpLink`, `SasToken`. Framework names keep their own casing (`System.IO`).
- No abbreviations a newcomer would have to guess. Booleans read as assertions: `isLive`, `hasGap`. Use `nameof(...)` rather than a string literal that names a member.

### Layout

CSharpier owns layout. What it does not decide:

- **File-scoped namespaces**, `using` directives at the top, outside the namespace, `System.*` first. The build enforces the first two.
- **Fields first**, then constructors, properties and methods.
- **Always write the access modifier.** Modifier order: access, then `static`, then `readonly`. No `this.` unless it is needed.
- **One type per file** by default; a small type that exists only to serve the main one may share its file. Large types split into `partial` files by responsibility, named `Type.Responsibility.cs`.
- **File length:** aim under 500 lines; split a file approaching 1,000 lines by cohesion.
- **Non-ASCII characters in string and character literals** are written as `\uXXXX` escapes.

### `var`

Use `var` only when the right-hand side makes the type plain: a `new` expression, a cast, or a call that names the type it returns, such as `TimeSpan.FromSeconds(1)`. Otherwise write the type, including in `foreach`. Always write a built-in type, such as `int`, `string` or `object`, even after a cast: `int n = (int)size`. Target-typed `new()` is fine when the type is named on the left. The build enforces this in the libraries and tests (`IDE0008`).

### Types

- **Seal every non-static class** unless it is designed for derivation. The build enforces it (`MA0053`). Where it reports a class that is designed for derivation, a suppression says so.
- **Prefer `internal` to `public`.** A type is public only when a user of the package needs it.
- **Records** for immutable data with value equality; `readonly record struct` for small immutable values.
- **`readonly`** on fields assigned only during construction, on structs that are never mutated, and on each member that does not change its struct. Do not pass a mutable struct with `in`. Calling a non-readonly member through that parameter can make a defensive copy. Changes to the copy's fields do not reach the caller. The build checks all four (`IDE0044`, for private fields; `IDE0250`, `IDE0251`, `MA0168`).
- **Collection expressions** (`[1, 2, 3]`, `[]`) for initialising collections. The build asks for one in place of an array initialiser, an empty collection, a `Create` method, or a `ToArray` or `ToList` that ends a chain of calls (`IDE0300`, `IDE0301`, `IDE0303`, `IDE0305`).
- **Public API parameters** take the least specific type the method needs; on a hot path, the concrete type or a span. Never return `null` for a collection.

### Nullability

- Do not null-check a non-nullable parameter of a private or internal method.
- **At a public API**, check with `ArgumentNullException.ThrowIfNull(x)` and the other throw helpers (CA1510 to CA1513).
- Prefer `is null` and `is not null`.
- **The null-forgiving operator `!`** is allowed only where you can state why the value cannot be null, in a comment on that line or the one above. Prefer fixing the flow analysis (`[NotNullWhen(true)]`, `[MemberNotNull]`). In tests, `null!` to exercise argument validation needs no comment. In a library, the build refuses `null!` and `default!` (`MA0191`); review checks every other `!`.

### Strings

- **Always pass a `StringComparison`**, usually `Ordinal`; culture-aware comparison only for text shown to a user (MA0001, MA0006).
- **Numbers for machines** (files, protocols, logs that are parsed) are formatted with `CultureInfo.InvariantCulture`.
- Write `""`, not `string.Empty`.

### Exceptions

- **Rethrow with `throw;`**, never `throw ex;`.
- **Standard types:** `ArgumentException` and its family for bad arguments, `InvalidOperationException` for bad state, `NotSupportedException` for an unsupported operation. Never throw `Exception`, `SystemException`, `NullReferenceException` or `IndexOutOfRangeException`.
- **No exceptions for normal flow.** When failure is an expected outcome, such as a gap or an expired position, return it: the `Try` pattern or a result type.
- **Catch the specific exception** you can handle; use `when` filters rather than catch-and-rethrow. A catch of a specific exception that ends in `throw;` is fine.
- **A catch-all (`catch` or `catch (Exception)`) is allowed only at a containment boundary**, even one that ends in `throw;`: clean-up goes in `finally`, and logging in a `when` filter. It carries a comment naming the boundary: the dispatch of a user callback or observer the library does not control, the top of a thread or loop the library owns, or a best-effort dispose or diagnostic path whose failure must not mask the real result. The build fails on a catch of a general exception type that does not throw again (`CA1031`), so there the suppression names the boundary.
- **Clean-up in an async method that owns something.** If memory runs out while the method sets up a wait, the method can skip a surrounding `finally` that contains no `await` (a plain `finally`), an ordinary `using`, or the clean-up of a `foreach`. The work that it waits for may still be running. If the method catches the exception, it can skip these in the `catch` and after it too, and a `lock` there can stay held. So end the work's access to what you lent it, such as a buffer or an open connection, in this case too: with `await using`, in a `catch (OutOfMemoryException)` that throws again, or in a method that isn't async and still gets control on this failure. If you can't safely take it back, leave it with the work until it ends. If this clean-up needs a `lock`, take and release it within one synchronous call. Returning a buffer to its pool doesn't end that access: do it only when the work has ended. If the `catch` stands beside a plain `finally`, both can run, so make that clean-up safe to run twice. Signal that the work has ended only when you know that it has: a failure to set up the wait doesn't show it. This is how the compiler builds async methods by default. With runtime async, don't count on the method's own handlers in such a moment. Spruit's build rejects runtime async in the `Features` property.
- Exception messages are full sentences ending in a full stop.

### Async

- **`ConfigureAwait(false)` on every `await` in a library**: library code may run under a caller's `SynchronizationContext`. Not in tests. The build enforces it (CA2007, MA0004).
- **Never block on a task** (`.Result`, `.Wait()`, `.GetAwaiter().GetResult()`) in code that can be async. No `async void`. The build also refuses a call whose task is dropped on the spot, with `_ =` too, except `_ =` inside an async method (`MA0134`). It cannot follow a task that is stored or passed on.
- **Cancellation:** a public async method takes a `CancellationToken` as its last parameter and passes it on. In xUnit v3 tests, pass `TestContext.Current.CancellationToken`.
- **No synchronous I/O inside an async method** (CA1849, VSTHRD103).
- **A wait for a `SemaphoreSlim` with a time limit takes the time from the `TimeProvider`.** The build refuses the forms of `Wait` and `WaitAsync` with a timeout. Like them, this gives `false` when the time runs out, and an exception with the caller's token when the caller cancels.

  ```csharp
  using var limit = new CancellationTokenSource(timeout, timeProvider);
  using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
  try
  {
      await semaphore.WaitAsync(either.Token).ConfigureAwait(false);
      return true;
  }
  catch (OperationCanceledException)
  {
      cancellationToken.ThrowIfCancellationRequested();
      return false;
  }
  ```

  If the timeout has already cancelled the linked token when `WaitAsync` starts, the example gives up even if the semaphore is free. This always happens with a timeout of 0. `WaitAsync(0)` never waits, so it may stay, with a suppression that says so.

  If memory runs out while this method sets up the wait, it can skip disposing of both token sources, and the wait can still take the semaphore later. Then nobody gives it back.

### Disposal

- `using` declarations for anything `IDisposable` whose lifetime is the scope. In an async method, see also the rule on clean-up under [Exceptions](#exceptions).
- **The owner disposes.** A type that owns a disposable field is itself disposable. A type handed a disposable it does not own does not dispose it.
- A sealed type implements a plain `Dispose()`; `Dispose` is idempotent and does not throw.

### Locks

- **New locks use `System.Threading.Lock`** (`private readonly Lock _gate = new();`), entered with the `lock` statement. The field's declared type must be `Lock`; typed as `object`, the statement falls back to `Monitor`.
- Where a protocol needs `Monitor.Wait` and `Monitor.Pulse`, lock a private `object` and use `Monitor` throughout.
- One-time initialisation: a `static readonly` field, `Lazy<T>` or `LazyInitializer`.

### Unsafe code and interop

- **Each unsafe operation, or tight group sharing one invariant, has a `// SAFETY:` comment** immediately above it, proving that site's obligations: why the pointer is valid and aligned, why the length is in bounds, why the memory outlives the use.
- Declare `unsafe` on the smallest scope that compiles. Pin for the shortest span.
- A P/Invoke that needs marshalling uses `[LibraryImport]`; one that loads a library by name sets `[DefaultDllImportSearchPaths]`.

### Suppressions

- **Every `#pragma warning disable` names its rule IDs and carries a reason**, and is restored as close after the code as possible: `#pragma warning disable CA1031 // Observer dispatch: a user callback must not stop the reader.`
- **Never write a bare `#pragma warning disable`.** `just lint` fails if one names no rule or gives no reason, or if a `SuppressMessage` names no rule or has no `Justification`. Whether the reason is a good one is for review.
- Prefer `[SuppressMessage("Category", "ID:Title", Justification = "...")]` on the narrowest member when a whole member is exempt.

### What gets past the build

Where a tool can check a rule exactly, we aim to let the build enforce it ([decision 0047](../decisions/0047-static-analysis.md)). These mistakes get past it, or some forms of them do. Look for them in review, and write the test where one is named.

| What can go wrong | What to ask, or test |
| --- | --- |
| A length, offset or count from outside is used before it is checked | Which line checks it? A test with a damaged input for each check |
| A sum with numbers from outside overflows | Are its parts compared first, so that Spruit's own error comes out and not `OverflowException`? |
| `stackalloc` takes a size without a limit | Which constant limits it? |
| A lock or semaphore stays taken after an error | Is it released once on every way out, an exception's too? |
| Two tasks change one field | Who reads and writes this field, and what orders them? |
| A value task is awaited twice | Can any path use it twice? The build sees some cases (`CA2012`), but not a parameter that is awaited twice |
| A `TaskCompletionSource` is made with `TaskCreationOptions.None` | Do its options include `RunContinuationsAsynchronously`? The ban list sees the constructor, not the value |
| A wait with a timeout that is not on the list runs on the real clock, such as `Monitor.Wait` or `Task.Wait` | Can a test replace the clock here? |
| `CancellationTokenSource.CancelAfter` runs on the real clock | Did its source get the clock that a test controls? |
| A task is dropped with `_ =` inside an async method, or stored or passed on | Who waits for it, and who sees its failure? |
| A background loop still runs after `Dispose` | A test for each such type |
| An internal exception gets out, or an error holds a secret or an event's contents | A test for each public error |
| A test asserts nothing | Which change to the code makes it fail? |

## F# conventions

### Formatting and layout

- **Run `just dotnet-format` before every commit.** Do not add `.editorconfig` settings or `.fantomasignore` entries for product code.
- **One concern per file**; split a file approaching 1,000 lines. F# compiles files in project order: pure types and logic early, wiring late.
- **Each compiled `.fs` file starts with a namespace**, with modules inside it.
- **`[<RequireQualifiedAccess>]`** on modules and unions whose names could clash. **`[<AutoOpen>]`** only for a private helper module or for extension members.
- **`open` statements** in layers: `System.*`, then third-party, then Spruit's own, a blank line between layers, alphabetical within a layer.
- **Visibility:** `private` by default; `internal` when another file or the test project needs it; public only for what a user of the package consumes.
- **No side effects in module-level `let` bindings**: a failure there becomes a `TypeInitializationException` cached for the life of the process.

### Naming

| Element | Convention | Example |
| --- | --- | --- |
| Namespace, module, type, union case, property, method | PascalCase | `StreamItem.Gap` |
| Function or non-literal value in a module or class | camelCase | `tryRead` |
| Literal (`[<Literal>]`) | PascalCase | `MaxBlockSize` |
| Parameter, local | camelCase | `sequenceNumber` |
| Interface | `I` prefix | `ICheckpointStore` |
| F# `exception` declaration | PascalCase with an `Exception` suffix | `SchemaMismatchException` |
| Generic parameter | `'T`, or a meaningful PascalCase name | `'Key` |

Acronyms are written as words (`Amqp`, `Sas`); two-letter acronyms follow the .NET design guidelines (`IO`). Test names are backtick sentences that state the behaviour.

### Types and pattern matching

- **Unions and records model the domain.** A closed set of cases is a union, not a class hierarchy or an enum. Name union fields: `| OutOfRange of value: int64 * min: int64 * max: int64`.
- **No type abbreviation for a domain value** (`type SequenceNumber = int64` gives no safety); use a single-case struct wrapper or a unit of measure.
- **Seams:** an injected dependency is a function parameter or a record of functions, with the reason written at the seam. An interface is for a capability several types implement. This departs from the style guide, which prefers interfaces; a function lets a test substitute one behaviour.
- **Match exhaustively.** Where each case of a union defined in this repository does something different, write every case, so a new case fails to compile until it is handled. A wildcard is fine in a predicate that picks out one or two cases, and over enums and primitives. Never suppress FS0025.
- **Mutable structs reached through a byref** are bound with `let x = &...`, never copied with a plain `let`.

### Functions

- **Annotate public functions and members:** every parameter's type, and the return type unless it is `unit`.
- **No partial application or point-free definitions in public APIs.**
- **Pipelines** for transformation chains, one stage per line; `>>` only where the composed function is named and reused.
- **Mutable locals:** `let mutable` for a local no closure captures. Unless unsafe code passes its address on, no other thread can reach such a local, so it needs no `Interlocked` or `Volatile`. An explicit `ref` cell for a value a closure shares; that is where `Interlocked` and `Volatile` apply.

### Errors and nulls

- **Expected failures are values:** a union or `Result<'T, 'Error>`, never `Result` nested in `Result`. A `string` error only for messages a person reads. A stream is the exception: it raises ([decision 0049](../decisions/0049-errors-in-the-fsharp-package.md)).
- **Specific failures** that must be exceptions are F# `exception` declarations with named fields, or `nullArg`, `invalidArg` and `invalidOp`. An `exception` declaration derives directly from `Exception` and never sets `InnerException`, not even from a field of type `exn`. If [a new type](#exceptions-that-consumers-see) needs another base type or an inner exception, write a class. **No `failwith` or `failwithf` in product code**; in tests it is fine for a test's own setup.
- **Catch specific exceptions.** A `with _ ->` that drops the cause needs a comment saying why.
- **No `null` in F# domain code**, and no `[<AllowNullLiteral>]` on F# types. The first line that receives a .NET value that may be null checks it (`Option.ofObj`, `ValueOption.ofObj`), and nothing past that line sees a null. F#'s `| null` types appear only at that boundary.

### The surface over the C# core

- The F# package wraps the C# core; it does not reimplement it. In order of value: stream items as a union so a caller must handle gaps; pipe-friendly modules with curried functions; units of measure on sequence numbers, offsets and ticks; a small computation expression for configuration. No custom operators.
- **Ownership:** a buffer that a callback borrows is valid only until the callback returns; a consumer that keeps any of it copies it first. An event with memory of its own, the default form, stays valid. Disposables have one owner; use `use` for a local.
- **Async code** uses `task { }` and accepts a `CancellationToken`; never block on a task in product code.

### Compiler warnings

F# libraries turn on these opt-in warnings (in `dotnet/Directory.Build.props`), so each is an error there:

- FS3180, a captured `mutable` becomes a heap cell: use a `ref` cell, or restructure. Build Debug and Release when you check: it can appear in one and not the other.
- FS0052, a struct copied to protect it: bind a returned struct to a `let` before calling a member on it.
- FS3559, a type inferred as `obj`: annotate.
- FS3366, `arr.[i]`: write `arr[i]`.
- FS1182, an unused value: delete it, or name it `_name`.
- FS3560, a copy-and-update expression that sets every field: construct the record.
- FS3390, malformed XML documentation.

No new `#nowarn` without a comment giving the reason; prefer a scoped `#nowarn` … `#warnon` pair.

### Gotchas

- With central package management on, the F# SDK adds no implicit `FSharp.Core` reference. `dotnet/Directory.Build.props` adds it to every F# project, so the central pin applies.
- F# cannot see members a C# library declares in a C# 14 `extension` block, such as CsCheck 5's `Gen<T>.Array`; the compiler reports FS0039. Call the compiled static accessor (`GenExtensions.get_Array`) or add a small F# type extension that forwards to it.
- `fantomas check` exits 0 when formatted, 99 when a file needs formatting, and 1 on an error.

## Tests

- **Framework:** xUnit v3 (`xunit.v3.mtp-v2`) on Microsoft.Testing.Platform, not VSTest (`global.json` sets the runner). Every test project in `dotnet/Spruit.slnx` runs on both target frameworks; the documentation site's tests (`docs/site/Spruit.Docs.Tests`, `net10.0` only) run with `just docs-test`.
- **Layout:** one test project per package, `dotnet/tests/<Package>.Tests`, referencing only its package. Test projects may see internals through `InternalsVisibleTo`.
- **Assertions:** Shouldly in C# (`result.ShouldBe(expected)`, `Should.Throw<T>(...)`), not `Assert.Equal`. In F#, Unquote (`test <@ ... @>`) where the expression can be quoted, and xUnit's `Assert` where it cannot (FS3155). No new Shouldly in F#.
- **Property tests:** CsCheck, in both languages, not FsCheck. With one library, a generator written once can serve the C# tests and the F# tests to come. CsCheck shrinks a failing case by generating smaller cases from the same generator, so a shrunk case still has every property the generator guarantees, such as sequence numbers that increase with holes. Use property tests for the invariants: ordering, continuity, round trips, the merge.
- **Names:** C# tests are `Method_Scenario_Expected` (`Seek_ExpiredSequenceNumber_ReturnsGap`). F# tests are backtick sentences, written as functions (`let ``an expired position yields a gap`` () =`).
- **Skip** only for an environmental precondition the test cannot meet, with xUnit's `Assert.Skip`, `Assert.SkipUnless` or `Assert.SkipWhen`, naming the precondition. In C#, that takes a suppression of `RS0030`, with the precondition as its reason. The build refuses a skip in the attribute, `[Fact(Skip = "...")]` (`xUnit1004`). Never skip, filter out or weaken a test to make a run pass.
- **Do not sleep to wait.** No `Thread.Sleep` or `Task.Delay` to wait for something to happen; wait on the condition itself, with a bound. To test what depends on time, pass a `TimeProvider` that the test controls; `Task.Delay` takes one.
- **Process-global state** (environment variables, statics, `EventSource`, `Meter`): xUnit runs test classes in parallel within one process. Inject the dependency instead (a `Func<string, string?>` for environment variables); use `[Collection]` only for state that cannot be injected, never to hide a flaky test.
- **Synchronisation protocols** built on `Interlocked`, `Volatile` or several locks can be tested with [Microsoft Coyote](https://microsoft.github.io/coyote/), which explores the interleavings of a test's tasks, as [Loom](rust.md#miri-and-loom) does in Rust. It checks only the schedules it explores; say what it covered. Coyote is MIT, per [its licence file](https://github.com/microsoft/coyote/blob/main/LICENSE); version 1.8.0, of 15 December 2026, lists `net10.0` and `net11.0` in its packages. It is not a dependency yet: the change that first uses it adds it, and checks the packages it references against [decision 0003](../decisions/0003-licensing.md).
- **Test doubles** are hand-written: fakes behind the internal transport interfaces, functions or records of functions in F#, injected clocks. No mocking library.
- **A test counts only once it has been seen to fail.** For each guard a test protects, break the guard and watch the test go red. One guard per test case: a payload that trips several guards lets a broken guard hide behind the others, which still reject it.
- **Coverage:** coverlet's Microsoft.Testing.Platform extension (`coverlet.MTP`; `coverlet.collector` and `coverlet.msbuild` work only with VSTest), merged and rendered by ReportGenerator. `just dotnet-coverage` writes `dotnet/TestResults/coverage-report/index.html`.
- **Crash evidence:** every test project references `Microsoft.Testing.Extensions.CrashDump`, which is off until asked for: add `-- --crashdump` to `dotnet test` to collect a dump if a test host crashes. `TrxReport` (`--report-trx`, which `just dotnet-test` passes) keeps the results that finished.

### Fuzzing

A fuzzer makes up inputs, keeps those that reach new code, and changes them to make more. Five targets, in `dotnet/fuzz/Spruit.EventHubs.Fuzz`, give such inputs to the decoders of Capture files, of live messages, of a hub's answers and of the fields of numbered events:

- **`blocks`** takes an input as the blocks of a file, behind each of two fixed headers.
- **`header`** takes it as the start of a file, and reads the header. It does not parse the schema in it.
- **`message`** takes it as a live message, splits it into sections, and goes through its lists and maps.
- **`answer`** takes it as steps that write XML, and reads that as a hub's answer over HTTPS about a partition.
- **`envelope`** takes it as the properties of an event, and reads the number that a sender gave the event. It reads the values as bytes and, where they are UTF-8, as texts, and both again with the right check value.

The remarks on each target's class say what has to hold. **They test Spruit's own code only.** .NET's decompressor and its JSON reader see nothing of a made-up input, and its XML reader gets only what .NET's own writer has made of one; keep it so when you change a target.

On Linux, with clang installed, this builds all five and runs one for five minutes:

```sh
just dotnet-fuzz blocks 300
```

- [SharpFuzz](https://github.com/Metalnem/sharpfuzz) and [libfuzzer-dotnet](https://github.com/Metalnem/libfuzzer-dotnet) connect .NET to clang's libFuzzer. Both are MIT, and neither gets into a package. [`tools/fuzz-dotnet.cs`](../../tools/fuzz-dotnet.cs) says how, and where the results are. CI does not fuzz: if .NET code changed, it runs each target once over the inputs that the fuzzer would start from, and searches for no new ones. `just dotnet-fuzz-seeds` does the same and needs no clang.
- **An input that breaks a target can show a fault that nobody has mended yet.** Report it as [SECURITY.md](../../SECURITY.md) says, not in an issue or a pull request. If the fault may be in somebody else's code, stop there and say so in the report.
- A crash is made as small as possible and becomes a test, which comes with the fix.

### Running and filtering tests

- Run every test in `dotnet/Spruit.slnx` with `just dotnet-test`. Run matching tests in one project with `just dotnet-test-method <project> <substring>` or `just dotnet-test-class <project> <substring>`, or directly: `dotnet test --project dotnet/tests/Spruit.Core.Tests -c Release -- --filter-method "*HasPackageName*"`.
- **Filter with xUnit's own flags after `--`** (`--filter-method`, `--filter-class`, `--filter-trait`). Never combine the VSTest `--filter` with any `--filter-*` flag: every test host throws and the run exits 134.
- **Read the exit code, not only the counts.** These codes are `dotnet test`'s own, run directly; through a `just` recipe on Windows, PowerShell reports any failure as 1. `Zero tests ran` with exit 8 is a filter that matched nothing; with exit 5 it is an unknown or duplicated option, not a test failure; exit 2 is a failed test; exit 9 is fewer tests than `--minimum-expected-tests`.
- **`--minimum-expected-tests` counts the whole run**, not each test project, under the .NET 11 SDK. `just dotnet-test` sets it to 1, which fails a run where no test ran at all; it does not catch one project that ran none.
- **Always pass `-c`.** The .NET 11 SDK takes the default configuration from a `Configuration` environment variable, and `DOTNET_TEST_RUNNER` overrides `global.json`'s runner. The recipes pass `-c Release`; keep both variables unset in CI.
- VSTest-era `dotnet test` options that Microsoft.Testing.Platform does not define are forwarded to every test host, which rejects them: exit 5, zero tests.

## Before you finish

1. `just dotnet-format`, then `just dotnet-format-check`.
2. `just dotnet-build`, and read the warnings, not only the errors: warnings raised by MSBuild tasks do not fail the build.
3. The tests for what you touched with `just dotnet-test-class` or `just dotnet-test-method`, then `just dotnet-test`; read the exit code.
4. If you changed a library's public surface, check its `PublicAPI.Unshipped.txt`, and stop and report if a signature changed.
5. Check [Function length](#function-length) on every function you changed, and read your diff's comments once against [Comments and documentation](#comments-and-documentation).

`just dotnet-check` runs `just dotnet-format-check`, `just dotnet-build`, `just dotnet-tasks-build` (which compiles the programs in `tools/`), `just dotnet-forbidden-uses` and `just dotnet-test` in one command. It does not run `just dotnet-format` or the targeted tests in step 3.

In the pull request description, list every allocation, lock or boxing step you added on a hot path, every null-forgiving `!` and suppression, each with its reason, and say how you saw each new test fail.

## Upstream references

- [dotnet/runtime coding style](https://github.com/dotnet/runtime/blob/main/docs/coding-guidelines/coding-style.md): the field prefixes, `var`, sealing, layout.
- [C# identifier naming rules](https://learn.microsoft.com/dotnet/csharp/fundamentals/coding-style/identifier-names) and [.NET coding conventions](https://learn.microsoft.com/dotnet/csharp/fundamentals/coding-style/coding-conventions).
- [Framework Design Guidelines](https://learn.microsoft.com/dotnet/standard/design-guidelines/), for public API.
- [Best practices for exceptions](https://learn.microsoft.com/dotnet/standard/exceptions/best-practices-for-exceptions) and the [ConfigureAwait FAQ](https://devblogs.microsoft.com/dotnet/configureawait-faq/).
- [`Memory<T>` and `Span<T>` usage guidelines](https://learn.microsoft.com/dotnet/standard/memory-and-spans/memory-t-usage-guidelines).
- [Code analysis rules](https://learn.microsoft.com/dotnet/fundamentals/code-analysis/overview).
- Microsoft's [F# style guide](https://learn.microsoft.com/dotnet/fsharp/style-guide/): formatting, conventions and component design guidelines.
- [Fantomas documentation](https://fsprojects.github.io/fantomas/docs/) and [CSharpier documentation](https://csharpier.com/).
- [Microsoft.Testing.Platform](https://learn.microsoft.com/dotnet/core/testing/microsoft-testing-platform-intro) and [xUnit v3](https://xunit.net/docs/getting-started/v3/whats-new).
