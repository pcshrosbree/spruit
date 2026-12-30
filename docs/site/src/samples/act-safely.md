# Act on events safely

> *Reading an event again is harmless. Paying, sending or counting for it again may not be. This page shows how to guard against repeated actions, and how to say that a result may be incomplete.*

> **Status:** Spruit has no release, and its API can still change. It reads one Capture file today. A program can't use Spruit yet to read a partition, to save checkpoints or to get gap items. This page marks these as *planned*.

This page goes with [From a sample to production](production.md), which has the rest: files, stopping, load, security and operations.

## Replaying history

**Old events can set off real actions.** Capture's files can hold events that are months or years old. A program that sends an email for each event sends it for those too. That happens when it starts at the oldest event, and when it has lost its note of how far it got.

- **Keep two kinds of work apart:** building up what your program knows, and acting on the outside world. The first may run over all of history. The second needs a rule for which events it may act on.
- **Save that rule before the first run,** and don't work it out again at each start. If it asks when the hub took the event in, use the enqueued time. If it asks when an order was placed, use the order's own date, because a sender can send an old order again today.
- **When you rebuild a result from history, do two things:** write it to a place of its own, and turn off payments, emails and other outside actions. One doesn't replace the other. Let the program refuse to start if its settings don't say both.
- **Look at the new result before you use it** in place of the old one.

## What is safe to repeat

An event can reach your code twice: after a restart, from a second copy of a file, or because the sender sent it twice. When Spruit reads a partition (*planned*), it can save how far the program got, as a *checkpoint*. After a restart, events since the last stored checkpoint can come again.

| What the code does | Safe to repeat? |
| --- | --- |
| Keep the highest or the lowest value | Yes, if every value can be compared: check that a number is finite |
| Set a value, such as a sensor's latest reading | Only if an older event can't overwrite a newer one |
| Add a row under the event's own key | Yes, if the database refuses a second row with that key |
| Add to a sum, or count | No |
| Send an email, make a payment, call another service | No, unless the receiver recognises the repeat |

- **For a sum or a count, save the event's key too.** Let the database accept each key only once. Add to the sum only if it has accepted the key, in the same transaction. Save your progress in that transaction as well, if you can. A transaction without the key isn't enough: two copies of the program could each add the same amount.
- **If several copies change the same value, let the database do it in one step:** add to the stored sum, or replace the stored maximum only if the new value is higher. If each copy reads the value, changes it and writes it back, one can undo the other's work.
- **For an outside service, send a key with the request** that is the same each time. Find out whether the service honours it, for how long, and what it answers to a repeat.

## The key that recognises a repeat

- **Use an id from the sender or from the business.** It has to stay the same if the sender sends the event again, and no other event may have it. If each sender counts for itself, add an id of the sender that no other sender has.
- **Give each outside action a key of its own,** such as the payment's id. The order's number isn't enough if an order can have two payments. Every new try of the same action uses the same key.
- **A sequence number isn't such an id.** If a sender tries again after a lost answer, the hub can store the event twice, under two numbers. The same number can also come to stand for another event. We saw that when we forced a second region to take over from the first: some events were lost, and new ones got their numbers ([the results](../../../../spikes/results/geo-replication-run.md), [decision 0062](../../../decisions/0062-another-event-under-the-same-number.md)).
- **If the events have no such id, ask for one.** Until then, your protection against repeats is incomplete. Say so where the result is used.
- **Keep the keys for as long as an event can come again.** For payments and other outside actions, a replay needs the old keys too. A sum that you build again from nothing begins with an empty set of keys. With the old ones, the database would refuse every event.

## When you don't know whether it worked

After a request, there are three cases: you know that it worked, you know that it failed, or you don't know. If the answer was lost, the payment may have been made. It may even have been made if an error came back.

- **Save the request with its key before you send it.** Let the database accept each key only once. Only the copy of your program that has saved it may send it. Then save the answer. If the key is there already, use the saved answer. If there is none, the outcome is *not known*.
- **Keep "not known" apart from "failed"** in your code, in what you store and in your alarms. A time-out is *not known*. So is an error, unless the service says that nothing was done.
- **Then ask the service whether it has carried out the request.** Repeat it only with the same key, and only while the service still recognises that key. If neither is possible, leave it as *not known*, and let somebody look into it. Never send it again under a new key.
- **A save of a checkpoint (*planned*) can end without a clear answer too.** It can be stored, or refused because another copy of the program has taken over. The store can also give up without a confirmation, or the time allowed for a stop can run out first. In those two cases, count neither on the new checkpoint nor on the old one. Leave further tries to Spruit's store, and don't build your own around it. [Decision 0058](../../../decisions/0058-a-run-and-how-it-saves-stops-and-fails.md#what-comes-of-a-save) has the exact cases. A stored checkpoint says how far the program got. It doesn't say that a payment was made only once.

## When it is safe to move on

- **Save a batch's checkpoint (*planned*) only when the work is safe** for every event in that batch and all earlier batches from the same read. The work is done and stored, or everything that is needed to finish it later is stored. Otherwise a restart passes over it.
- **The same holds for the note that a file is finished.** [From a sample to production](production.md#restarts-and-repeated-events) says how to save that note.
- **That matters most if you work on several events at once.** A later one can be ready before an earlier one.

## Is the result complete?

Whoever uses a result needs to know what stands behind it. Give it one of four labels, and pass the label on with the result:

- **Complete:** you have checked that all the input is there, and each event that belongs to the result is in it.
- **Partial:** something is known to be missing, such as the events after a fault in a file, or a rejected event.
- **Provisional:** you have checked that the result is complete for the period it covers so far, and more events can still belong to it.
- **Unverified:** you know of nothing that is missing, but you can't tell whether the input is all there, or whether each event that belongs to the result is in it.

A dashboard can show a partial result with its label. An invoice may have to wait.

- **Write to a temporary place, and publish the result with its label after the check.** Whoever needs a complete result has to wait until the label says so. For a file, write beside the target and rename at the end. In a database, use a transaction or a column that says *ready*. That the read has ended without a fault isn't enough: [a file can be cut off](production.md#faults-and-files) without one, and your program can have put an event aside.
- **Later events don't repair a gap.** When Spruit reads a partition (*planned*) and can't rule out that events are missing, it says so with a [gap item](../../../design/invariants.md). Save a note of it as soon as it comes, even if your program stops there, because it may not come again after a restart. Use that note whenever you label a result. If saving the note takes time, read every kind of item in your own loop, since Spruit's function for gaps must not wait. The result is unverified until you know that nothing it needs is missing, and partial if you know that something is. Using it all the same doesn't change the label.
- **No gap item doesn't mean that all is there.** Spruit can't tell what is missing before the first event that it reads, or after the last file.

## Rejected events

An event that your code can't process has to go somewhere. Stop, or hold back every later event that depends on it. If an order's payment is rejected, for example, its dispatch has to wait. The same holds for the events that are missing after a fault in a file.

- **Before you go on, save the event and the reason in a place that lasts, and report it.** If saving fails, stop. Spruit has no store for such events.
- **Decide beforehand who is told,** and by when somebody has to look.
- **Decide how it is corrected and handled again.** It goes through the same code as every event, and keeps its key.
- **Decide how long it is kept, and who may see it.** It can hold private data, as every event can.

## When another service fails

- **If the action may have been done, don't simply try again.** Follow [the rule for an unknown outcome](#when-you-dont-know-whether-it-worked).
- **Tell a passing fault from a lasting one.** A busy service may answer in a moment. A request that it calls invalid stays invalid, so don't repeat it unchanged. If the event is wrong, it is a [rejected event](#rejected-events). If your program makes bad requests from good events, stop and report that.
- **Try again in one layer only.** If your code makes three calls, and a library tries each of them three times, that makes nine.
- **Limit the total time, not only the number of tries,** and wait longer each time. When the time has run out, stop with a failure.
- **Keep [queues and open requests limited](production.md#stopping-load-and-several-copies) while you wait.** When Spruit reads live (*planned*), a long wait can last until the hub no longer keeps the next events.
