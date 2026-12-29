# 0143. Two rules for a writer: the second 60, and spaces in a content type

> *The format of events that carry a number says what a writer refuses, but leaves two rare values open. From now on, a writer refuses every time with the second 60. In a content type, it takes spaces only beside a semicolon. So each event that goes out is a valid CloudEvent, in a form that others can read. Nothing of this is built.*

- **Status:** Accepted
- **Date:** 2026-12-29
- **Deciders:** Peter Shrosbree
- **Adds to:** [0125](0125-spruit-can-send-events-and-number-them.md) (point 1)
- **Changes:** ENV-8 of [the format](../../spec/envelopes.md); three shared cases that took a second 60; and the sentence in [their README](../../testdata/envelopes/README.md) that leaves both values out
- **Issue:** none

## Context

**CloudEvents asks for a time by RFC 3339 and a content type by RFC 2045.** ENV-8 names both, and a writer refuses what doesn't fit. In two places, that isn't enough for two libraries to decide alike:

- **The second 60.** A minute has one only if a leap second was put in, at the end of a month in UTC. RFC 3339 allows it only there. A leap second is announced about half a year ahead, so a library can't know them all.
- **Spaces in a content type.** RFC 2045 can be read so that spaces may stand around the slash and the equals sign, as in older rules for mail. Its own examples have them only after a semicolon.

## Decision

1. **A writer refuses every `time` with the second 60,** with the reason `wrong-format`. A program that has such a time can leave `time` out, since CloudEvents doesn't ask for it, or give one that is near, such as the second 59.
2. **In the message's content type,** outside a value in quotes, a writer takes spaces (U+0020) only in a row that touches a semicolon, before it or after it, however many there are. Everywhere else, it refuses them, with the reason `wrong-format`. So a space in front of `application/cloudevents+json` gives that reason, and not `other-mode`. A tab is refused already, like every control character.

A reader checks neither of the two forms (ENV-3).

## Consequences

- **"Every event that the writer sends is a valid CloudEvent"** (0125, point 1) holds for these two values without an exception.
- **A right time can be refused.** There were 27 leap seconds from 1972 to 2016, and none since. The program hears of the refusal at once, before the event has a number.
- **A leap second could also be taken out,** and the second 59 wouldn't exist in that minute. That has never happened. If it is announced one day, this record has to be looked at again.
- **Three shared cases change** from taken to refused, and new ones cover both rules, among them a space in front of `application/cloudevents+json`.

## Alternatives considered

- **Take the second 60 at the end of any month in UTC.** Then no right time is refused, and the three cases stay. But a leap second that never was goes out too, and the writer gives no warning. Some libraries refuse even a real one when they read.
- **Keep a list of the leap seconds in the library.** It would grow old, and then refuse a right time or take a wrong one.
- **Allow spaces beside the slash and the equals sign too.** A program that reads the event may not take them. And with a space before the slash, `application /cloudevents+json` would get past the rule that finds the other mode of CloudEvents (ENV-3 and ENV-8), so both would have to change. A rule that is too narrow can be loosened later. The other way round, it breaks programs.
