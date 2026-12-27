# 0102. Which versions get fixes, and which .NET and Rust they need

> *Only the newest version of each Spruit package gets fixes. Before 1.0, a minor version may break programs, and the change log says how. A patch version is not meant to break any, and never needs a newer .NET or Rust. A new minor version of a crate builds with the newest stable Rust and with the two minor releases before it.*

- **Status:** Accepted
- **Date:** 2026-12-26
- **Deciders:** Peter Shrosbree
- **Issue:** none

## Context

Somebody who is to depend on Spruit asks how long a version gets fixes, what an upgrade can break, and which .NET and Rust it needs. Before this record:

- [The security policy](../../SECURITY.md#supported-versions) gave security fixes to the latest minor series of each package only. Nothing said the same, or anything else, about other fixes.
- Nothing said what a version below 1.0 promises.
- [Decision 0005](0005-dotnet-sdk-and-targets.md) says which .NET versions Spruit runs on and when each is dropped, but not in which kind of Spruit version that happens.
- [Decision 0006](0006-rust-toolchain-and-msrv.md) leaves the rule for the oldest Rust to be decided before the first release.

Spruit has one maintainer and two implementations. Each package has versions of its own ([decision 0002](0002-single-repository.md)). A promise that needs the same fix in several versions of each package multiplies that work.

## Decision

1. **Only the newest version of a package gets fixes,** for security and for everything else. A fix comes out in a new version of that package. Older minor series get none.
2. **Before 1.0, a minor version may break programs.** The change log says what breaks and what to do about it. From 1.0 on, only a major version may, for programs on a .NET or Rust that the new version supports. A patch version never breaks one on purpose. "Breaking" means what [the contributing guide](../../CONTRIBUTING.md#making-a-change) says.
3. **Only a minor or a major version may need a newer .NET or Rust,** after 1.0 too. The change log says so. By itself, that does not count as breaking, but a program on an older .NET or Rust can't take that version.
4. **.NET:** decision 0005 says which versions Spruit runs on, and until when. One that has left Microsoft's support is dropped in the next minor or major version of a package, and not in a patch version.
5. **Rust:** when a minor or major version of a crate comes out, it builds with the newest stable minor release of Rust and with the two before it. If the newest is 1.103, those are 1.101, 1.102 and 1.103. The crate's `rust-version` names the oldest one that it supports. Its patch versions keep that. So from the first release on, each crate has a `rust-version` of its own, which no longer follows the pinned toolchain.
6. **CI builds each crate with the oldest Rust that it supports.** That job is in place before the first release, and checks the oldest Rust that this release is to support. Until then, `rust-version` follows the pinned toolchain, as decision 0006 says.

This record promises no date for a fix. The [security policy](../../SECURITY.md#what-to-expect) says what somebody who reports a vulnerability can expect.

## Consequences

- **Users have to upgrade to get a fix.** Before 1.0, that can mean changing their own code.
- **There is one version of each package to fix.** A fault in both languages still needs a fix, a test and a release in each.
- **The oldest Rust is recent.** Rust has a new minor release every six weeks, so the oldest one that a new crate version has to support is about three to four months old. Somebody who has to stay on an older Rust stays on an older version of the crate, without fixes.
- **New features of Rust have to wait** until the oldest supported release has them.
- **A dependency can get in the way.** If a dependency's new version needs a newer Rust than the crate supports, a patch version cannot take it, not even for a security fix. A new minor version can, if the dependency builds with the oldest Rust that this version has to support. If not, the fix has to wait, or be made in another way.
- **The promise can grow.** From 1.0 on, an older minor series could get security fixes for a while. To take such a promise back would be harder than to add it.

## Alternatives considered

### Security fixes for the previous minor series too

From 1.0 on, each minor series would get them for six months after the next one comes out. Users could take a fix without a larger upgrade. But one fix can then need several releases in each language. There are no users yet who could say whether they need that.

### A long-term version

One version would get fixes until a date years ahead. Large companies like that. But the promise would rest on one person.

### The newest Rust only

The code could use every new feature at once, and no CI job would be needed. But crate users on an older Rust would have to update to the newest Rust to get a fix.

## References

- [Decision 0005](0005-dotnet-sdk-and-targets.md): the .NET versions. Unchanged.
- [Decision 0006](0006-rust-toolchain-and-msrv.md): the pinned Rust toolchain. This record gives the rule that it left open.
- [How Rust is released](https://doc.rust-lang.org/book/appendix-07-nightly-rust.html): a new stable release every six weeks.
