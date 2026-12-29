# 0138. When a shared connection to a hub closes

> *Several live reads can share one connection to Event Hubs. A read keeps the connection for as long as it needs the hub, also while it waits between two tries. When the last read lets go, Spruit begins to close it at once. Reads find a connection to share through one table for the whole process.*

- **Status:** Superseded in part by [0137](0137-when-memory-runs-out-or-spruit-makes-a-mistake.md)
- **Date:** 2026-12-29
- **Deciders:** Peter Shrosbree
- **Adds to:**
  - [0101](0101-how-spruit-connects.md) (point 16): how hubs find a connection to share, and what "the same object" means in each language;
  - [0110](0110-when-a-live-reads-connection-to-the-hub-breaks.md) (points 5, 6, 15 and 19): when a connection that still works closes, what holds for an opening that is under way when its connection becomes old, what Spruit tells the hub of a receiver that is given up, and in Rust, who measures the two minutes without a byte, and from which byte;
  - [0132](0132-when-a-fault-stops-the-fetch-of-a-token.md) (point 3): what a runtime that ends in Rust means for a connection to the hub
- **Supersedes in part:**
  - 0110 (point 6), that Spruit closes an old connection when the last receiver on it has gone: now a read that waits can hold it too (point 2);
  - 0101 (point 16), in Rust: hubs with the same credential object share a connection only for reads in the same runtime (point 4)
- **Issue:** none

## Context

**Hubs of one namespace share a connection** if they were given the same object as their first credential, and connect in the same way (0101, point 16). The records don't say how two hubs find the same connection, or when one that still works closes.

*For example,* a program reads one partition. The hub is busy and refuses the receiver, but the connection works. The strategy waits, by default for up to 30 seconds, and then Spruit tries again. If Spruit had closed the connection meanwhile, that try would have to look up the name, connect, set up the encryption and send the token anew, just when the hub is busy.

**The hub closes a connection too:** by [Microsoft's page on AMQP errors](https://learn.microsoft.com/azure/event-hubs/event-hubs-amqp-troubleshoot), if all its links are closed and no new one has come for five minutes. We haven't measured that.

## Decision

1. **A read holds its connection for as long as it needs the hub.** It holds it from its first try on that connection, also while the connection is still being made, and while the read waits between two tries. A read that asks the hub something over AMQP (0077) holds it for that time too. It lets go when
   - it ends or gives up;
   - it goes on in the files, or a check of the hub is over and it stays in the files;
   - or it knows that the connection is old (0110, point 6), and it has no receiver, no opening and no question left there. A read that waits learns that at its next try at the latest.

   *In Rust,* a connection lives in the runtime in which it was begun, *the connection's runtime*. If that ends, the connection ends with it, without a goodbye. For each read that still holds it, the connection has broken, wherever that read began or runs now, and 0110 holds. By point 4, only a read that the program has moved can run in another runtime than its connection.

   *If the connection's runtime stands still without ending,* the two minutes without a byte (0110, point 5) count all the same. Whenever a read waits for anything from the connection, also for its next event, it measures them itself, in the runtime in which it runs, from the last byte that the connection has noted. So a runtime that takes in nothing for that long counts as a break too, also if it was only slow. The read then takes what the connection had already handed to it, lets go and opens on another connection, and the old one is old for all. None of that needs the connection's runtime. Only what goes through that runtime waits until it runs again or ends: the closing of the old connection, and what Spruit tells the hub (point 3). Until the hub hears of it, or gives the old receiver up by itself, it can go on counting that receiver.

   When the last read lets go, Spruit closes the connection at once, or stops making it. There is no timer. In Rust, the closing has to wait if the connection's runtime stands still. A read that needs the hub from then on joins the connection that has taken its place in the table (point 4), or begins a new one. Spruit tells the hub that it closes the connection, waits up to five seconds for the answer, and then closes it in any case. No read waits for that.
2. **For an old connection too, the last read that holds it counts,** and not the last receiver. *Old* is one that broke, one on which a link fell silent, or one on which a try to open ran out of time.
   - *A read whose receiver still works* keeps it and the connection, as before, also if it learns that the connection is old.
   - *A read that waits* and doesn't know that the connection has become old holds it until its next try. If the connection is dead, it counts as broken after two minutes without a byte (0110, point 5). Spruit then closes it, also if a read still holds it. In Rust, that can have to wait (point 1).
   - *An opening that is under way* when a link of another read falls silent, or another read's try to open a receiver runs out of time, can still finish there, if Spruit has already asked the hub for that receiver. If it hasn't, it asks on another connection, within the same try and with what is left of its time. The same holds for a question over AMQP. If the connection can't be made or breaks, 0110 and 0077 hold as before.
3. **A read that gives up a receiver tells the hub that the receiver is closed,** as long as the connection hasn't ended. It waits for no answer. That holds after a silent link too, and after a try to open that ran out of time, if Spruit had already asked the hub for the receiver. The connection can stay open for other reads, and otherwise the hub could go on counting the old receiver as one of the five that a consumer group can have on a partition without owner levels.
4. **Hubs find a connection to share through one table for the whole process.** Two hubs find the same one if
   - they were given the same object as their first credential;
   - they are in the same namespace;
   - their connection is made in the same way: over TCP or WebSockets, to the same host and port, and through the same proxy or none (0101, point 16);
   - in Rust, also only for reads that run in the same runtime when they look for a connection. So a runtime that ends or stands still takes no connection from a read in another one, unless the program has moved that read (point 1).

   No read finds a connection there once it is old, or once the last read has let go of it. The table doesn't keep the credential alive.
5. **"The same object" means the object itself, and not an equal one.** In .NET, it is the same reference, and Spruit never calls the program's own `Equals`. In Rust, the credential is given as an `Arc`, and it is the same if the `Arc`s point to the same object, as an `Arc` and its clones do. So Spruit never shares a connection because of what a credential says of itself. An object that is gone is never the same as a later one, also if the later one gets its place in memory.

## Consequences

- **A read that was refused by a busy hub tries again on the same connection,** unless that has become old meanwhile.
- **If a strategy waits for a long time, a connection stays open unused for that long,** unless the hub closes it first, or it breaks. Then Spruit makes a new one, as after every break.
- **Once the last read has let go of a connection, Spruit closes it,** also if that read goes on in the files or elsewhere. That can take a few seconds, and in Rust longer, if the connection's runtime stands still. A connection that closes and the one that takes its place can both be open for that time.
- **If a program closes one of several hubs that share a connection,** the reads of that hub end and let go. The others go on.
- **A program that wants its hubs to share gives them the same credential object,** as before (0059, point 8). A Rust program that reads in several runtimes gets a connection for each of them.
- **What a runtime that ends means for the hub's token,** its first fetch and its renewal, stays open (0132, point 3). The token is one for the whole hub, also if its reads run in several runtimes.
- **The specification follows** in ITEM-25, with the code that opens receivers.

**Not measured:** whether the link on which Spruit sends the token keeps a connection open at the hub, which token counts if two hub objects each hand one over on a shared connection, what the hub does with the last token of a hub object that the program has closed, and how soon the hub frees the place of a silent receiver on a connection that still answers, with point 3 or without it. In [the run with silent receivers](../../spikes/results/hub-made-again-run.md#a-receiver-that-falls-silent), each had a connection of its own, and the whole connection was silent.

## Alternatives considered

- **For point 1: close as soon as no receiver is open and none is being opened.** It is the simplest rule, and nothing stays open unused. But in the example, each try would make the connection anew.
- **For point 1: close after a set time without use.** A quick next try would find the connection. But it takes a timer and a number, and a program that has ended its reads would still hold the connection for that time.
- **For point 2: close an old connection when its last receiver has gone,** as before. It would close sooner if a read that waits hasn't noticed yet. That may free the place of a silent receiver sooner too, if no other receiver is on the connection. But Spruit would have to count the receivers of a connection beside the reads that hold it.
- **For point 2: give up an opening that is under way.** Its receiver could have worked, and the read would lose the time that it had waited.
- **For point 1: close without waiting for the hub's answer.** There would be no number. But the hub may not hear the goodbye, and then sees a connection that broke off.
- **For point 3: say nothing to the hub.** A receiver that fell silent [took up its place for about four minutes](../../spikes/results/hub-made-again-run.md#a-receiver-that-falls-silent) in one run, until the hub gave it up. We don't know how long that takes on a connection that others keep alive.
- **For point 4: let reads in several runtimes share a connection.** It would live in the runtime of the read that began it. If that ended or stood still, reads in the others would lose a connection that they still hold.
- **For point 4: run all connections in a runtime of Spruit's own.** No program's runtime could take one away. But Spruit would start at least one thread of its own, through which all messages of all hubs go, and the program's credential would still need one of the program's runtimes.
- **For point 4: a table for each hub object.** Two hubs with the same credential object couldn't share then, as 0059 promises.
- **For point 5: ask the credential whether it equals another one.** Two objects could then share a connection although the program had made them apart, perhaps with different rights.
