# 0053. Which source a read uses

> *A program chooses how a partition is read. Files first is the default: Capture's files as far as they go, and the live hub only when the program needs events sooner or Capture has stalled. Live first turns that round: the reader tries to go live as early as the hub's own history allows, or a time that the program gives. Files only never opens a receiver on the hub. It is one option with three choices.*

- **Status:** Superseded in part by [0064](0064-a-read-can-end-when-it-has-caught-up.md), [0076](0076-a-resume-when-the-checkpoints-file-cannot-be-read.md), [0077](0077-how-the-reader-asks-the-hub.md), [0097](0097-capture-files-can-hold-two-histories.md) and [0098](0098-when-only-the-offset-differs.md)
- **Date:** 2026-12-24
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** for a files-only read, point 15 of [decision 0019](0019-event-fidelity-across-capture-and-the-hub.md), where it makes the reader go live; points 4 and 8 of [decision 0052](0052-the-consumer-group-of-a-live-read.md); and points 6 and 7 of [decision 0054](0054-a-chosen-switch-needs-the-position-in-both-sources.md). For every read, it adds to point 5 of 0054
- **Issue:** [#112](https://github.com/pcshrosbree/spruit/issues/112), its first case, and [#28](https://github.com/pcshrosbree/spruit/issues/28), the first question

## Context

Today a read has one policy: files first. A program can only say how far behind it accepts to be, the *accepted lag*. Two other wishes have come up:

- **Use the hub as far back as it goes.** The native view of an event exists live only. A program may not want to depend on the files, or to pay for reading them.
- **Never use a receiver.** Analysis jobs, backfills and replays should not need a consumer group or take a reader's place. Today a stalled Capture makes every read that names a hub go live.

**The three are one line,** from never live to live as early as possible. But one number does not carry it. The accepted lag decides whether the reader waits for the next file once the files have run out: a longer one means less live reading. A limit for live first decides how early the reader tries to go live while there still are files: a longer one means more. And neither can say "never open a receiver".

**What is known about the hub's history:** in one run, a receiver opened at a position that the hub no longer held began at the oldest event that it did hold ([spike C](../../spikes/results/spike-c.md#a-start-at-a-position-the-hub-no-longer-keeps)). In the runs so far, the hub kept some events for longer than its retention setting says, and removed them in steps ([known limitations](../design/known-limitations.md#retention-is-not-an-exact-age)).

## Decision

### The option

1. **A hub's settings have one option for the source, with three choices.** The sketch calls it `ReadFrom` in .NET and `read_from` in Rust:

   | Choice | What the reader does |
   | --- | --- |
   | Files first, with an accepted lag | As today. This is the default |
   | Live first, with or without a limit T | Goes live as early as the hub allows |
   | Files only | Never opens a receiver |

   It replaces the option for the accepted lag. That becomes a part of the first choice.
2. **The accepted lag and the limit are measured against the partition's newest event,** and not against the clock. How far behind the reader is, is the enqueued time of the newest event in the hub, if the reader can learn it, less that of the last event delivered. On a quiet partition the newest event can be days old. (The gauge `spruit.lag.time` is something else: it measures against the clock.)

### Live first

3. **The reader tries to go live early.** The reason for the switch, `live-available`, holds when there is no limit T, when the reader is no more than T behind, or when the files have run out.
4. **This is a switch by choice,** with all the rules of [decision 0054](0054-a-chosen-switch-needs-the-position-in-both-sources.md). The check at the switch decides, and nothing else: neither the retention setting nor an earlier answer of the hub. If the check does not pass, the reader goes on with the files, and checks again as point 5 there says. A Capture that has stalled still forces the switch, as decision 0019 says.
5. **It goes back to the files** when a forced switch takes it there, as with files first. For being far behind, it goes back only if there is a limit T, and it is behind by more than T and a margin that [#28](https://github.com/pcshrosbree/spruit/issues/28) settles. A program cannot set that threshold apart from T.
6. **After it has gone from live to the files, it delivers an event from them** before it checks for a switch by choice again. That holds for every read, and also before the first event of a resumed run. Otherwise the reader could go back and forth at the same event.
7. **Before the first event,** the reader answers two questions, one after the other:
   - *Which event comes first?* The start says that, and not the choice of source ([ITEM-19](../../spec/stream-items.md#starts-and-resumes)). If the reader cannot tell without the hub's answer, how long it waits for that is open for every read but files only ([#28](https://github.com/pcshrosbree/spruit/issues/28)).
   - *Which source does it come from?* If the files hold that event, the reader tries the hub first when there is no limit, when the event is no more than T behind, or when this is a resume and the files hold no later event. It need not know whether the hub holds it. This is a check by choice, with its time limit. If it passes, the reader begins live. If it fails or is abandoned, the reader begins in the files, and the rules for the remembered event and the next check apply. Another event under the same number gives a gap item. What follows then is open in ITEM-18. If only the hub holds it, the reader begins live, whatever the limit.

   On a fresh start, that event stands in for the reference, in the comparison and for what the reader remembers. It is the first event that the stream delivers. On a resume, it is the checkpoint's event. The program has had that, so it is not delivered again.
8. **If the reader cannot learn the time of the hub's newest event,** a limit T counts as not met, and as not exceeded either.

### Files only

9. **The reader never opens a receiver.** Every event comes from a file, and the stream has no mode change. The consumer group has no effect, and Spruit does not check it, with a coordinator either. When all files are read, the reader waits for the next one: the stream does not end.
10. **It may ask the hub for the partition's newest event, unless the program forbids it.** How it asks is not settled here. It never depends on an answer. An event that the hub named is remembered as in decision 0054, point 4, if it belongs to what the program asked for and comes after the reference, if there is one. The reader asks one question at a time, and none while it remembers an event. So one is enough. It goes on reading files while it waits for an answer.
11. **If Capture has stalled, the program gets a gap item.** *Stalled* means that for the configured time the reader has remembered such an event, and no file has brought an event that belongs to the read and comes after the reference, if there is one. The missing events may never reach a file, so [invariant 7](../design/invariants.md) applies. The reason is `archive-stalled`, the lower bound is the reference, if there is one, and the upper bound is unknown. The reader goes on
    waiting. The stall ends when the reader delivers an event, and then a new wait begins. Until then there is no second gap item for that break, even if the files go past the checkpoint of a resume without holding it.
12. **If it remembers no such event, the reader reports only what it knows:** a warning and a count, in the [logs and metrics](../design/telemetry.md), that no file has come for the configured time. That is no gap item, since a quiet partition looks the same.
13. **For starts and resumes, the files are the only source.** This takes the place of decision 0054, points 6 and 7. *Earliest* is the first event in the files, **even if the hub holds older ones,** as it does when Capture was switched on late. *Newest* is the newest end of the files, although the hub may hold later events. If the files have not reached a checkpoint yet, the reader waits for them, which is no gap. If they go
    past it without holding it, that is one, with the reason `archive-position-missing`.
14. **Options that only a live read uses have no effect:** beside the consumer group, these are the native view and those for the live link and the return to the archive.

### Changing the choice

15. **A program changes it by stopping, and resuming from its checkpoint with another choice.** The position stays the same. There is no way to change it during a read in the first version. The rules above allow one to be added, since the reader looks at its choice again whenever it decides about a switch. One case would need a rule of its own: from live to files only, while the files have not
    reached the position.

A read with no hub to name stays open in [#112](https://github.com/pcshrosbree/spruit/issues/112).

## Consequences

- **Live first costs more at the hub.** While it reads live, it holds a receiver in the consumer group and takes its share of the egress that all readers of the namespace use. An exclusive reader in the group can keep it out. Files first takes neither while it reads files. On a hub that keeps many days of events, that is a large difference.
- **Live first is a preference and no promise.** If the hub removes events faster than the reader gets through the files, the reader stays in the files.
- **Live first is no way to better values.** The common view is the same from both sources, with the exceptions that decision 0019 names. Only the native view is richer.
- **Files only can do without the right to receive.** If the program also forbids the question to the hub, it needs access to the storage account only.
- **Files only gets its events later,** by up to a Capture window and the time to write and read the file, and longer when Capture is slow. After a stall it can miss events that the hub still holds. It says so with a gap item only if the hub has told it of a later event.
- **Without the hub's answer, a hole in the files can pass unseen.** The reader warns if the sequence number jumps by more than the threshold of [invariant 6](../design/invariants.md), and that proves nothing ([#21](https://github.com/pcshrosbree/spruit/issues/21)).
- **A gap item for a stall can be a false alarm,** when Capture was only slow. It says that a break cannot be ruled out, and not that there is one.
- **A read of the events alone hears of a stall too,** since its function receives each gap ([decision 0050](0050-an-events-read-beside-the-combined-one.md)).
- **In a group,** each hub's partitions follow their own settings. From the same checkpoints and over the same events, the merged order is the same with every choice, unless the group carries on through a stall. A stalled partition of a files-only read holds the merge up until its files come, or the group carries on.
- **With a coordinator, the broker cannot stop a stale owner of a files-only read,** as with every read of files. Its checkpoints are still refused ([decision 0016](0016-groups-are-the-unit-of-assignment.md)).
- **[Stream items](../../spec/stream-items.md) changes with this record:** ITEM-12 has the new reason `live-available` for a mode change (point 3), ITEM-18 the new reason `archive-stalled` for a gap item (point 11) and the rule of point 6, and ITEM-19 what a start means for a files-only read. The shared cases come with [#19](https://github.com/pcshrosbree/spruit/issues/19).

**What waits for a measurement,** and why the decision does not:

- **Where a receiver begins at a position that the hub no longer holds** was seen once, with one client. It is to be tested with the libraries that Spruit uses ([#12](https://github.com/pcshrosbree/spruit/issues/12)). The rules do not need it: a check that finds no later event is repeated after a set time (decision 0054, point 5).
- **Whether a question to the hub counts against its limit on readers** ([#12](https://github.com/pcshrosbree/spruit/issues/12)). If it does, one that is refused is a missing answer.

## Alternatives considered

- **One time for the whole line.** It was the first idea, and it fails for the reasons given above: a longer time would have to mean both less live reading and more.
- **Three separate options:** a switch for files only, the accepted lag, and the limit for live first. A program could then set two that contradict each other, and Spruit would need a rule for each pair.
- **Only live first and files first.** A program that wants no receiver would still have to have the right to receive, and a consumer group, for a stall that it does not want to follow.
- **End a files-only read with an error when Capture stalls.** A program could not miss it. But a delay would then stop a job, and in a group one partition would stop them all.
- **Tell of a stall only in the logs and metrics.** The stream would go quiet, as on a quiet partition, although the reader knows better.
- **Call the limit "overlap".** The word fits the picture of two histories that overlap. But the specification uses it for the check at a switch ([invariant 4](../design/invariants.md)).
