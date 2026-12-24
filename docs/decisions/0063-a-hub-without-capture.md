# 0063. A hub without Capture

> *Spruit can read a hub that has no Capture, if the program says so. The hub is then the only origin of its events: every read is live, and reaches back only as far as the hub keeps them. How the reader notices that the link has fallen silent is not settled yet.*

- **Status:** Accepted
- **Date:** 2026-12-24
- **Deciders:** Peter Shrosbree
- **Issue:** none; it relates to [#40](https://github.com/pcshrosbree/spruit/issues/40) and [#21](https://github.com/pcshrosbree/spruit/issues/21)

## Context

Spruit was planned for hubs with Capture: old events come from its files, recent ones from the hub. A service often reads several hubs, and not every one of them has Capture. Without this record it would need a second library for those, and could not put them in one group with the others.

[Decision 0059](0059-a-hubs-settings-are-plain-data.md) requires every hub's settings to name the archive, and leaves open how they say that there is none.

## Decision

1. **The settings of a hub name Capture's container, or say that there is no archive.** Nothing is assumed. A program that says neither gets an error, and never a live read by accident. This record calls the second `Archive.None`.
2. **Without an archive, the hub is the only origin.** Starts, resumes and gaps follow the ordinary rules, with the hub alone to look in. So:
   - There is no mode change, and no gap item with a reason that names the archive.
   - *Earliest* is the earliest event that the hub holds. An offset is looked for in the hub alone.
   - A lost place follows [decision 0057](0057-where-a-live-read-goes-on-after-it-has-lost-its-place.md): one gap item, and the read goes on with the earliest event after the lost one, or waits if there is none.
   - Another event under the same number ends the read with an error, after the gap item, since there is no other origin to go on in ([decision 0062](0062-another-event-under-the-same-number.md)).
3. **The reader asks storage for nothing,** and needs no access to it.
4. **Of the choices of source** ([decision 0053](0053-which-source-a-read-uses.md)), only live first is allowed, and it is the default. Files first and files only are refused with an error when the hub is opened. A limit in time for live first has no effect, since there is no other origin to check or to go to.
5. **Hubs with and without an archive can be in one group.** The merge treats them alike.
6. **A checkpoint can still be used after the program has changed this setting.** It names no origin. If it names an event, the ordinary checks of a resume apply. If it holds a start to make again ([decision 0066](0066-a-checkpoint-can-hold-a-start.md)), the reader makes that start with the origins that it now has, and can find another first event without a gap item.
7. **Spruit does not check whether the settings are true.** If they say that there is no archive, Spruit ignores files that exist. If they name a container, the ordinary rules for an archive hold, also if Capture has never written to it.

## Consequences

- **Such a read has no history beyond the hub's own.** The hub keeps events for a [limited time](../design/platform-facts.md). An event that has expired there cannot be read any more. A resume that finds its place gone gives a gap item.
- **A program that wrongly says "no archive" can miss old events without a word.** A start at the earliest event or at a time then begins with what the hub still holds, and that is no gap.
- **If Capture is switched off and on again, its files can lack the events in between.** A reader that goes from one file to the next may not notice ([#21](https://github.com/pcshrosbree/spruit/issues/21)). That is so for every read of files. A change of this setting is a moment to think of it.
- **Every reader takes a place in a consumer group,** and a share of the egress that all readers of the namespace use. Reads of files need neither.
- **[Invariant 1](../design/invariants.md) changes:** a partition has a Capture location and a format of names only if the program names an archive. [ITEM-19](../../spec/stream-items.md#starts-and-resumes) and the page on the reader say what an only origin means, and the overview's scope names such hubs. Capture stays what Spruit is made for.

**Not settled here: a link that has fallen silent.** A receiver can bring nothing although events arrive ([known behaviour](../design/platform-facts.md#observed-behaviour-not-in-the-documentation)). With an archive, a later event in its files can show that. Without one, only the hub can: by its newest sequence number, if the reader can ask for it, or by what a new receiver brings. Whether the reader does either, and how often, is open ([#40](https://github.com/pcshrosbree/spruit/issues/40)). Until then, once a read is under way, silence alone leaves its partition waiting, and nothing in the stream says that the link has failed. A wait limit works as always, and so does the group's stall policy: a group that waits can be held up by this partition for ever. One that carries on can pass it over, with a gap item, as [MERGE-20](../../spec/merge.md#stall-policy) says. While the group holds no event, it passes nothing over.

**All names are open.**

## Alternatives considered

- **Keep to hubs with Capture.** The scope stays small. But a program with one hub that has no Capture could not use Spruit for its group.
- **Read live if no container is given.** It is shorter to write. But somebody who forgets the container gets a read without its history, and no word about it.
- **Ask Azure whether the hub has Capture.** That needs the right to read the hub's settings, which many services do not have, and it hides a choice that the program should make.
- **Treat such a hub as one with an empty archive.** It looks like the same thing. But an empty archive still takes part: the reader looks into it, and checks whether it can switch to it.
- **Accept files first, and read live.** Then a program that expects history from files would not hear that there are none.

## References

- [Decision 0053](0053-which-source-a-read-uses.md): the choices of source for a hub with an archive.
- [Decision 0059](0059-a-hubs-settings-are-plain-data.md): what a hub's settings hold.
