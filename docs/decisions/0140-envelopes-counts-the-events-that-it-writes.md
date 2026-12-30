# 0140. Envelopes counts the events that it writes

> *A program can write numbered events with the package Envelopes alone, and then something has to count them. This record gives the counting to an object in Envelopes, one for each partition. The object calls the program's function that sends, so it learns by itself how each send ended. The package Continuity then only checks. Nothing of this is built.*

- **Status:** Superseded in part by [0147](0147-ending-a-batch-that-is-over-does-nothing.md)
- **Date:** 2026-12-29
- **Deciders:** Peter Shrosbree
- **Adds to:** [0125](0125-spruit-can-send-events-and-number-them.md) (points 7 and 9 to 13): who carries these rules when a program sends by itself
- **Supersedes in part:** 0125 (point 20, three rows of its table; and for this object alone: point 9, that the next batch fills while one is being sent; point 10, that the retries of Microsoft's client are switched off; and point 13, that nothing shows a lost closing event); 0125 (point 17, for every reader: that a run whose successor has named it isn't closed)
- **Issue:** none

The words *run*, *number*, *batch*, *confirmed* and *not known* mean what they mean in 0125.

## Context

**By 0125, Envelopes writes the fields, and Continuity numbers events.** The first release waits for Spruit's own writer in .NET, which does both for a program. But a program may want to send by itself: with Microsoft's client and code that it has already, or in Rust, where it is open what Spruit's writer sends with (0125, point 20). It would then take the number and the confirmed number from a second package, or count by itself.

**Counting is easy to get wrong, and others pay for it.** *For example,* a program takes number 7 for an event, the event doesn't fit into the batch, and the next event gets 8. Once a later event says that the hub has confirmed 8, a reader reports 7 as missing, although nothing was lost. If a number is used twice, readers see two events with one number.

**Two ways were tried on paper first.** If the program gives the numbers itself, each program can make these mistakes. If an object gives them, and the program says afterwards "the hub has confirmed this", two holes are left: a program can add one more event after the send and then confirm it too, and a batch that was never sent would end a run.

## Decision

1. **Envelopes has an object that counts the events of one partition.** In the words of 0125, it is the writer of its runs. A program keeps one for each partition to which it sends, for as long as it runs. The object is made with the partition's id, and gives it back for the send. **The rest of a writer's work is the program's:** to choose the partition and map keys to it (0125, point 8), to fill batches and wait (point 9), to try again (point 10), and to tell its own cancellation from a failure (point 11). Microsoft's client can keep its own retries on, unlike in 0125, point 10, since they send the same batch.
2. **A program begins a batch, adds events, and gives the object a function that sends the batch.** The object calls that function once, if the batch has an event. The call uses the batch's numbers, whatever the function then does. If it ends well, the hub has confirmed the batch. In .NET, that is when its task has completed without an error, and not when it returns the task. In Rust, it is when the function's future has given `Ok`. In every other case after the call, the batch is *not known*, and the run has ended (0125, point 11): an error, an exception or a panic, a cancellation that the function reports, or a batch that is ended while its send is still pending (point 7). A request to cancel decides nothing by itself once the function was called: if the function ends well before the batch is ended, the batch is confirmed. Whichever comes first decides, the end of the send or the end of the batch, and what the send says later doesn't count. If the send is cancelled before the call, nothing has gone out. The batch has then ended without using its numbers. The function can try again with the same batch as often as it likes (0125, point 10).
3. **A number is used when its batch goes out,** as 0125, point 9, says. An event that finds no room, or is refused, uses none. If a batch is never sent, its numbers are given again. After the greatest number (ENV-1), there is no room, and the next batch begins a new run. A closing event then finds no number either. It becomes the first event of a new run and names the full one, as 0125, point 13, has it for a run that ended as *not known*.
4. **The next batch after a run has ended begins a new one,** and its first event says how the earlier ones ended (0125, point 12). The object remembers that until a first event that says it is confirmed. A batch that is never sent changes nothing in it. **A run that was closed is named too.** For the reader, naming a run neither closes it nor opens it again: only a closing event closes it, and then it stays closed for as long as the reader remembers it. So if the hub loses its last events and the closing event with them, the first event of the object's next run shows it to a reader that still holds the closed run: it reports each number that it hasn't had and hasn't reported yet. By 0125, point 13, nothing would. If the hub confirmed that first event and then loses it too, a reader that never sees a copy of any of the lost events hears nothing of the loss, as with every earlier run (0125, "What is not promised"). The price is a finding for a reader that doesn't hold the closed run, for example since it began to read after the run's end. By 0125, point 16, it reports the run's numbers as *not checked*. That is true, and comes once for as long as the reader remembers the run. And the false alarms of *missing* that 0125 names can then come for a closed run too.
5. **One batch at a time.** The next one can't begin before the last has ended, so it can't fill meanwhile, as it does by 0125, point 9. A program collects its events in its own way until then. Spruit's own writer isn't bound by this: how it fills the next batch is for its design.
6. **If the program's function throws while an event is being added, or panics in Rust,** nobody knows whether the event got into the batch. The object doesn't let this batch be sent any more. Nothing has gone out, and its numbers are given again. The program throws the client's batch away too.
7. **The send uses the batch up.** After it, the batch takes no more events and can't be sent again, and nor can a batch that was ended without a send. In Rust, that doesn't compile, and nor does a second open batch. In .NET, the call throws. It also throws if a batch is begun, or the run is to be closed, while a batch is open or being sent. And of two calls on the object at the same moment, one throws, with one exception below. That is certain, since each call takes the object by one atomic step before it changes anything, and gives it back at its end. Two threads that take turns aren't noticed, and do no harm to the numbers. **The exception is a call that ends a batch during its send.** It never throws. If the send is still pending, the batch is then *not known*. In .NET, that happens if a program doesn't wait for the send and leaves the batch's `using` block too early. In Rust, it is so if the send's future is dropped after the function was called; before that, nothing has gone out. A .NET program that only stops waiting, and doesn't end the batch, tells the object nothing: the batch is still being sent, and no other can begin.
8. **A program can end the run with a closing event,** by one more call on the object (0125, point 13). The object makes the event and calls a function that sends it. What points 2 and 4 say holds for it too. Its `source` is that of the last event in the last batch for which the function was called. The check knows a run by its name and not by its `source`. It has no key. It sends nothing if nothing was ever sent, or if the last thing sent was a closing event. Once its function was called, the next batch begins a new run. A cancellation before that changes nothing, also not which run and number come next.
9. **The packages.** In the table of 0125, point 20, these rows change:

   | Package | What it does | Depends on |
   | --- | --- | --- |
   | `Spruit.Envelopes`, `spruit-envelopes` | Writes, reads and checks the fields, and numbers events | Nothing of Spruit's |
   | `Spruit.Continuity`, `spruit-continuity` | Finds repeats and losses | Envelopes, and the core package |
   | `Spruit.EventHubs.Writer`, `spruit-eventhubs-writer` | Sends | Envelopes. The rest of the row stays as it is |

## What is not promised

**A program can still get it wrong,** and the documentation names these mistakes:

- **It sends without naming the partition, or with a key for the hub.** The hub can then spread one run over several partitions, and a reader reports losses that never were. Envelopes can't notice this, since it doesn't see where the program sends. This is the likeliest mistake.
- **Its function returns although the hub hasn't confirmed the batch,** for example since it catches the exception.
- **The function that adds an event answers wrongly.** If it says "no room" and the event is in the batch, the next event gets the same number. If it says "added" and the event isn't there, a number is missing that the hub never had.
- **It changes the batch between two tries,** or sends other events than the object counted.
- **It sends the batch past the object.** The object then gives the same numbers again.
- **It uses one object for two partitions, or a new one for each batch.** A new one knows nothing of the earlier runs, so no event says how they ended.
- **It sends an event with other properties, or another content type, than the object was told.** Readers then can't trust that event.
- **It sends an event past the object that found no room and still has its fields.** Then two events have one number.

As in 0125, copies of a running process share a run, and nobody learns of a run whose process crashed and never sent to that partition again.

## Consequences

- **A program that sends needs one package for numbered events,** and nothing of Spruit's besides.
- **Continuity has one task and not two.** It uses Envelopes, so a program that only checks gets the code that counts too, but none that sends.
- **Several batches under way at once** need another call beside this one, if a later version has them.
- **The specification gets the rules of counting first,** with shared cases that are lists of steps. No code for writing comes before them.

## Not settled here

- **Where Rust takes the run's 128 random bits.** Its standard library has no stable call for them yet. A new dependency would be a decision of its own.
- **The names.** But for *Envelopes*, they are placeholders in 0125 too.

## Alternatives considered

- **A closed run isn't named by the next one.** Then no reader gets a finding about a run that was fine. But if the hub loses the end of a run and its closing event together, as a forced promotion can, nothing ever shows it, although the object knew.
- **The program gives the closing event's `source`.** It could then differ from every other event's, and the call could be refused for it, at the moment when a program stops.
- **The program gives the run, the number and the confirmed number to a plain call.** It is smaller, and allows several batches at once. Each program would count by itself, with the mistakes above.
- **The counting object in Continuity,** as 0125 had it. A program that only sends would need the package of the check, and with it Spruit's core.
- **The program says how each send ended.** It leaves the two holes that "Context" names.
- **Wait for Spruit's writer.** Until then, a program that sends by itself would have to count by itself, and in Rust every program would.
