# 0047. Static analysis: what the build enforces, and what stays out

> *Where a tool can check a rule of our coding guides exactly, the build or a CI check enforces it: a breach fails, and does not only warn. A tool that is often wrong stays out. A check proves that each forbidden call is really reported. The compiler's arithmetic checks stay off for the .NET libraries as a whole.*

- **Status:** Accepted
- **Date:** 2026-12-23
- **Deciders:** Peter Shrosbree
- **Issue:** [#20](https://github.com/pcshrosbree/spruit/issues/20)

## Context

The [.NET](../contributing/dotnet.md) and [Rust](../contributing/rust.md) guides set many rules. Ahead of the live reader, each rule of the .NET guide was broken once in the real solution, to see what the build reports. Most breaches were reported. Some rules looked enforced and were not: the setting for `var`, for example, had no severity. Fourteen C# analysers were then tried on the library's code and on samples with deliberate mistakes.

## Decision

1. **Where a tool can check a rule of the guides exactly, we aim to use it, and a breach then fails** the build or a CI check. It does not only warn: a warning that stops nobody is soon not read. A rule with exceptions that a tool cannot tell apart, such as a namespace that matches its folder, stays with review.
2. **A tool that is often wrong stays out,** even if it sometimes finds a mistake. A code base with many suppressions teaches people to suppress.
3. **An exception is a suppression where it is needed, with its reason.** `just lint` refuses one without a reason in C#. Whether the reason is good is for review.
4. **What gets past the tools gets a test where a test can show it,** and otherwise a question for review. The .NET guide [lists both](../contributing/dotnet.md#what-gets-past-the-build).
5. **Every list of forbidden calls has its proof.** A misspelt entry reports nothing. So a small project uses each entry once, and a check fails unless each use is reported. For .NET it also breaks the rules in a list of its own, which Spruit raises to errors for the libraries and their tests. It runs on one version of .NET for each project.
6. **Checked arithmetic stays off for the .NET libraries** (`CheckForOverflowUnderflow`). Sizes from a file are compared first, so that a sum with them cannot overflow. Some of these sums also carry `checked`, as a second guard.
   - The compiler's check throws `OverflowException`. A damaged file must give Spruit's own error, so each sum would still need its comparison.
   - It breaks a comparison that relies on a cast. `(uint)count > (uint)remaining` also refuses a negative count, because the cast makes it a very large number. With the setting, the cast throws first, unless it is marked `unchecked`.
   - The analyzer of exception comments does not report the new exception.
   - Reading a small map took 6 to 12 % longer, in 21 runs of each build on .NET 10 and on .NET 11, on a busy machine.
7. **For F#,** `Ionide.Analyzers` and `G-Research.FSharp.Analyzers` are added with the first F# code. The `fsharp-analyzers` tool runs both, outside the build. Plant one mistake for each analyzer. The CI step must fail if either analyzer fails to report its mistake. FSharpLint is a separate tool, for style; whether to use it is open.

## Consequences

- **Review can look at what tools cannot see,** and the guide says what that is.
- **A new rule or entry costs a little more:** its use in the proof, and one for each part of a rule that can be switched off alone.
- **Each tool that is added can fail a build after an update,** when it learns a new rule. That is accepted.

## When to look again

| What | When |
| --- | --- |
| Checked arithmetic | A wrong sum gets past the checks in the code, or .NET offers a check whose error the code can choose |
| `cargo-semver-checks` and `cargo-public-api`, which compare a crate's public interface | Before the first release. Until then there is no released version to compare with. The second needs a nightly compiler |
| `cargo-hack`, which can build every combination of features | With the first optional feature of a crate |
| An analyzer for allocations | If the allocation tests miss one that such a tool would have found |
| AsyncFixer, for one of its rules (`AsyncFixer04`) | Whether to use it is open; at the latest, decide with the first async code of the live reader. The rule reports a task dropped after a call on an object managed by `using`. It catches even `_ =` inside an async method, which the present build misses. It was right on five small samples |

## Alternatives considered

The numbers are from the trials of December 2026, on the code of that time.

| Tool | Why it stays out |
| --- | --- |
| SonarAnalyzer | [Its licence](https://sonarsource.com/license/ssal/) (as read in December 2026) does not allow its use together with AI tools, which contributors to Spruit may use. It was not run |
| Roslynator | 10 reports by default, about style or choices already made; 159 with every rule on |
| StyleCop | 467 reports. It contradicts the guide's naming and layout |
| AsyncFixer | It repeats what the present analyzers find, but for the one rule above |
| SharpSource | Two of its rules find what nothing else here does: a `ValueTask` parameter that is awaited twice, and a `stackalloc` without a limit. But they are not exact: on small samples they missed 4 of 7 mistakes and reported 5 of 10 correct uses. The guide lists both mistakes for review |
| ErrorProne.NET | It repeats what the present analyzers and the forbidden calls find, and reported 51 places in correct tests |
| ErrorProne.NET.Structs, for hidden copies of structs | The stable version reported 13 hidden copies of structs in our code. All 13 reports were false alarms. Two preview versions reported none, even of six planted ones |
| Microsoft's PerformanceSensitiveAnalyzers, for allocations on hot paths | 14 of its 21 reports were of boxing in error texts of ours, where today's C# compiler does not box. It does not see into the methods that a hot path calls. The [allocation tests](../contributing/dotnet.md#hot-paths) measure what the paths that they run allocate in the steady state |
| Nullable.Extended | It reports each `!`, but the guide allows one with a reason, and only a person can judge the reason |
| Clippy's `pedantic`, `restriction` and `nursery` groups, whole | `restriction` lints forbid things that are often right, some of `pedantic` are matters of taste, and `nursery` is unfinished. Single lints are taken from them |
| `cargo-machete` | Cargo's own lint `unused_dependencies` (1.100, tried) warns of a dependency that a crate takes and never uses |
| `cargo-geiger`, which counts `unsafe` in dependencies | It gives a number to judge, not a rule to pass. It was not run |

## References

- [Decision 0044](0044-copyleft-build-tools-for-dotnet.md): the licences of build tools.
- [.NET guide, "Build settings"](../contributing/dotnet.md#build-settings), and [Rust guide, "Lints"](../contributing/rust.md#lints): what is on today.
