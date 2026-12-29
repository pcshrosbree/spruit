# 0136. Only the same event is left out as a repeat

> *A reader that checks numbered events left out every event whose number it knew. So a false event, or one from a copied process, could make a real one vanish. From now on, Spruit leaves an event out only if it has delivered the very same one. If another event comes with a known number, it is delivered, and as a rule the program hears of it. Nothing of this is built.*

- **Status:** Accepted
- **Date:** 2026-12-29
- **Deciders:** Peter Shrosbree
- **Adds to:** [0125](0125-spruit-can-send-events-and-number-them.md) (points 14, 16 and 17, and "What is not promised")
- **Supersedes in part:** 0125 (point 15, what is delivered and what is left out; point 16, for the new finding alone, that a finding is reported once, that it comes again after a restart, and that the lowest number of a run comes first, and for all, which late events and copies are delivered; point 18, that the program gets the same events and findings again after a restart, as point 7 below says; and in "What is not promised", what it says of repeats, of copies of a running process, and of a late second copy after *missing*)
- **Issue:** none

The words *run*, *number*, *hole* and *finding* mean what they mean in 0125.

## Context

**By 0125, a repeat is any event whose number has already arrived in its run, as far as the reader still keeps track of it.** The reader leaves it out and counts it. That is right as long as one number belongs to one event. Two cases break it:

- **A false event.** Whoever may send to the hub, and knows a run's name, can send an event with the next number. The names stand in the events, so everybody who can read the partition or its files knows them. *For example,* the reader has had events up to 100. A false 101 comes and is delivered. Then the honest 101 comes, and the reader leaves it out. Only a count shows it.
- **A copied process,** for example from a restored snapshot. Both copies go on in one run with the same numbers. The reader leaves out one of two real events.

Without the check, neither could take an event away. So the check itself did harm here.

**An honest second try is the same event.** The writer sends a batch again as it was (0125, point 10). So the reader can tell the two cases from a repeat, if it knows what it has delivered.

**The two copies can come from two places,** one from a Capture file and the other from the hub. The [common view](../../spec/event-model.md#fields) of an event is the same from both ([invariant 8](../design/invariants.md)), with one known exception: a whole number from 2^63 on, in a property or an annotation that the sender added, is a negative number in the file, and is dropped when it is read live ([EVENT-13](../../spec/event-model.md#what-cannot-be-kept)).

## Decision

1. **Two events are the same** if they have the same run and number, and are equal in the common view as [EVENT-16](../../spec/event-model.md#when-two-events-are-the-same) compares it, without the sequence number, the enqueued time and the offset that the hub gave them. If a value of an event was dropped, the event isn't comparable: nobody knows whether the two values were equal.
2. **The reader keeps a list of the latest events that it delivered,** for each partition, with the run, the number and a hash of 16 bytes for each. It has room for 16,384 of them, or as many as the program says. When the list is full, the oldest entry goes out. Each event that is delivered goes in, also after the new finding (point 5), if it has passed its check and is comparable. So an event without a number takes no room. The entries of a run that is forgotten stay until they are pushed out.
3. **It must not be feasible to make an event that has the hash of another one.** What this record says of events that are the same rests on that. Two things are needed for it:
   - *The bytes.* The hash is taken over a form in which two different events never have the same bytes: each part stands there with its kind and its length, and the entries of a map in a fixed order. *For example,* a property `ab` with the value `c` must not give the same bytes as `a` with the value `bc`.
   - *The hash.* It is a cryptographic one, or a fast one that is made for use with a secret key. In either case it has a secret key that each reader draws for itself. A CRC won't do.

   Which hash it is can differ between the languages, since the hash never leaves the process.
4. **The list alone decides whether an event is delivered.** The reader asks it for every event that passes its check. What 0125, points 15 to 17, says of runs, numbers and holes stays, and serves the findings on losses. What 0125, point 16, says of late events and their copies gives way to these three cases. The first that fits applies:
   - *This event isn't comparable, or the list has no event with its run and number:* the reader delivers it, without the new finding. If its number isn't new by 0125, point 15 (steps 4 and 5), it is counted as *not compared*. It need not be a repeat: below a hole that was given up, it can be an honest event that arrives for the first time.
   - *The list has the same event:* the reader leaves it out, and counts it as a repeat.
   - *The list has only others with this run and number:* the reader delivers the event, with the new finding (point 5).
5. **There is a fifth finding, *two events with one number*.** It names the run and the number. It comes before the event, like the others: after what the event says of earlier runs, and before what it shows of its own run. The reader can't tell which of the two is honest. It comes with each event that is delivered so. If a third event with this number differs from both, the program gets it again.
6. **All else that an event says still counts,** whether it is delivered or left out: which numbers the hub had confirmed, how earlier runs ended, and that its run is closed. *For example,* the second event with a number can be the honest closing event. If the reader ignored it, nothing would come after it to show a loss. As before, what a run says of earlier ones is taken in once for each run (0125, point 14), also if a second event with number 1 says something else. And the event counts as one of its run when a run has to be forgotten.
7. **The list isn't in the checkpoint.** Whenever a read begins again, it is empty. If the read brings the same events again, the program gets each different one again that it got since the checkpoint. But it can get it more or fewer times than before, since other copies can be left out now.

## What is not promised

These take the place of the sentences in 0125 on repeats and on copies of a running process:

- **An honest repeat can be delivered again** if so many other events were delivered since that its entry has gone out of the list, if the read has begun again since then, or if a value of the event was dropped. So can a copy whose fields are damaged or lost.
- **The new finding isn't sure to come.** It needs an entry to compare with. Whoever means harm can avoid it, for example with a value that Spruit drops, or by waiting until the entry has gone out. The honest event is delivered all the same.
- **After a restart, the finding may not come again,** unlike the others (0125, point 18). *For example,* the checkpoint stands at the first of the two events, and the program stops at the finding for the second one. When it starts again, the list is empty, so the second event is delivered, and only counted. Even if the checkpoint stands before both, the finding isn't sure, since the list can hold other entries this time. A program that needs the finding saves it before it stops.
- **The check finds accidents. It doesn't protect from a sender who means harm.** A false event can still hide the loss of the honest one with its number. By claiming high numbers, it can hide later losses in the runs that it names. And it can bring false alarms.
- **Two events can differ and count as the same** in what the common view doesn't show, such as whether a number was sent with 32 or 64 bits. The program has then had all that the common view shows of the second one. The [native view](../../spec/event-model.md#fields) can show more, so the documentation says it there.
- **Not measured:** whether the hub adds an annotation of its own that differs between two stored copies. If it does, an honest repeat would bring a false finding, and no event would be lost. A run on Azure has to show it before the first release. For some rare kinds of body that other senders can use, the event model promises nothing for the two sources either ([EVENT-6](../../spec/event-model.md#body)). Spruit's writer sends plain bytes.

## Consequences

- **Spruit never takes a real event out of the stream,** unless the program has had the same one. That holds whoever may send to the hub.
- **"If the reader can't tell, it delivers"** is now the rule in the whole check.
- **The whole content of each comparable event that passes its check is read once more,** for the hash. For a live partition we expect that to be little. For old files, it is measured when it is built.
- **Memory:** an entry has 40 bytes (16 for the run, 8 for the number, 16 for the hash), so 16,384 of them take 640 KiB for each partition, and what it takes to find one comes on top. We expect that a second copy mostly comes well before its entry has gone out: the fields alone take some 300 bytes, so a batch of 1 MB has some 3,000 events at most. The number is our choice and not measured.
- **The specification follows:** ENV-5 no longer says that a sender who means harm can make a reader leave out an honest event.

## Not settled here

- **Which hash Rust uses, and how it draws the key.** Its standard library gives a secret key only inside its own hash function, whose result has 8 bytes. A new dependency would be a decision of its own.

## Alternatives considered

- **Leave out every known number, as before.** It is simpler and keeps nothing more, and a real event can vanish.
- **Deliver every repeat, with a mark.** Then each program has to sort out honest repeats itself, which is what the check is for. If it goes by `id`, it drops the honest event, since a false one can have the same `id`.
- **Compare the check values of the two events.** They are there already. But they don't cover the body, and whoever means harm can make a false event with the same one.
- **Keep the list in the checkpoint.** Each checkpoint would grow by up to 640 KiB.
- **A setting between the first two.** Each choice would need the same warning, and no default is good.
