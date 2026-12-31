# 0068. The reader is built part by part

> *The specification of one partition need not be finished before any of the reader is built. A part can be built once the rules that it rests on are accepted and have golden data. Rules and golden data for behaviour that neither language has yet may land on `main` before the code. Once a language has the behaviour, a change to its rules lands together with the change to its code.*

- **Status:** Superseded in part by [0187](0187-before-a-switch-after-a-stall-calls-events-lost.md)
- **Date:** 2026-12-24
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0020](0020-conventions-signing-and-one-language-changes.md), its exception for the first specification and when its draft pull request is needed; [0039](0039-a-capture-file-in-memory-and-no-channels-in-the-api.md), its sentence on when the specification of that read lands
- **Issue:** none; it relates to [#19](https://github.com/pcshrosbree/spruit/issues/19) and [#30](https://github.com/pcshrosbree/spruit/issues/30)

## Context

From stage 3 of the [roadmap](../../ROADMAP.md), [decision 0020](0020-conventions-signing-and-one-language-changes.md) wants a change to `spec/` or `testdata/` in one pull request with both implementations, so that `main` never holds a specification that one of them does not follow. Its one exception is "the first specification, written before any implementation exists". It adds that the rule may be revised before stage 3 starts.

The roadmap put the whole specification of one partition before any implementation, apart from the Avro decoder. Both libraries now have the parts of that decoder. The rules for the live hub still have many open points. Reading one Capture file that a program holds in memory needs none of those rules. [Decision 0039](0039-a-capture-file-in-memory-and-no-channels-in-the-api.md) says how a program does it, and the few questions that are open for it can be settled without the others.

## Decision

1. **A part of the reader can be built once the rules that it rests on are accepted and have golden data.** Rules on which it does not rest can still be open. The same pull request can bring the rules, their golden data and the code: merging it accepts the rules.
2. **Rules and golden data for behaviour that neither language has yet can land before the code.** This replaces decision 0020's exception.
3. **Each language can get a part in a pull request of its own.** After the first of them, `main` has the part in one language until the second is merged.
4. **When a rule or a golden case changes, every implementation that already has the behaviour gets the changes that it needs, in the same pull request.** If both have it, that is both, as in decision 0020. It may need none, as when a golden case was wrong and the code already follows the rule. What counts is the behaviour, and not the part for which the change is made: if a new part needs a change to a rule that the decoders follow, both decoders get that change too.
5. **The draft pull request of decision 0020 is for a change that both implementations need,** from a contributor who works in one language. If only one implementation has the behaviour, there is nothing to wait for.
6. **For the read of a file in memory,** points 1 to 4 replace the sentence in decision 0039 by which its rule comes together with golden data and both implementations. What that decision says about the read itself stands.

The rest of decision 0020 stands. The [roadmap](../../ROADMAP.md#2-specification-and-golden-data) names the first parts and their order.

## Consequences

- **A program can read a single Capture file sooner,** and after that a partition from its Capture files alone.
- **`main` can hold rules that no code follows yet,** and a part that only one language has. The status note of a specification page says what is implemented, and changes when a part is merged.
- **Some code may have to be changed again.** A part can turn out to rest on a rule that we thought it did not need, and that rule can still change.
- **Both languages are checked against the same golden data,** whichever comes first.

## Alternatives considered

- **Finish the specification of one partition first,** as the roadmap said. That lowers the risk of changing code again. But reading a file would wait for the rules of a switch to the live hub, which it never makes.
- **One more exception,** for the read of a file in memory alone. The next part would raise the same question again.
- **Both languages in one pull request for each part.** `main` would never have a part in one language only. But the first implementation would wait for the second, and the pull request would be about twice as long.
