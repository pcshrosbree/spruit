# 0167. Where Rust takes the name of a run from, and who gets the dependency

> *The crate `spruit-envelopes` asks the operating system for the 128 random bits of a run's name, through the crate `getrandom`. That is its first dependency. Everything that numbers events stands behind a Cargo feature, which is on by default, so a crate that only reads can leave both out.*

- **Status:** Accepted
- **Date:** 2026-12-30
- **Deciders:** Peter Shrosbree, by delegation
- **Issue:** none

## Context

[Record 0140](0140-envelopes-counts-the-events-that-it-writes.md) left open where Rust takes a run's random name from: the standard library has no stable call for random bits, and "a new dependency would be a decision of its own". In .NET, the name comes from the system's cryptographic source.

The name keeps runs apart. If two runs get one name, a reader takes honest events for repeats, or reports losses that never were. Until now the crate only read events, and had no dependency.

## Decision

1. **The crate calls `getrandom` itself.** It turns on none of that crate's features for another source. Whoever builds a program can exchange the source by a compiler setting, and then has to make sure that it is cryptographically secure. The documentation says so.
2. **If the system gives no bits, there is no name.** The call ends with an error of Spruit's own, and nothing has changed in the object. No time, counter or weaker source takes their place. A name that the object still has to name as an earlier run is refused in the same way.
3. **A name is drawn only where a new run begins.** While a run is open, a source that fails doesn't matter. A closing event asks for one only if there is something to close.
4. **The Cargo feature `numbering` has everything that writes, and the dependency.** It is on by default. Without it, this crate has no dependency. Its documentation asks other crates that only read to take it with `default-features = false`: Cargo adds features up, so a program can't turn one off that a crate in between leaves on.
5. **The tests run with the feature on and off.**

The default and the feature's name can still change until the first release.

## Consequences

- A program that numbers events gets `getrandom`, and with it `cfg-if` and, on Linux and macOS, `libc`. All are under MIT or Apache-2.0.
- The call that begins a batch can wait while a machine starts, until the system's source is ready.
- After the first release, taking the feature out of the default would break programs that rely on the default for numbering.
- `getrandom` doesn't build for browsers without a setting of the program's. Spruit doesn't build for them in its checks, and says nothing on it.

## Alternatives considered

- **The program hands over the random bits.** The crate would keep no dependency. But each program would have to know what a good source is, Spruit can't tell a bad one from 16 bytes, and only the readers would notice, much later.
- **No feature.** There would be one form to test. But a crate that only reads would get the dependency too, with no way to leave it out.
- **The same feature, off by default.** A crate that only reads would get nothing without having to know of a switch. Numbering would be in a program only if a crate asks for it. Turning numbering on by default later can break a reader's build, for example on `wasm32-unknown-unknown` without a suitable `getrandom` backend. Turning it off breaks programs that rely on the default for numbering. Against it: the crate is there for reading and for numbering, so the plain way should have both. And whoever doesn't find the types may count by hand, the mistake against which 0140 was written.
- **The random keys of the standard library's hash maps.** Its documentation promises nothing for the values that come out.
