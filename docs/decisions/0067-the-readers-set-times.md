# 0067. The reader's set times

> *Many rules of the reader need a time: how long to wait for an answer, or how long a source may be silent. This record groups them. There are four times, and they are settings of a hub, with defaults. The default values are not settled here, since nothing has been measured that they could rest on.*

- **Status:** Superseded in part by [0186](0186-the-look-into-the-files-at-a-lost-place.md), [0187](0187-before-a-switch-after-a-stall-calls-events-lost.md) and [0192](0192-the-reader-asks-the-hub-if-a-check-brings-nothing.md)
- **Date:** 2026-12-24
- **Deciders:** Peter Shrosbree
- **Issue:** [#28](https://github.com/pcshrosbree/spruit/issues/28), its question on the quiet live link, and the times that other records left open

## Context

The reader never decides from silence alone that an event is missing. But it has to decide when silence is a reason to look elsewhere, and when to stop waiting for an answer. Decisions [0019](0019-event-fidelity-across-capture-and-the-hub.md), [0053](0053-which-source-a-read-uses.md), [0054](0054-a-chosen-switch-needs-the-position-in-both-sources.md), [0055](0055-where-a-read-can-start.md), [0057](0057-where-a-live-read-goes-on-after-it-has-lost-its-place.md) and [0062](0062-another-event-under-the-same-number.md) each need such a time. Taken one by one, that would be about eight settings, and nobody could say how they belong together.

## Decision

1. **There are four times.** The rules of [the specification](../../spec/stream-items.md) say when each one counts and what follows when it ends. This table only says which rule uses which:

   | Time | The rules that use it |
   | --- | --- |
   | **Answer time** | In ITEM-18: a check by choice; the waits for the hub under "A lost place", also on a resume; the check of the other origin under "A mismatch". In ITEM-19: the search for an offset in the hub, and a start that needs the hub's answer |
   | **Silence of the live link** | ITEM-12 and ITEM-18: a live link that brings nothing |
   | **Silence of the files** | ITEM-12 and ITEM-18: Capture that has stalled. And decision 0053, point 12: the warning of a read of files only that knows of no later event |
   | **Check interval** | ITEM-18: the next check by choice |

2. **How they run:**
   - *The answer time* covers a check or a search as a whole. It runs from the first request, or from the moment when the reader begins to open the receiver. Further requests do not start it again. The rule in question says what counts as an answer.
   - *The silence of the live link* counts while the reader reads live in the ordinary way. It stops while the reader looks for its place, and the answer time then runs alone. If the look at the files shows nothing, the silence begins anew. **The page on the reader changes in two places.** Until now it said that the reader looks again after the next Capture window, which it may not know. And it said that the reader opens a new receiver if only the hub's newest number shows a later event. No rule said what follows then, so that is open now (below).
   - *The silence of the files* counts as long as the rule's conditions hold, and begins anew when they hold again.
   - *The check interval* is counted once, from the end of a check. It does not repeat. When it has passed, it stays passed until another such check ends.
3. **They are settings of a hub,** plain data like the others ([decision 0059](0059-a-hubs-settings-are-plain-data.md)), and count for each of its partitions separately. Each has a default, so a program need not set any. It can read the value that holds, a default too.
4. **Both languages accept the same range with the same precision.** Spruit refuses any other value when the program sets it. No accepted value means "at once" or "never".
5. **They are measured on a clock that only runs forward,** and not by the time of day. A test can run them on a clock of its own. An answer or an event that has arrived by the end of a time counts before the reader acts on that end.
6. **A silence counts only while the source could deliver:** the reader waits for it and has room. The wait for the next file includes the time between two listings. While a full buffer holds the source back, the count pauses, and then goes on from where it was. A program that gives up its own wait ([decision 0056](0056-a-wait-limit-and-how-far-behind-a-read-is.md)) changes nothing.
7. **The times can change what a program gets.** They decide when it hears of a stall, and which source an event comes from. If an answer comes too late, the reader can go on in the other source with a gap item, although the events were still there. The end of a time never saves the reader a gap item that ITEM-18 asks for. But the times are no protection from a hole in the files that the reader cannot see ([#21](https://github.com/pcshrosbree/spruit/issues/21)).
8. **These are not among them:**
   - the lag that a program accepts, the limit of live first and its margin: they compare the times of events (decision 0053);
   - how long a group waits before it carries on, which is a setting of the group ([decision 0033](0033-a-group-that-carries-on.md));
   - the program's own wait limit (decision 0056);
   - the time that a run has to stop ([decision 0058](0058-a-run-and-how-it-saves-stops-and-fails.md));
   - how long the reader waits before it repeats a failed request or connects again ([#106](https://github.com/pcshrosbree/spruit/issues/106)).

## Consequences

- **A shorter silence finds a stall sooner, and makes the reader look more often** into the storage account when the live link is quiet.
- **If the silence of the files is too short, healthy Capture looks stalled** while the hub is ahead. A reader that may go live then tries to, although the program wanted to stay with the files. A read of files only reports a stall, and goes on waiting. The value has to leave room for Capture's window, and for the time to write, find and read the file. Spruit cannot check that, since it may not know the window ([the reader](../design/reader.md#attaching)). The documentation says it.
- **One answer time serves for both sources.** If that proves wrong, a second one can be added later without breaking a program.
- **A test needs no way round the settings.** It reads the value and moves its clock past it.

**Not settled here:**

- **The default values, the range and the precision.** Receivers were seen to fall silent for 10 to 15 minutes ([platform facts](../design/platform-facts.md#observed-behaviour-not-in-the-documentation)), and Capture's window can be set from 60 to 900 seconds. That does not say how soon a healthy source answers. The values come with the reader, and with measurements.
- **The switch to live after Capture has stalled, if the hub does not answer.** ITEM-18 leaves the check pending, and no time ends it. That belongs to [#40](https://github.com/pcshrosbree/spruit/issues/40), with three more questions:
  - How often the reader asks the hub for its newest event, how long such a question may stay without an answer, and when it asks again. It goes on reading files meanwhile.
  - Whether the hub's newest number alone is a reason to open a new receiver, when the live link is silent and the files show nothing later.
  - What the reader does when its place is lost or not yet found, the hub does not answer in time, and the files have not come that far. The end of the answer time alone proves no loss. Open is whether the reader waits again when a later file appears.
- **A start that needs the hub's answer and gets none in time,** where ITEM-19 and [decision 0066](0066-a-checkpoint-can-hold-a-start.md) do not say it already. For the newest event, the files cannot take the hub's place ([#28](https://github.com/pcshrosbree/spruit/issues/28)).
- **A silent link on a hub without an archive** ([decision 0063](0063-a-hub-without-capture.md)): whether the reader looks for a stall at all, and when.
- **The return threshold and its margin** (#28), and the limit for the list of files in a read that ends ([decision 0064](0064-a-read-can-end-when-it-has-caught-up.md)): a list of many pages needs another measure than one answer.
- **All names.**

## Alternatives considered

- **A setting for each rule.** It would be the most exact. But the waits for an answer belong together: whoever is patient with the hub at a check is so at a start too.
- **One time for everything.** Waiting for an answer and waiting for a Capture window serve different purposes. One value for both is wrong for one of them.
- **No settings, only fixed values.** It is simpler, and nobody can set a wrong one. But a hub with a window of 60 seconds and one with 900 need different ones, and there is no measurement yet that would justify a fixed value.
- **Work out the silence of the files from Capture's window.** That would be the best default. But the reader does not know the window: how it could learn it is open.
