# Specification

This directory holds Spruit's specification: the source of truth that both the .NET and the
Rust implementations follow.

It is written page by page, from what the spikes (short experiments against real Capture files
and a real hub) observe, so that it records observed behaviour rather than assumptions. Its
parts:

- **The Capture file.** The container, its schema, blocks and codecs, and every check a decoder makes.
- **Event model.** The fields of a Spruit event, and how a Capture record and an AMQP message
  are each normalised to those fields.
- **Stream items.** Event batches, watermarks, mode changes and gaps. A mode change is the item
  that reports a switch between the Capture files and the live hub.
- **Seam rules.** A seam is a switch between the files and the live hub, in either direction.
  These rules say how continuity is proven at a seam, and what is reported when it cannot be
  proven.
- **Merge rules.** A partition group is a set of partitions whose streams are merged into one.
  These rules give the order of the events in the merged stream, which is deterministic unless the
  group carries on through a stall, and say when the merged stream may release an event.
- **Envelopes.** The format of an event that carries an identifier and a number, so that a
  reader can find missing and repeated events.
- **Counting.** How an object gives the events of one partition their numbers.
- **The check.** What a reader learns from these numbers: what is missing, and what came before.

## Pages

| Page | Covers | Issue |
| --- | --- | --- |
| [The Capture file](capture-file.md) | How a decoder reads a Capture file: the container, its schema, blocks and codecs, every check and its error | [#20](https://github.com/pcshrosbree/spruit/issues/20) |
| [The event model](event-model.md) | The fields of an event, where each comes from in either source, and how values are converted | [#16](https://github.com/pcshrosbree/spruit/issues/16) |
| [Stream items](stream-items.md) | The four kinds of item, their fields and order, and the canonical form golden data uses | [#17](https://github.com/pcshrosbree/spruit/issues/17) |
| [The merge rules](merge.md) | The merge key, source ids, the release rule, the merged stream's items and the stall policy | [#61](https://github.com/pcshrosbree/spruit/issues/61) |
| [Envelopes](envelopes.md) | The format of an event that carries its number: the fields, the check value, what a reader makes of an event, and what a writer refuses | None ([decision 0125](../docs/decisions/0125-spruit-can-send-events-and-number-them.md)) |
| [Counting](counting.md) | How an object numbers the events of one partition: which number each event gets, what each end of a send does, and what a new run says about earlier ones | None ([decision 0140](../docs/decisions/0140-envelopes-counts-the-events-that-it-writes.md)) |
| [The check](check.md) | What a reader makes of the numbers of events: which are missing, which came before, what nobody can know, and how far each answer holds | None ([decision 0125](../docs/decisions/0125-spruit-can-send-events-and-number-them.md)) |

## Models

A model describes some of the rules in a language that a tool can search. The tool tries every order of steps
in small examples. A model is no part of the specification: if the two differ, the rule is right.

| Model | Covers |
| --- | --- |
| [The merge rules](models/merge.md) | How several sources become one stream: order, watermarks, memory, passing over a quiet source, and endings |
| [The retry rules](models/retry.md) | The calls to a retry strategy, shared tokens, limits and cancellations, and Spruit's own waits |

## How to read a rule

- Each numbered rule has a stable id, such as `ITEM-3` or `MERGE-11`. Cite a rule by its id. An
  id is never reused for a different rule. The rules of a page's canonical form are cited by
  that section's heading.
- A rule is part of the specification once it is on `main`. A rule may restate an
  [invariant](../docs/design/invariants.md) or a [decision](../docs/decisions/README.md), or add
  to them; the pull request that adds a rule says which, and merging it accepts the rule.
- *Open* marks a question, with the issue that settles it.
- A rule that rests on a decision not yet accepted says so, and changes if that decision does.

A change to a rule or a golden case lands in the same commit as the changes needed in every
implementation that already has the behaviour. Rules and golden data for behaviour that neither
language has yet may land before the code ([decision 0068](../docs/decisions/0068-the-reader-is-built-part-by-part.md)).
