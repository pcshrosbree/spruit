# 0196. How the check gets its events, and what a program can save

> *The check for missing and repeated events takes the whole event from Spruit's Event Hubs package. Where it leaves an event out, or has a finding, it cuts the reader's batch into shorter ordinary ones. Only an event that the program gets moves the place that it can save. Nothing of this is built yet.*

- **Status:** Accepted
- **Date:** 2027-01-01
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0125](0125-spruit-can-send-events-and-number-them.md), point 20: that the package with the check depends on "Envelopes, and the core package" alone
- **Adds to:** [0173](0173-how-a-program-uses-the-check-and-how-it-compares-events.md), which left batches and the saved place open, and [0060](0060-the-testing-packages-and-their-reach.md), with a hidden part that isn't for testing
- **Issue:** none

## Context

By record 0173, the check is a package of its own, `Spruit.EventCheck` and `spruit-event-check`. It wraps a read of every item, and gives each finding before the event that brought it. It leaves an event out if it can compare it, and the very same one is still on this read's list of delivered events. Three things were open.

**How it gets at the parts of an event.** It compares everything that Spruit's reader keeps of what a sender put into an event: the body, the properties, the annotations, the fields and the key. The type that has them is `EventHubsEvent`, in the Event Hubs package. Spruit's core knows only an event's position, its time and its body ([0045](0045-the-event-model.md), point 10).

**What a batch looks like** if an event in the middle of it is left out, or a finding stands before one.

**Whether the saved place moves past an event that was left out.**

## Decision

1. **The check's package uses the Event Hubs package,** beside Envelopes and the core. It reads the parts of an event from the public members of `EventHubsEvent`, which has them all in both languages. So it needs no new public type, and no hidden part for them. It doesn't talk to the hub. If Spruit gets a second source one day, how the check takes its events is designed together with the interface of record [0007](0007-connector-interface-stays-internal.md).
2. **The check cuts a batch into shorter ones.** Each is an ordinary batch with consecutive events of the reader's batch, and with its own checkpoint. *For example,* the reader gives a batch with the events 1, 2, a second copy of 2, 3 and 5 of one run, and event 5 says that the hub had confirmed number 4. The program gets a batch with 1 and 2, a batch with 3, the finding that 4 is missing, and a batch with 5. That is in order, since where a batch ends is no part of the promised output ([ITEM-3](../../spec/stream-items.md#event-batches)).

   Only the package that defines the batch can make one. So it gets **one hidden function** for the check. The check names a batch, and from which event to which. The function gives these consecutive events as a batch whose checkpoint stands at the last of them. That package works out the checkpoint itself, so the check can't give a wrong one. The function stands in a checked list, as point 9 of 0060 has it for the testing packages. The check's package asks for exactly its own version of the package with the function.
3. **Only an event that the program gets moves the place that it can save.** An event that is left out gives neither a batch nor a checkpoint. With the next event that is delivered, the place lies behind the left-out one too. This is what 0125, point 18, says.

## Consequences

- **The code with which a program handles a batch stays as it is.**
- **Whoever uses neither the check nor Envelopes gets nothing new.** Whoever uses the check has the Event Hubs package in any case, since the events come from it.
- **A program has to update the two packages together,** the check's and the one that defines the batch.
- **A program that saves after each batch can save more often,** since the check cuts some batches. Normally that is rare. But whoever may send to the hub can bring such a program to one save for each event. The documentation will say so. A program can save less often.
- **After a restart, a program can get a repeat.** *For example,* it gets event 5 and saves. Then a second copy comes and is left out. If the program restarts before the next event, the read brings that copy again. The new check begins with an empty list, so it delivers it. Programs have to cope with repeats at a restart in any case ([invariant 14](../design/invariants.md)).
- **After a restart, a finding can be gone.** If a program saves the batch before a finding and stops before it has dealt with that, the new check only says *not checked* for those numbers. So a program deals with a finding before it saves what comes behind it, and a restart in between can still lose one. That holds until the checkpoint has the check's memory too ([0125](0125-spruit-can-send-events-and-number-them.md), point 18), which comes later. From then on, such a finding comes again if the read brings the same events.
- **Very rarely, a restart can report a gap where nothing is missing.** For that, a partition has to get nothing but repeats for longer than the hub keeps events, and the event of the checkpoint has to be in no file either. That can happen on a quiet partition without the check too ([0066](0066-a-checkpoint-can-hold-a-start.md)).
- **The check knows the type `EventHubsEvent`, though it stands above the core.** Until now, only the testing packages were to do that.

**Not settled here:**

- **A read of several partitions as one stream.** Each partition needs a check of its own. Until that is designed, asking for the check on such a read fails before the first event.
- **The function for findings** (0125, point 16) and its names.
- **The exact rules for the batches.** They go into [the page on the check](../../spec/check.md), with the code.

## Alternatives considered

- **A small package between the two,** so that the check knows nothing of Event Hubs. It is one more package in each language to look after and to find, for a second source that doesn't exist.
- **The core describes what an event consists of.** The other parts differ between brokers. In Kafka, for example, a header's value has no type, and a name can come twice. A common form would lose something of one or the other, and it would be designed from one source alone.
- **A public method that cuts a batch.** Nobody has asked for it, and we would have to keep it. It can come later without breaking a program.
- **A batch type of the check's own.** No hidden function is needed. But a program that turns the check on would have to change the code that handles a batch.
- **An item of its own that only says "you can save here".** It would avoid the repeat after a restart, and the needless gap. But every program would have one more kind of item to handle. And a program that saves at such an item while it is still at work on the first copy can lose that event if it stops.
