# 0038. Strong names for the .NET assemblies

> *Every Spruit .NET assembly has a strong name from the first release. The key pair is in the repository and never
> changes. A strong name is part of an assembly's identity; it does not show who built the assembly.*

- **Status:** Accepted
- **Date:** 2026-12-22
- **Deciders:** Peter Shrosbree
- **Issue:** [#32](https://github.com/pcshrosbree/spruit/issues/32)

## Context

A strong name adds a public key to an assembly's identity, and a fully signed assembly also carries a signature. On .NET
Framework, an assembly with a strong name can reference only assemblies that have one too. Spruit supports only .NET 10
and 11 ([decision 0005](0005-dotnet-sdk-and-targets.md)), where [the runtime does not check the signature or use the
strong name](https://learn.microsoft.com/dotnet/standard/assembly/strong-named) to find an assembly. Microsoft's
[guidance for library authors](https://learn.microsoft.com/dotnet/standard/library-guidance/strong-naming) does not
require strong names there. Two things still speak for them:

- **Some users would otherwise meet a failed build.** With an SDK of the 10.0.1xx line, the C# compiler gives warning
  CS8002 when a project with a strong name uses the API of a library without one. If the project treats warnings as errors, it does
  not build. A trial on 22 December 2026 showed this with SDKs 10.0.100 and 10.0.116, the first and the newest of that
  line at the time. SDKs 10.0.200 and 10.0.405 gave no warning, because [a later version of the compiler's build
  files](https://github.com/dotnet/roslyn/pull/80596) turns it off. F# projects got no warning with any of the four.
- **The start is the cheapest time.** Before the first release, nobody depends on the identity of Spruit's assemblies.
  Later, adding a strong name changes that identity, and Microsoft advises against it because it can break code that is
  already compiled.

## Decision

1. **Every .NET assembly built from `dotnet/` has a strong name,** the test assemblies included. An assembly with a strong
   name can give only assemblies with strong names access to its internals, so the test projects need one too.
2. **All of them use one key pair, `dotnet/Spruit.snk`,** which is in the repository with its private key, on purpose.
   Microsoft's guidance suggests this for open-source libraries: anyone can then change the source and build assemblies
   with the same identity. The public key token is `2e8cbd6ca92efa5f`.
3. **The key never changes,** and strong names are never removed.
4. **The settings are shared.** `dotnet/Directory.Build.props` turns signing on for every project, and the build fails if
   an assembly does not have Spruit's public key token or is not fully signed.

## Consequences

- A C# project with a strong name gets no CS8002 warning for its references to Spruit.
- **A strong name proves nothing about where an assembly came from,** because anyone can use the key. Nobody may treat it
  as a sign that an assembly is genuine. The key is used for nothing else.
- **The published private key is not a leak.** A tool that looks for secrets, or a user, may report `dotnet/Spruit.snk`.
  The answer is this record: the key gives access to nothing, and nothing is protected by it.
- A new project gets its strong name without a line of its own.
- If Spruit ever adds a target that .NET Framework can use, its assemblies already have the strong names that such users
  need.

## Alternatives considered

- **No strong names.** Nothing at run time needs them on .NET 10 and 11, and a user who meets the warning can suppress it
  with one line. It was not chosen because the cost of having them is small and comes once, while adding them later would
  change the identity of assemblies that people already use.
- **Only the public key in the repository.** The build would then put the public key in each assembly without a real
  signature ([public signing](https://learn.microsoft.com/dotnet/csharp/language-reference/compiler-options/security#publicsign)),
  or the private key would be a secret of the release build. Keeping it secret would protect nothing, since a strong name
  is not a proof of origin.
