# 0184. An offset that the hub can't be asked for

> *A program can start a read at the offset of an event. Some texts can't be put to the hub as an offset, and the hub refuses others. In both cases the reader looks for the event in Capture's files, and if it isn't there, the error says what the hub did.*

- **Status:** Accepted
- **Date:** 2026-12-31
- **Deciders:** Peter Shrosbree, by delegation
- **Adds to:** [0098](0098-when-only-the-offset-differs.md) (point 9), which leaves open how the reader tells that a refusal is about the offset; and [0119](0119-a-start-at-an-offset-can-carry-the-number.md) (point 2)
- **Supersedes in part,** for the offsets of point 1: [0055](0055-where-a-read-can-start.md) (point 10, that the reader looks in the hub first, whatever the choice of source) and 0119 (point 2, that it opens a receiver at the offset)
- **Issue:** [#40](https://github.com/pcshrosbree/spruit/issues/40)

## Context

**An offset goes to the hub inside a condition that is written as text,** such as `amqp.annotation.x-opt-offset >= '4071000'`. An apostrophe in the offset would end that text early, and the rest would be read as part of the condition. A word that begins with `@` isn't an offset for the hub: `@latest` stands for its newest event. But an offset can have any form ([EVENT-5](../../spec/event-model.md#fields)), so a file could hold an event with such a one.

**The hub refuses some offsets.** We have seen two conditions:

| What happened | The condition |
| --- | --- |
| [A hub was deleted and made again](../../spikes/results/hub-made-again-run.md), with fewer events than before. A receiver was opened at or after an old offset: 8 of 8 refused | `com.microsoft:argument-error` |
| [A hub with two regions](../../spikes/results/geo-replication-run.md) had its first forced promotion. A receiver was opened at an offset from before the second region: 8 of 8 refused | `com.microsoft:georeplication:invalid-offset` |

In both cases, Capture's files can still hold the event. The first condition isn't only for offsets: the hub gives it for a sequence number too.

**The hub's first event can be another one, and its time or its offset can't be used.** An event like that ends a read when it is due ([0045](0045-the-event-model.md), point 3). Here it isn't due. It only shows that the hub's first event isn't the one that the search asks for, and by 0119 the reader then looks in the files.

## Decision

1. **Some offsets don't go to the hub.** The reader opens no receiver for them, and looks in the files, if the read uses them. It never changes an offset to make it fit. These are the ones:
   - an empty one, or one that begins with `@`;
   - one that holds an apostrophe or a control character (U+0000 to U+001F, and U+007F to U+009F);
   - one that can't be written in UTF-8, as a string in .NET with half of a surrogate pair;
   - one that doesn't fit into a request to the hub.
2. **A refusal is about the offset if both of these are true:**
   - it has one of the two conditions above;
   - it comes when the reader tries to open a receiver at the offset, or it ends that receiver before the first event.

   Then the reader looks in the files, as 0098, point 9, says. Every other refusal is an ordinary error of the hub, as before.
3. **The hub's first event is another one also if its enqueued time can't be used,** as long as its offset or its number shows that it isn't the one. The same holds if its offset can't be used, and its number isn't the one that the program gave. If the read begins in the files and the event is a later one, the reader remembers it. Without a usable time, it does so by the number alone.
4. **If no event is found, the error says which of these is true of the hub:** it gave another event, it gave none in time, it refused the offset, or it wasn't asked.

## Consequences

- **A program can start at the offset of every event in a file whose number, time and offset can be used,** also at one that the hub can't be asked for or no longer knows.
- **A refusal for another reason can lead to a search of the files,** since `argument-error` doesn't say what it is about. If the event isn't there, the program still hears of the refusal. The price is the time of the search.
- **A read of the hub alone** ends with `offset-not-found` in the cases of points 1 and 2.
- **What counts as the event stays as it was:** one that has the same text as its offset, and the number too if the program gave one.
- **The specification changes with this record,** in ITEM-19. Each language has tests of its own, also for what goes out to the hub.
- **An offset has no greatest length of its own.** What fits into a request depends on the largest frame that Spruit may send to the hub.

**Not settled here:** what follows if the hub's first event has another offset and no usable number. By 0119, the reader looks in the files. But it can't remember such an event.

## Alternatives considered

- **For point 1, refuse such an offset as a mistake in the program.** It is simpler. But nobody could then start at an event that a file holds.
- **For point 1, send it with the apostrophe doubled.** We haven't tested what the hub makes of it, and a word with `@` would still open somewhere else.
- **For point 2, count `invalid-offset` alone.** Then a hub that was made again ends the read, though the files hold the event.
- **For the length, a limit of Spruit's own,** such as 1,024 bytes. It is simpler to test. But the number would be made up, and no event is known that needs it.
