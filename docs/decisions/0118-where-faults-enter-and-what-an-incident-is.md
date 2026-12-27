# 0118. Where faults enter, and what an incident is

> *A test of a program should be able to say "this storage account is down from 10:00 to 10:20", and everything that depends on the account then fails together. This record says at which places in Spruit's code a fault can enter, and what a layer there may do. It can delay a request, refuse it, cut it off or lose its reply. It can never make up, change or reorder an event. Of the incidents themselves, it settles only the main lines. Nothing of this is built yet, and no public way to plan a fault is added now.*

- **Status:** Accepted
- **Date:** 2026-12-27
- **Deciders:** Peter Shrosbree
- **Adds to:** [0060](0060-the-testing-packages-and-their-reach.md)
- **Issue:** none

## Context

**Faults come together.** If a storage account is down, a program cannot read files, Capture cannot write them, and checkpoints in the same account cannot be saved. A test that makes one single call fail does not show what the program does then.

**There are two uses.** In a *local test*, the reader runs over a simulated service in memory (0060). Later, in a *drill*, a program runs against the real Azure, and some of its requests are made to fail on purpose.

**The places have to be right now,** while the code that sends requests is being written. Otherwise it would have to be rebuilt for faults later. How a test writes an incident down can wait: no code of today depends on it.

## Decision

### Where faults enter

1. **There are four places, all internal.** All requests of their kind go through them, and a test in each part shows it:
   - *storage:* around one try of a request, below Spruit's own retries. So the reader takes a fault for a real failure. No byte of a file's part reaches the decoder before the try is over, and nothing behind this place keeps a count of the bytes. The 30 seconds without a byte ([0093](0093-more-exact-rules-for-waiting-and-trying-again.md)) are measured outside it, and stand still while a token is fetched in the middle of a try;
   - *the hub:* around the opening of a receiver, and around the taking of messages from it. A receiver carries the number of its connection. So does a failed opening that had got as far as a connection. An opening can be told to avoid one connection;
   - *a question to the hub,* such as "which event is the newest?". It gets an interface of its own, for one question by one way. Over AMQP, its result carries the number of the connection too;
   - *tokens:* around every call to the program's credential, also where one of Azure's libraries would make it. It is known for what the token is.

   At each place it is known which resource the request is for. Every wait goes by the clock that Spruit is given, and so does the look at whether a token is about to run out. That is a clock in the program, and not one of Azure's: the machine's own, or in a test one that the test moves. Tests of each part show that a wait which is given up loses no message, that the next try of a file's part goes on where the last one stopped, and that tries which were given up never hold more memory together than the limit.
2. **A layer there has four powers:** to delay, to refuse, to cut off, and to lose the reply. *The reply is lost* means that the request went out and succeeded, and only its answer is thrown away. An open receiver has no such reply, so messages are never lost in this way.
3. **A layer never does the following:**
   - It never supplies, changes, repeats or reorders an event, and never leaves one out and goes on.
   - It never makes up an answer with content. That includes "there is no such checkpoint" and "somebody else is the owner". A program would believe it, and could lose events. A refusal is always one from a fixed list, such as "no connection", "busy" or "you may not".
   - It never says that more bytes of a file came than did.
   - It never stands in the way of a cancellation or a close.
   - It never hides a real failure. If one is there, it wins over the planned one.
4. **Whoever decides about a fault gets no event and no contents.** They are asked with the kind of request, the resource and numbers, and answer with one of the four powers or with "go on". In a local test, the simulated service carries it out. By 0060, that service is in the testing package in .NET, and in the hidden module of `spruit-eventhubs` in Rust. Who carries it out in a drill is open (point 11).
5. **A planned fault is marked** in errors, logs and metrics, beside the failure and not as a new kind of failure. A retry strategy sees the same failure as in a real outage. The mark comes with the first code that sets it.

### What an incident is

6. **An incident names what fails, from when until when, and how.** What fails is a *resource*, such as a storage account, a namespace, a hub, a partition, one AMQP connection, the source of tokens or a proxy. Then it fails for everybody who uses it. If that is the account of the files, Capture cannot write either. Or it is a *path* from one copy of the program to a resource. Then only that copy is cut off, and Capture goes on.
7. **What depends on what comes from the program's settings,** as far as they go. The test adds what no setting says, such as the account in which the checkpoints are.
8. **A random test chooses a whole incident,** and never one that is made of unrelated calls. The report gives the seed, and the incident written out.
9. **A planned fault has to be met,** or the test fails, as the [page on testing programs](../design/testing-programs.md#what-is-planned-must-be-met) says. For a state of the world, such as events that the hub has removed or Capture that stalls, a test can say that nobody should meet it. That is checked too.
10. **After a run, the simulation judges by what it knows,** and never by what the reader says of itself. It checks at least that no event is missing without a gap item, that the order is kept, and that no checkpoint is ahead of what the program has finished. The program has to say what it has finished. Events may come again after a restart. No check may fail a reader that keeps to the specification. **Every effect of an incident also says what it rests on:** Microsoft's documentation, a measurement, or an assumption. An assumed effect is never shown as Azure's behaviour.

### For drills, later

11. **Nothing is decided about how a drills package gets to these places,** who carries its decisions out, which refusals it may use, or how long a fault may last. Nothing is built for it. That needs a record of its own, with a measured cost and a security review. If the core carries the decisions out, it holds the means for faults. If the package does, it has to learn how a request ended, and some of the rules above rest on its text alone.

## Consequences

- **A drill shows less than a local test.** It can imitate how the program sees an outage. It cannot remove events, stop Capture or use a number twice.
- **A layer can still cause what a real outage causes.** For example, events that the hub removes in that time are gone if the read has no place yet. And if the reply to a save is lost, the run goes on only if the store can recognise its own save. Otherwise the run ends, and the next one begins at the checkpoint that is really stored.
- **A checkpoint store will need the same shape** ([#31](https://github.com/pcshrosbree/spruit/issues/31)): one try at a time; "no answer" and "nothing is stored" as two different results; and a way to recognise its own save after a lost reply. The last one is needed in any case, since networks lose replies by themselves.
- **A passed test does not show that Azure behaves so.**

**Not settled here, and to come with the design of the simulation:**

- **In which ways a resource can fail,** such as down, slow, throttled, silent or with lost replies, and which of them fits which resource.
- **What a request meets if two incidents overlap,** and in which order it meets several resources. A second sign-in in the middle of a try and a request by two ways have to fit in.
- **How a test states a change of what a resource holds,** and what happens in the time after an outage, when retries and what Capture has missed arrive together.
- **What else is checked after a run,** such as which gap items were due, and whether the read was allowed to end.
- **Where a simulated hub gets its tokens.** By 0060 it is opened without a credential.

**Not settled here, and to come later:**

- **Whether hubs with different sources of faults can share a connection.** Today there is no such source. A record that adds one also has to add to [0101](0101-how-spruit-connects.md), point 16.
- **What a read that may go live does while storage is down and the hub is sound** ([#106](https://github.com/pcshrosbree/spruit/issues/106)).
- **Several copies of a program in one test.** That comes with the coordinator (#31).
- **All names.**

## Alternatives considered

- **To make single calls fail, by chance.** Easy to build. But it does not show a program what an outage looks like, and what fails differs from run to run.
- **A layer that can also give answers,** such as an empty list. A test could show more. But in a drill, one mistake in it could make a program lose real events.
- **Tools that sit in the network,** such as a proxy. They need nothing in Spruit. But they see only encrypted bytes, so they cannot tell a hub, a partition or a request apart.
- **To settle the whole description of an incident now.** The simulation could then be built from this record alone. But nothing tries the rules before it is built, and no place in today's code depends on them.
- **To decide all of this later.** Nothing would have to be written now. But the places might not fit then.
