# 0105. What Spruit promises about delivery

> *Spruit can promise to start again from the last stored checkpoint, and to report a break in continuity that it notices. It can't promise to notice every loss. Three invariants sounded as if it did, and get new words. A list below them says what Spruit takes for granted about Event Hubs and Capture, and what follows if that is wrong. No behaviour changes.*

- **Status:** Accepted
- **Date:** 2026-12-26
- **Deciders:** Peter Shrosbree
- **Adds to:** [0017](0017-checkpoints-per-partition-committed-per-group.md) and [0058](0058-a-run-and-how-it-saves-stops-and-fails.md) (that delivery is at least once from the last checkpoint), [0071](0071-a-step-between-two-files-is-a-possible-gap.md) (point 7, on invariant 7) and [0097](0097-capture-files-can-hold-two-histories.md)
- **Issue:** none

Most of the reader isn't built yet, so "Spruit does" means the design.

## Context

What Spruit promises about delivery was spread over the [invariants](../design/invariants.md), the design pages and more than ten decisions. Two things were wrong with that.

**The invariants said more than the design keeps.** Invariant 7 said "Gaps are never silent". But a jump in the numbers inside a file gives no item, by decision 0071. What is missing before the first event can't show. And decision 0097 names cases in which a new history of a partition goes unnoticed.

**No single list said which part rests on what we saw.** Some decisions name such a point, such as 0057, 0076 and 0098. For the hub, Microsoft documents [at-least-once delivery](https://learn.microsoft.com/azure/event-hubs/event-processor-balance-partition-load#checkpoint) and [order within a partition](https://learn.microsoft.com/azure/reliability/reliability-event-hubs). For Capture, we found no such promise.

*For example,* a program reads a partition's files, and somebody has deleted one with events from the middle. The next file with events begins with a number that is more than one higher than the last one before it, so the program gets a gap item. If the last file was deleted instead, and nothing tells Spruit of a later event, the read looks complete.

## Decision

### The promise

1. **Limits:** the promise is for each partition by itself, and for one unbroken history of it. A forced promotion that loses events ends it, and so does making the hub again under the same name.
2. **At least once:** after a restart, Spruit goes on from the last checkpoint that was stored. Events since then can come again.
3. **Order:** within one read of a partition, the sequence numbers only rise, so no number comes twice.
4. **Breaks:** if Spruit's checks can't establish that the stream is unbroken where it goes on, it says so once, with a gap item, or it ends the read with an error.
5. **What it can't notice:** events missing before the place where a first read starts, or behind the last file if the hub hasn't named a later one. A jump in the numbers inside a file or the live stream says nothing by itself. A new history can also go unnoticed.
6. **What it doesn't deliver:** events that it can't find where it reads. A read of files only doesn't take events from the hub, a file that appears too late is left out, and if the hub stays silent too long, Spruit can skip events that the hub still has.
7. **Your part, saving:** let a checkpoint be saved only when the work for every event up to it is safe. Otherwise a restart can pass over events without a report.
8. **Your part, repeats and gaps:** make your work safe to repeat. Don't recognise a repeat by the number alone: a sender can store an event twice, under two numbers. Deal with a gap before you save a later checkpoint.

Points 2 and 3 are Spruit's own doing. What a live read does when a partition's history changes is for a later decision. It can change points 1 and 3, and with them invariants 3 and 14.

### The invariants

9. **The last sentence of invariant 4 becomes:** "If the first event returned has a later sequence number, the reader has not found its place in the hub. Usually the event has aged out, but the answer does not prove that." It said that the position "has aged out of the hub".
10. **The first two sentences of invariant 7 become:** "**No break that the reader notices is silent.** If its checks cannot establish continuity where the stream goes on, the consumer receives a gap item, unless an earlier one covers the break, or the stream ends with an error. ITEM-18, ITEM-19 and ITEM-22 have the exact rules. The checks hold within one history of the partition. They cannot show what is missing before the start of a first read, what a jump inside a blob or a live read means, or every new history." The rest of it stays.
11. **Invariant 14 becomes:** "**Delivery guarantee.** At least once from the last stored checkpoint, within one history of the partition and with the limits of invariant 7: a restart goes on from that checkpoint, and events delivered since may be delivered again. Within one read of a partition, sequence numbers only rise, so none is delivered twice. The consumer has to help: a checkpoint may be saved only when the work for every event up to it is safe." It said "within one run". But a run of decision 0058 can lose a partition to another instance and get it back, and then starts again from the checkpoint. For the same reason, invariant 3 now says: "Within one read of a partition, the numbers still only rise: the read ends where they do not." It said "A run still delivers rising numbers only".

### What Spruit takes for granted

12. **The list stands below the invariants,** as [What the invariants take for granted](../design/invariants.md#what-the-invariants-take-for-granted). It has each assumption, what follows if it fails, and where we saw it. The user's page on delivery is to link to it. A run on Azure that contradicts one of them changes the list.

### At most once by accident

13. **The documentation of both ways to handle batches says when a checkpoint is saved.** With a handler, Spruit saves after the handler has finished without an error. If the handler has only passed the work on, and nothing keeps that work safe, the checkpoint is ahead of it. A loop of the program's own can save too early too. If such a checkpoint is stored, a crash can lose events without a report. The [API page](../design/api.md#what-a-run-promises) says so now. The comments on the calls say it when the calls are built.

## Consequences

- **The words are weaker than before, and true.** Pages that repeated the old ones change with this record.
- **A program can't take a read without gap items for a complete one.** It has to know from elsewhere that all files are there.
- **There is one more list to keep true.**
- **The specification changes only in words.** ITEM-15 said "whenever it cannot rule out". No shared case changes.

**Not settled here:**

- **What a live read does when a partition's history changes** ([#15](https://github.com/pcshrosbree/spruit/issues/15)).

## Alternatives considered

- **Promise only which checks Spruit makes,** and not what a passed check means. Then users don't learn whether they can rely on a join that Spruit found sound.
- **Keep the title "Gaps are never silent",** with the limits after it. The title is easy to remember, but says more than is true.
- **Put the list of assumptions on the user's page alone.** Whoever changes the design could overlook it.
- **Let a handler return an explicit "done"** before Spruit saves. It is one more step in every program, which can still say it too early.
