# 0150. The number of an event has a name of Spruit's own

> *The number that a sender gives an event stands in the field `spruitnumber`, and no longer in CloudEvents' `sequence`. Tools may order the events of one source by `sequence`, and Spruit's numbers begin at 1 again with each run. Spruit doesn't write these fields yet.*

- **Status:** Accepted
- **Date:** 2026-12-29
- **Deciders:** Peter Shrosbree
- **Supersedes:** the field `sequence` in [0125](0125-spruit-can-send-events-and-number-them.md) (points 2, 3 and 7)
- **Changes:** the terms, ENV-1 to ENV-3 and ENV-5 to ENV-7 of [the format](../../spec/envelopes.md), its example, the shared cases, and the sample file with numbered events
- **Issue:** none

## Context

Record 0125 puts the number into `sequence`, from an extension of CloudEvents. It also says: "`sequence` begins at 1 again within one `source`, and other tools must not order events by it across runs." Such a tool doesn't read our record. It goes by the extension:

- **[In version 1.0.2](https://github.com/cloudevents/spec/blob/v1.0.2/cloudevents/extensions/sequence.md),** the newest release, `sequence` is a "Value expressing the relative order of the event". Without `sequencetype`, a consumer needs "some out-of-band communication with the event producer" to understand it.
- **[In the draft of the next version](https://github.com/cloudevents/spec/blob/main/cloudevents/extensions/sequence.md)** (read on 29 December 2026), the order holds "within the scope of its `source` attribute". The creator "MUST ensure" that "across the entire set of values used a receiver can determine the order of the events via a simple string-compare type of operation". `sequencetype` is gone.

A run is one writer on one partition, from its start. So one `source` can have several runs as soon as a program starts again or sends to two partitions. Our numbers then break the draft's rule.

## Decision

1. **The number stands in `spruitnumber`,** in the same form and at the same place in the check value as `sequence` before. The version of the format stays 1, since no package is released, and no program has yet been able to write these fields through Spruit.
2. **`sequence` is no field of the format any more, and `sequencetype` is no longer forbidden.** The reader of the fields doesn't look at them, also if one stands under two prefixes. A program can give them to its events. The writer then applies the rules for any other attribute of CloudEvents. It checks neither against the extension: that is for the program.

## Consequences

- No tool that knows the extension puts our events into a wrong order by our number. It doesn't see an order either, unless the program gives `sequence` itself.
- All six of Spruit's own fields begin with `spruit`. If only the number is left of them, the event now fails its check. With `sequence` alone, it passed as an event without a number.
- An event in the earlier form fails its check, since `spruitnumber` is missing. Spruit has never written one but in tests and in the sample file. A sender that somebody else built from the format's page has to change.

## Alternatives considered

- **Keep `sequence` and state its limit in our documentation.** But those whom it misleads use other tools, and don't read that.
- **A `source` of its own for each run.** The draft names this way for further dimensions. But `source` names the sender, and each start and each partition would look like another one to every tool that selects or groups by it.
- **Something saved across a restart,** such as one counter for a `source`, or a rising number for each run. Record 0125 saves nothing. And writers that work at the same time would have to share the counter, or their runs would still overlap.
- **A time in front of the number.** Clocks can go back, and writers on two partitions send at the same time. The values would show an order that isn't there.
- **`sequence` with a `sequencetype` of our own.** Version 1.0.2 allows that. The draft no longer has `sequencetype`.
