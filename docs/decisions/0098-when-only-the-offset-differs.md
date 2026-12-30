# 0098. When only the offset differs

> *Spruit knows an event again by its sequence number, its offset and its enqueued time. On a hub with a second region, a reader gets other offsets than those in Capture's files, so Spruit could never join the two. From now on, an event that differs in its offset alone counts as probably the same. The read goes on, and a gap item with a reason of its own says that this is unproven. That holds for a read of files only too. If the hub refuses an offset, Spruit looks for the event in the files.*

- **Status:** Superseded in part by [0169](0169-a-probable-match-in-the-hub-names-no-next-event.md)
- **Date:** 2026-12-26
- **Deciders:** Peter Shrosbree
- **Supersedes in part,** wherever they take an event with another offset alone for another event: [0019](0019-event-fidelity-across-capture-and-the-hub.md) (points 13 and 14), [0029](0029-positions-are-opaque-and-both-seam-checks-compare-three-fields.md) (points 3 and 5), [0053](0053-which-source-a-read-uses.md) (point 7), [0054](0054-a-chosen-switch-needs-the-position-in-both-sources.md) (points 1 and 9), [0055](0055-where-a-read-can-start.md) (points 10 and 11), [0057](0057-where-a-live-read-goes-on-after-it-has-lost-its-place.md) (points 2 and 11), [0062](0062-another-event-under-the-same-number.md) (points 1, 8 and 9), [0066](0066-a-checkpoint-can-hold-a-start.md) (point 2), [0076](0076-a-resume-when-the-checkpoints-file-cannot-be-read.md) (points 3 and 11) and [0097](0097-capture-files-can-hold-two-histories.md) (points 2 and 3)
- **Issue:** [#15](https://github.com/pcshrosbree/spruit/issues/15), one part

## Context

At every switch between files and hub, and at every restart from an event, the reader looks for its *reference*: the last event that it delivered, or the checkpoint's event. It compares three fields. Decision 0029 says that this is looked at again if one of them ever differs with nothing wrong.

In [one run](../../spikes/results/geo-replication-run.md), that happened when a hub got a second region:

| Regions | An event in the files compared with the same one from the hub | Different number or time | Different offset |
| --- | --- | --- | --- |
| One | 18,400 times | 0 | 0 |
| Two | 1,123,570 times | 0 | 1,123,570 |

Microsoft's pages don't say how to match the two, or that a number and a time name one event only. So these two are a good sign, and no proof.

*For example,* a program reads live from such a hub, and saves its place at event 500, with the offset `2:-1:500`. Later it reads the files only, from that checkpoint. The file has an event 500 of the same millisecond, with the offset `4071000`. Until now, that was another event, and the read ended with an error.

## Decision

1. **If the numbers are the same, there are three outcomes:**

   | Time, in whole milliseconds | Offset, as text | The event is |
   | --- | --- | --- |
   | The same | The same | the reference: an *exact* match |
   | The same | Different | probably the reference: a *probable* match |
   | Different | The same or different | another event (0062), as before |

   The reader reads nothing out of an offset. If a field can't be used, the rules stay as they are.
2. **A probable match counts wherever a rule asks for the reference.** All other conditions of that rule stay. For example, a switch back to the files *by choice* still needs a later event there. A reader that has lost its place in the hub needs only the match. After the match, the reader does what it does after an exact one: it goes on behind the event, or, on a resume *at* an event, delivers it once.
3. **When the reader goes on by a probable match, the stream has a gap item with the reason `position-unproven`.** Nothing is known to be missing. The item says that Spruit can't prove that the two events are the same.
   - *Bounds:* *last known* is the reference, or `null` on a resume at an event. *Next found* is the next event that the reader has in hand to deliver, or `null`. They limit nothing.
   - *Place:* after a mode change, if there is one, and before any other gap item for the same place. If no event is in hand, it comes at once.
   - *How often:* once for each match by which the reader goes on. A check that leads to nothing, such as one for a switch that doesn't take place, brings none.
   - It covers no other break, and none covers it.
4. **This is for two events from different sources, or if the reader can't tell.** A checkpoint doesn't say where its event came from. So it holds at every resume from an event, in a read of files only too. Two cases belong to a record of their own, on a partition whose history may have changed: a live reader that compares the hub with itself; and everything from a switch to the files that a broken or silent link has forced until the hub gives events again.
5. **A probable match also ends a disagreement** of that source (0062).
6. **Without a reference, nothing is joined.** If both sources offer an event with the same number and time, as the first one of a fresh start or as the next one after a lost place, it is one event, whatever its offsets are, and is delivered once. The stream has no `position-unproven` for that, also if the reader looks in the hub first. A gap item for the lost place comes as before.
7. **In the files, the search of decision 0097 stays as it is, but for one thing.** Its first look still needs an exact match, and otherwise nothing in that file counts yet. In the search after it, a probable match counts as finding the checkpoint's event, as an exact one does. Only the probable one brings the gap item. The test of the ten seconds, which needs an event that has a usable offset, and the order of the faults stay.
8. **If a checkpoint's file can't be read, a probable match in the hub's answer is enough too** (0076, points 3 and 11). The stream has the gap item, and goes on as after an exact answer: a read of files only waits, or ends normally if it has an end, and a live one stays live. With two regions, the offset in the answer over HTTPS was that of the file in only 358 of 1,029 cases, and that of a reader in 0 of 1,474.
9. **If the hub refuses the offset of a start at or after an offset, the reader looks for that offset in the files,** as it does if the hub returns another event (0055). It compares that text exactly. If it is there, that event becomes the reference, and points 1 to 5 hold from there on. If not, the read ends with the error that the offset was not found, which also says that the hub refused it. In the run, the hub refused offsets from before the second region after the first forced promotion, 8 of 8.

10. **The common view leaves the offset out of its promise.** Invariant 8 says that an event has the same common view from both sources. That is not so for the offset, which a program can ask for. After a probable match, the reader compares the rest of the two readings, as decision 0019, point 14, says, and warns if something else differs.

## Consequences

- **With two regions, a read can join files and hub.** The program gets one item each time. With `Gaps.Stop`, the read ends at the first one, with an error that carries it. To go on, a program gives a function that lets this reason pass. `MayHaveMissingEvents` is true for it, since the match can be wrong.
- **With one region, all three fields were the same in every comparison so far.** The rule doesn't ask how many regions there are.
- **The price: a foreign event can pass as the reference** if it has the same number and was enqueued in the same millisecond. Across three forced promotions, 373,329 numbers were used again, and each time with another enqueued time. That is no promise.
- **Both readers of files change,** and with them two shared cases, which expect an error today. New cases show both sides: an event that differs in its offset alone is found, and one with another time still ends the read.
- **[Invariants 4, 5 and 8](../design/invariants.md) change.** Invariant 4 calls its check one of continuity, and no longer a proof in every case.

**Not settled here:**

- **How the reader tells that a refusal is about the offset.** In the run it had the condition `com.microsoft:georeplication:invalid-offset`, which we found on no page. An error that the reader doesn't know stays an ordinary error of the hub.
- **What happens to offsets when a second region is removed.** The run did not test it.

## Alternatives considered

- **Compare the number and the time alone, everywhere.** It rests on what we saw, and would weaken the check on hubs with one region.
- **Keep all three and nothing else.** Then Spruit could never join files and hub on a hub like that of the run.
- **Join without a word.** [Invariant 7](../design/invariants.md) forbids that.
- **Read only the hub, or refuse such hubs.** Older events would then not be read, or none at all.
- **Accept a probable match in the first look of the search too.** It could pass by an exact match in an earlier file.

## References

- [ITEM-18 and ITEM-19](../../spec/stream-items.md#gap-items): the rules in full.
