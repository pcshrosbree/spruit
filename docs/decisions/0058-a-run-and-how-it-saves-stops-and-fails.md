# 0058. A run, and how it saves, stops and fails

> *A run reads for a program and keeps its checkpoints. It is a helper over the ordinary read, and Spruit's reader does not change for it. A failure ends the whole run, and so does a save if the store gives up without knowing that it worked. An assignment that has gone to another owner ends alone. At a stop, a loop that asks for the next item gets a normal end, and the program has a set time to finish its work.*

- **Status:** Superseded in part by [0066](0066-a-checkpoint-can-hold-a-start.md)
- **Date:** 2026-12-24
- **Deciders:** Peter Shrosbree
- **Issue:** none; it relates to [#31](https://github.com/pcshrosbree/spruit/issues/31) and [#27](https://github.com/pcshrosbree/spruit/issues/27)

## Context

[Decision 0008](0008-pull-based-primary-api.md) gives a program a stream of items to loop over. Each batch carries a checkpoint. What to do with it is left to the program: when to save it, what to do if that fails, and how to finish cleanly when the service stops. Most services need the same answers.

A *run* gives them. It opens the read, hands the batches to the program's code, and saves. An *assignment* is one partition, or one partition group, that a run reads. (For now, a group of several partitions is allowed only when the run keeps no progress: point 4.) If several copies of a service share the work, a [coordinator](../design/coordination.md) decides who has which assignment.

These points were open:

- **What a program learns from a save,** above all if the answer from the store was lost.
- **What a failed save does to the rest of the run.**
- **How a stop ends a loop.** Today a cancelled read throws in .NET ([ITEM-21](../../spec/stream-items.md#what-is-not-an-item)). So the code after the loop does not run, and what the program has gathered but not written has to be read again.
- **How the function for gaps stops a read,** which [decision 0050](0050-an-events-read-beside-the-combined-one.md) left open, and whether it can be asynchronous.

All names in this record are placeholders, except those of earlier records.

## Decision

### What a run is

1. **A run is a helper over the pull interface.** It does nothing that a program could not write with the ordinary read and a store, except to share work through a coordinator. The reader and the merge do not change.
2. **It is described by a plan with four required parts:** the source, the first start, the function for gaps, and where progress is kept. Progress is kept in a store, for one process, or shared through a coordinator. Or it is not saved, for tests and tools: each run then begins at the first start, and a save does nothing. A [Capture file in memory](0039-a-capture-file-in-memory-and-no-channels-in-the-api.md) is not a source for a plan, since it has neither a start nor a checkpoint to resume from.
3. **Where progress is kept, the first start counts only if the store has answered that it holds no checkpoint.** If the store does not answer, the run fails before it reads. It never takes that for a first start.
4. **Two plans are refused for now where progress is kept,** because a restart could not go on from what was saved:
   - **A first start at the newest event.** If the run ended before its first save, the next one would start at a later end, and the events in between would be missed without a word. The place of the start has to be saved before the first batch is handed over, and a checkpoint cannot yet say "after this end".
   - **A group of several partitions.** It can release events of one partition before it has released any of another. The checkpoint then has no place for the other one, and where that starts again is open ([#31](https://github.com/pcshrosbree/spruit/issues/31)).
5. **A run takes one of two forms:**
   - **A handler for each batch.** Spruit saves the batch's checkpoint after the handler has finished with it, and before it hands over the next. It saves nothing for a batch whose handler failed.
   - **A loop of the program's own** for each assignment. The program reads and saves. It can read the events alone, with the plan's function for gaps. Or it can read every item: a gap then comes as an item, the function is not called, and the loop decides.
6. **One assignment is handled in order.** Different assignments are handled at the same time.

### What comes of a save

7. **Where progress is kept, a save ends in one of four ways.** Each is about the save as a whole, with all the retries that the store made:

   | Outcome | What is known | What the program gets |
   | --- | --- | --- |
   | Stored | The store has confirmed it | The call returns |
   | Refused | Another owner has the assignment, and none of the attempts was stored | An error of its own type. Only a coordinator can give it |
   | Not known to be stored | The store gave up without confirming it, for any other reason than the one above. An attempt may have been stored, even if the last one was refused because of another owner. The store may also know that none was | Another error of its own type, with the checkpoint. The type says that the program cannot count on either |
   | Cut off | The set time of a stop ran out before there was a result (point 13). It may have been stored | In .NET, a cancellation. In Rust nothing, since the waiting code is dropped |

8. **The run does not repeat a save.** Retries belong in the store, in one place. A program can replace the way in which it retries, and each retry is counted and reported, so that many of them do not pass for a slow service.
9. **A loop saves checkpoints of batches that this assignment gave it,** one save at a time and never an earlier one than it has saved. Anything else is a mistake in the program, and is refused before it reaches the store. Once a save has begun, the assignment follows it to its outcome, even if the program no longer waits for it.
10. **After an outcome that is not known, no further save is made for that assignment in this run.** Each try fails at once with the same error. If the program drops the save itself, as Rust allows, its outcome is not known either. To give up only the wait for it changes nothing.
11. **A write that arrives late never replaces a newer checkpoint,** not even one of a later run. That is a requirement on every store. How a store meets it belongs to [#31](https://github.com/pcshrosbree/spruit/issues/31).

### What ends a run

12. **A failure ends the whole run.** The other assignments are stopped as in point 13, and the call that started the run ends with the first failure. Later ones are reported in the log, each with its assignment, and with the checkpoint if it is about a save. These are failures, even if the program catches the error:
    - a save that is not known to be stored (a save that is cut off is not one of these);
    - an error of the read that the run has received;
    - a gap at which the function says stop;
    - a store that does not answer at the beginning;
    - an error or an exception that leaves the program's own code, except the cancellation that Spruit causes when the set time runs out, and the refusal of point 18. An `OperationCanceledException` from another cause, such as a request that timed out, is a failure, also during a stop.

### How a run stops

13. **A stop has two steps:**
    1. The program asks for it, or a failure causes it. Nothing more is handed over, and a request for the next item gets the normal end of the read. A handler that is busy finishes its batch, and Spruit saves it. A loop that reaches the end can write out what it has and save.
    2. Whatever has not ended within a set time is cancelled: the program's code, and Spruit's own saves too. In .NET, the token that the run gave to the program's code is cancelled, and the run waits for that code to return. In Rust, the futures that are left are dropped.
14. **What has already happened still counts at a stop.** An error that the run has received stays a failure. A function for gaps that is running is finished, and its answer holds. An error that the reader or a merge has not yet given out is lost, as with every cancelled read ([MERGE-17](../../spec/merge.md#items-of-the-merged-stream)).
15. **The assignment says why its read ended,** so that a program does not take a stop for the end of the data. An error of the read never looks like a normal end. A stop also ends a wait that is under way, and Spruit gives no time-out for it ([decision 0056](0056-a-wait-limit-and-how-far-behind-a-read-is.md)). In Rust the program's own `timeout` can still come first. The next request then gets the end.
16. **A program asks for a stop** through the token of the run call in .NET, and through a stop signal that the run takes in Rust. A loop that returns without an error while its assignment is still active asks for a stop too: nobody would read that assignment any more. A plain read has no such steps. There a cancelled token still throws, and in Rust a dropped stream just ends.
17. **What the run call gives:** the first failure, if there was one, also during a stop. Otherwise a cancellation, if the set time for stopping the run ran out. Otherwise it returns normally.

### When an assignment gets another owner

18. **Only that assignment ends.** The two steps of point 13 apply to it alone, and its reason is *ownership lost*. A busy handler finishes its batch, but Spruit does not save it. A save that is under way gets its outcome as in point 7. If that is not known, point 10 applies. Otherwise every later save gets the error for *refused* at once, without a request to the store. Neither that error nor the cancellation at the end of the set time is a failure of the run, even if it leaves the program's code.
19. **The run goes on,** even without any assignment, since it can be given another.
20. **A new owner can cut off the old one's receiver before the coordinator has told the old one.** So if the hub refuses or disconnects a receiver because of another reader, the run first asks the coordinator whether the assignment is still its own. If it is not, points 18 and 19 apply. If it is, or the coordinator does not answer, that is an error of the read.

### The function for gaps

21. **It answers "continue" or "stop".** This holds for every read of the events alone, inside a run or not. It is called where the gap stands in the combined stream. At "stop", the read ends with an error of its own type that carries the gap. There is a ready-made function that always says stop.
22. **It is synchronous, in all languages,** and has to return promptly, because the read waits for it. In Rust, a synchronous function also cannot be cut in half by a dropped wait. A program that has to wait at a gap, for example to write a record of it, reads every item instead.

### In Rust

23. **The program's code is a closure that returns a future,** and it gets the batch or the assignment as its own, not borrowed: `|batch| async move { … }`. Both forms of a run take it so. A run takes no `async` closure through Rust's `AsyncFn` traits, for the reason under Consequences.

## Consequences

- **Delivery is at least once from the last checkpoint that was stored** ([invariant 14](../design/invariants.md)). If the outcome of a save was not known, that can be the one before or the one that it tried to save. So a program must cope with batches that come again.
- **A failure in one partition can end the run for all of them,** such as a lasting storage error or a gap. The host has to start the run again, and to wait a little longer each time. Without a coordinator, a program that wants its partitions to fail apart can start a run for each. With one it cannot count on that, because the coordinator hands the assignments out.
- **A stop at a gap leaves the last checkpoint in front of it.** The next run checks continuity again. It can report the same gap, one with other bounds, or none. So a program that needs a lasting record of each gap writes it when the gap comes.
- **Code after a loop is not a place for what must happen.** An exception that leaves the loop passes it by, and so can the end of the set time.
- **The set time has to be shorter than what the host allows** for its own shutdown, or the host ends the process first. That is as safe as a crash, and no better.
- **Spruit cannot end every program.** In .NET, a handler that ignores its token keeps the run call open. In Rust, neither a stop nor a drop reaches a handler that blocks its thread. A run whose own future is dropped ends without the first step.
- **The Rust closures were tried** in small programs of our own, with Rust 1.100.1 and tokio 1.55.0. A plain closure that returns a future worked inside a spawned task. Two runs that took an `async` closure through `AsyncFn` did not compile there: the compiler could not show that the closure's future is `Send`.
- **Nobody has built a run yet.** The rules here rest on reasoning. The first code needs a test for each outcome of a save and each end of an assignment, and one for a stop during a save.
- **[ITEM-21](../../spec/stream-items.md#what-is-not-an-item) gets a paragraph.** The stream of a partition or a group ends as before. The run turns the cancellation of that stream into a normal end for the program.

**Not settled here:**

- **All names,** the length of the set time, and where it is set.
- **How a checkpoint names a place that no event has reached yet,** and where a partition starts that a group's checkpoint has no place for. Point 4 waits for both.
- **How a store retries by default,** and the form in which a program replaces that. How long the reader itself keeps trying is [#106](https://github.com/pcshrosbree/spruit/issues/106).
- **Whether a run with a coordinator can give up one assignment** after a failure, in place of ending whole.
- **The form of a checkpoint in a store** ([#31](https://github.com/pcshrosbree/spruit/issues/31)).
- **Whether a Rust run gives each assignment a task of its own.** The futures of the program's code would then have to be `Send` and could not borrow from their surroundings.
- **Which errors of the read there are** ([#27](https://github.com/pcshrosbree/spruit/issues/27)), and which of all these are an `Error` in F# ([decision 0049](0049-errors-in-the-fsharp-package.md)).

## Alternatives considered

- **Repeat a failed save in the run, and then end only that assignment.** One partition's trouble would not stop the others, and not every host would need a loop that starts the run again. But saves would then be repeated in two places, with two counts and two delays. A lost answer would come to light later. And the run would need a rule for when it takes up the ended assignment again.
- **Let a loop go on after a save that is not known to be stored,** if it catches the error, and save again at a later batch. One partition's trouble would then stop only what the program lets it stop. A store that comes back would be used without a restart. But the program could keep trying outside the store's own limit and count. And a loop that catches too much could read for hours while the stored checkpoint stands still, and all of that would come again after a crash. Later, this can still be offered as a choice beside the rule taken here. If it were the rule, a stricter one could not take its place without breaking programs that go on.
- **One error for every save that failed.** A refused save is ordinary when work moves to another copy of the service. A program that treats it as a fault would restart at every such move.
- **Tell a failed save from a lost answer.** Often the store cannot know, and the program could not do anything different.
- **A stop that throws,** as a cancelled read does. Every loop with something left to write would need a `try` and a `finally`, and could not easily tell a stop from its own errors there.
- **Cancel the program's code at once.** The work of the current batch would be thrown away at every deployment.
- **An asynchronous function for gaps.** In .NET it would let a program wait there. But the read of every item allows that already. In Rust, a wait that is dropped inside the function could leave it half done, or run it twice for one gap.

## References

- [Coordination and checkpoints](../design/coordination.md): what a checkpoint holds, and what a coordinator does.
- [Decision 0017](0017-checkpoints-per-partition-committed-per-group.md): a group's checkpoints are committed together.
- [Decision 0052](0052-the-consumer-group-of-a-live-read.md): when one reader disconnects another.
