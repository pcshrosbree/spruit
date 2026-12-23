# 0044. Copyleft build tools for .NET, on three conditions

> *A tool that only runs while Spruit's .NET code is built may be under a copyleft licence, if Spruit leaves it unchanged, never distributes it, and keeps its reference private. Spruit's .NET packages stay under permissive licences, with everything in them. Rust's
> stricter rule does not change.*

- **Status:** Accepted
- **Date:** 2026-12-23
- **Deciders:** Peter Shrosbree
- **Issue:** none

## Context

[Decision 0003](0003-licensing.md) says to check each new dependency's licence for compatibility. It does not say what that means for a tool that runs during the build and is not part of any package. The question came up with
[`Tetractic.CodeAnalysis.ExceptionAnalyzers`](https://www.nuget.org/packages/Tetractic.CodeAnalysis.ExceptionAnalyzers), a C# analyser that reports an exception that a member can throw but does not document. Its licence is LGPL-3.0-only.

Facts, checked on version 1.5.1:

- **Running it has no conditions.** LGPL-3.0 builds on GPL-3.0, whose section 2 gives "unlimited permission to run the unmodified Program". The conditions on copies
  apply to someone who passes one on, or passes on a changed version.
- **Its output is not covered.** By the same section, the output of a program is covered only if its content is itself a covered work. An analyser's warnings are not.
- **Nothing of it ships.** A small library was packed with the analyser as a private reference and without it. The assembly, the XML documentation and the package's manifest were identical. With an ordinary reference, the manifest listed the
  analyser as a dependency.

This is the project's reading of the licence, not legal advice.

## Decision

1. **A .NET build tool may be under a copyleft licence on three conditions:**
   - **Unchanged.** Spruit uses the tool as its author published it.
   - **Not distributed.** Spruit does not make the tool available to others in any way: not in the repository, a release, a package, a container image, a file that a CI run offers for download, or a CI cache that other people's pull
     requests can read. Whoever builds Spruit gets it from its own source, such as nuget.org, and so does CI.
   - **Private.** Its package reference has `PrivateAssets="all"`, so that no Spruit package lists it as a dependency.
2. **Spruit's .NET packages stay permissive, with everything in them.** A tool that puts material of its own into something that Spruit distributes, such as code from a source generator or text in the documentation, is not a build tool in this
   sense. Its licence is checked like that of a library.
3. **Each tool's licence is still read before the tool is added.** This decision relies on a licence that lets anyone run the unchanged tool without conditions.
4. **The first tool under this rule is `Tetractic.CodeAnalysis.ExceptionAnalyzers`.**
5. **Rust is not affected.** `rust/deny.toml` refuses a crate that can be used only under a copyleft licence, even in tests, until a decision of its own is on record.

This adds to decision 0003 and changes nothing in it.

## Consequences

- **A useful tool is not turned away for its licence alone,** and the rule is the same for the next one.
- **.NET is now looser than Rust.** A copyleft build tool for .NET needs no record of its own if it meets the conditions.
- **GitHub's public dependency graph may list the tool, with its licence.** The graph covers what the build uses, not only what ships. Someone who scans the repository for licences may ask, and this record is the answer.
- **CI does not cache such a tool.** It removes the tool's folder before it saves the NuGet cache, and a .NET build that needs the tool restores it from its package source when it is absent. For each new tool under this rule, the lowercase name
  of its package folder has to be added to that step in `.github/workflows/ci.yml`.
- **The conditions have to be kept by review.** No check in CI looks at the licences of .NET packages, or at what the cache holds.

## Alternatives considered

### Allow this one analyser, with a note beside its version

The conditions would be the same, but the next tool would raise the same question again, and a note beside a version number is easy to miss.

### Allow only permissive licences for .NET build tools

This is the simplest rule, and it is close to Rust's. It would turn away a tool that asks nothing of Spruit or its users, and the check for undocumented exceptions would need another tool, or one written and maintained by the project.

## References

- [Decision 0003](0003-licensing.md): the licences of Spruit's own code and packages.
- [Decision 0021](0021-third-party-code-on-the-documentation-site.md): code under other licences that the documentation site does pass on to its readers.
- [GNU General Public License, version 3](https://www.gnu.org/licenses/gpl-3.0.html), section 2, and the [GNU Lesser General Public License, version 3](https://www.gnu.org/licenses/lgpl-3.0.html).
