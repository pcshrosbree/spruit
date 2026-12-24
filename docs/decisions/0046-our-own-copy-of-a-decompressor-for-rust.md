# 0046. Our own copy of a decompressor for Rust

> *The Rust crate decompresses `deflate` with its own copy of miniz_oxide's decompressor, with two changes that make it much faster on streams of many small `deflate` blocks. It is a small fork and not a rewrite. It goes back to the original when a release of that does as well on the same streams.*

- **Status:** Accepted
- **Date:** 2026-12-23
- **Deciders:** Peter Shrosbree
- **Issue:** [#20](https://github.com/pcshrosbree/spruit/issues/20)

## Context

Spruit reads files that others wrote, so the time a file takes must stay in proportion to its size. A `deflate` stream is made of blocks. A block is stored as it is, or uses the fixed codes of the standard, or codes of its own. miniz_oxide rebuilds its tables for every block of the last two kinds, although the fixed codes never change. On a stream of many tiny blocks, that takes far longer than the stream's size suggests. The cost is known to its maintainers ([miniz_oxide#198](https://github.com/Frommi/miniz_oxide/issues/198)).

The limits of [decision 0040](0040-how-a-deflate-block-is-refused.md) don't help here: they bound the bytes that come out, and such a stream gives out hardly any.

## Decision

1. **`spruit-eventhubs` has a private copy of miniz_oxide's decompressor,** from upstream's commit `760072554b0e80efc832a681e3affba1e652a030`. That commit has two corrections that the newest release, 0.9.1, lacks: to the check that a match fits in the output ([miniz_oxide#204](https://github.com/Frommi/miniz_oxide/pull/204)), and to the refusal of a distance that reaches before the start of the output ([miniz_oxide#211](https://github.com/Frommi/miniz_oxide/pull/211)).
2. **Two things are changed:** the tables of the fixed codes are constants, and the fast table of other codes is filled by doubling it. Nothing else of what it computes changes.
3. **What Spruit doesn't use is left out** if no build of ours compiles or calls it. The rest stays as it was compared with the original, although Spruit's reader never reaches all of it, such as the zlib header.
4. **The copy is exempt from the crate's strict lints as a whole.** Those lints refuse arithmetic, indexing and other calls that could panic. Rewriting some hundreds of places would undo the comparisons already made with the original. Instead:
   - the crate forbids unsafe code, there too, so a mistake can end in a panic or wrong bytes, but not in a read outside the buffer;
   - a fuzz target, `fuzz_deflate_decompress`, compares every call with the original. Where [zlib-rs](https://crates.io/crates/zlib-rs) reaches the end of a stream within the target's limit on output, it compares the output with that too;
   - a test compares every entry of the constant tables with codes made from the lengths in the standard;
   - two proofs with Kani show that `apply_match`, which copies one match, gives the right bytes and never panics, for a buffer of 16 bytes and a match that fits in it.
5. **The tests go on using miniz_oxide,** to compress. So `cargo deny` still checks the release that they use for security advisories. It can't check the copy.
6. **The fuzz target takes the original from upstream's Git repository,** at that commit. It is the one exception to the rule that a dependency comes from crates.io. A release without the two corrections would differ from the copy on some streams that are not valid. The fuzz package is never published.

This adds to [decision 0003](0003-licensing.md): the copy is third-party material, beside the fonts and the code of conduct that it names. It also changes something that [decision 0040](0040-how-a-deflate-block-is-refused.md) starts from: the Rust decompressor is now code that Spruit controls. The rules of 0040 stay as they are.

## Consequences

- **Streams of many small blocks take far less time.** Of all the streams that were tried, the slowest took 10 times as long for each byte as the slowest ordinary file. With 0.9.1, a stream of empty fixed blocks took about 180 times as long as with the copy.
- **Ordinary files take about as long as before.** Whole files took from 1.5 % less time to 8 % more than with 0.9.1, and pieces of 4 KiB, each compressed on its own, took 9 to 19 % less.
- **It is not the fastest.** On whole ordinary files, zlib-rs took from a little under half to two thirds of the time. On one hostile stream it was 2.41 times as fast.
- **Those numbers** come from one run on one machine, an AMD Ryzen 9 9950X, before the unused parts were left out. The copy as it is here gave the same results on the same streams, call by call. Its speed was not measured again.
- **Corrections don't arrive by themselves.** An advisory or a correction in miniz_oxide's decompressor has to be brought over by hand. Before the test dependency is updated, its changes have to be looked through for corrections that the copy needs, because an advisory against the old release may not be reported after that.
- **Nothing checks the fuzz crate's dependencies automatically,** neither their licences nor their versions. It is never published. They are checked by hand when they change.

## The way back

When a release of miniz_oxide has a correction for #198, Spruit goes back to it if, on the same streams, it is as good as this copy. Then the copy goes, and its notices with it.

## Origin and licence

- miniz_oxide is offered under MIT OR Zlib OR Apache-2.0. Spruit uses it under MIT OR Apache-2.0, so the crate's licence stays as it is. The notices are in [`THIRD-PARTY-NOTICES.md`](../../rust/crates/spruit-eventhubs/THIRD-PARTY-NOTICES.md), and each copied file says where it is from and what changed.
- The constant tables for fixed blocks follow a suggestion by a miniz_oxide maintainer in [miniz_oxide#198](https://github.com/Frommi/miniz_oxide/issues/198); zlib does the same. Going straight to decoding on a fixed block follows a prototype that another commenter described there. Building the fast table by doubling it, with the symbols sorted by code length, is a known method that libdeflate also uses; Spruit's code for it was written separately.

## Alternatives considered

| Alternative | Why not |
| --- | --- |
| Stay with miniz_oxide 0.9.1 | A small file can take very long |
| A limit on the number of blocks | It would refuse valid files, and no number is right for all of them |
| zlib-rs | It is faster, but it uses unsafe code. The copy has none. It was the choice if the copy had failed its proof |
| A decompressor of our own from nothing | Far more code to write and to trust, for the same result |
| Offer the change to miniz_oxide | It was written with a language model. The project accepts no such code, "beyond completely trivial changes and test cases" ([its rule](https://github.com/Frommi/miniz_oxide/blob/760072554b0e80efc832a681e3affba1e652a030/AGENTS.md)) |

## References

- [Decision 0003](0003-licensing.md): licences. [Decision 0040](0040-how-a-deflate-block-is-refused.md): the limits.
- RFC 1951, [DEFLATE Compressed Data Format Specification](https://www.rfc-editor.org/rfc/rfc1951).
