# 0149. A writer keeps two rules of CloudEvents' draft

> *The draft of CloudEvents' next version forbids an attribute with the name `data`, and small letters in a time. A writer of numbered events refuses both from the start. No program can use the writer yet.*

- **Status:** Accepted
- **Date:** 2026-12-29
- **Deciders:** Peter Shrosbree
- **Adds to:** [0125](0125-spruit-can-send-events-and-number-them.md) (points 1 and 5)
- **Changes:** ENV-7 and ENV-8 of [the format](../../spec/envelopes.md); one shared case that took a time with small letters; and one new shared case
- **Issue:** none

## Context

A program can give an event further attributes of CloudEvents beside Spruit's fields. The specification of CloudEvents 1.0.2, the newest release, allows two things that the draft of version 1.0.3 forbids (read on 29 December 2026):

- **An attribute with the name `data`.** The draft says under [Naming Conventions](https://github.com/cloudevents/spec/blob/main/cloudevents/spec.md#naming-conventions): "MUST NOT use the name `data` as this is reserved for use by some event formats." [The JSON form of 1.0.2](https://github.com/cloudevents/spec/blob/ce%40v1.0.2/cloudevents/formats/json-format.md) already uses the name for the body.
- **A small `t` or `z` in a time.** RFC 3339 allows them. The draft says of its [type `Timestamp`](https://github.com/cloudevents/spec/blob/main/cloudevents/spec.md#type-system): "While lowercase `t` and `z` are also permitted, only uppercase variants MUST be used."

Both versions have `specversion` = `1.0`, so that field can't tell their events apart.

## Decision

1. **A writer refuses an attribute with the name `data`,** with the reason `name-not-allowed`.
2. **A writer refuses a `time` with a small `t` or `z`,** with the reason `wrong-format`.

A reader looks at neither, and that stays so.

## Consequences

- What a writer lets through keeps these two rules of the draft. It can still change before its release.
- A program that has such a name or such a time gets a refusal, before the event has a number. It can rename the attribute, use capitals, or leave either attribute out.

## Alternatives considered

- **Wait for the release of 1.0.3.** But a refusal that comes later breaks each program that uses the name or the small letters by then.
- **Write the letters of a time as capitals.** Then the event would hold another text than the program gave. A writer changes no value.
