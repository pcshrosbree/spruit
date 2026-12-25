# 0052. The consumer group of a live read

> *A program can say which of the hub's consumer groups a live read joins. If it says nothing, a read without a coordinator joins `$Default`, and never asks for exclusive access, so it disconnects nobody. A read with a coordinator does ask for it, and can disconnect other people's readers. So there the program has to name the group. Reading files uses no consumer group.*

- **Status:** Superseded in part by [0053](0053-which-source-a-read-uses.md) and [0077](0077-how-the-reader-asks-the-hub.md)
- **Date:** 2026-12-23
- **Deciders:** Peter Shrosbree
- **Issue:** none; it relates to [#31](https://github.com/pcshrosbree/spruit/issues/31) and [#112](https://github.com/pcshrosbree/spruit/issues/112)

## Context

A receiver on an event hub always belongs to a consumer group. The [API sketch](../design/api.md#options) had an option for it, without a name or a default, and left open whether a reader without a coordinator asks for exclusive access.

What Microsoft documents, and Spruit has not measured:

- **Every hub has a group called `$Default`.** Others have to be created, and each tier limits how many a hub can have. Microsoft advises [a group for each application](https://learn.microsoft.com/azure/event-hubs/event-hubs-features#consumer-groups).
- **In one group, a partition has either one exclusive reader or up to five others.** An exclusive reader [disconnects the others](https://learn.microsoft.com/azure/event-hubs/event-hubs-features#number-of-partitions) when it connects. While it is there, [a non-exclusive one is refused](https://learn.microsoft.com/dotnet/api/azure.messaging.eventhubs.consumer.readeventoptions.ownerlevel). Between two exclusive readers, the one with the higher *epoch* wins. Readers in different groups do not affect each other in this way.
- **Microsoft's Event Processor reads exclusively,** and so does a Spruit reader with a coordinator: it uses its fencing token as the epoch ([decision 0016](0016-groups-are-the-unit-of-assignment.md)).
- **Microsoft's own libraries differ.** In the .NET one (5.12.2), `EventHubConsumerClient` makes the program name the group. The Rust one's consumer [takes `$Default`](https://github.com/Azure/azure-sdk-for-rust/blob/main/sdk/eventhubs/azure_messaging_eventhubs/src/consumer/mod.rs) if the program names none.

So one default does not suit both kinds of read. A non-exclusive reader in `$Default` disconnects nobody. An exclusive one disconnects the non-exclusive readers of its partitions there, and exclusive ones with a lower epoch. Those can belong to someone else.

## Decision

1. **The consumer group is an option of the hub's settings,** `ConsumerGroup` in .NET and `consumer_group` in Rust. As with every name in the sketch, these are not final. Each hub has its own, so a partition group over several hubs can use a different one for each.
2. **Without a coordinator, the default is `$Default`.** It applies only if the program leaves the option out.
3. **Without a coordinator, the reader never asks for exclusive access,** in whatever group. There is no option to ask for it.
4. **With a coordinator, the program has to name the group, for every hub.** That holds for every kind of coordinator and for any accepted lag, since a read that expects to use only files can still go live. A program may name `$Default`: then it has chosen it. So Spruit keeps an option left out apart from one set to `$Default`.
5. **With a coordinator, all instances that can own a partition use the same group for it.** Epochs count only within one group, so a new owner in another group could not disconnect the old one, and both would read. Whoever changes the group stops the old instances first. Whether the coordinator can notice a difference and refuse it is for its design ([#31](https://github.com/pcshrosbree/spruit/issues/31)).
6. **Only a live receiver uses the consumer group.** Reading files does not, and the read of [a Capture file in memory](0039-a-capture-file-in-memory-and-no-channels-in-the-api.md) names no hub and has no such option.
7. **Spruit never creates a consumer group.** The one that a program names has to exist, and a reader needs no right to create one.
8. **Spruit checks the option of every hub before it reads anything.** With or without a coordinator, a name that is empty or only white space is an error. With one, a missing name is an error too. Spruit then refuses to start, and the error says for which hub, and names the option.
9. **Both languages behave the same.**

This adds to decision 0016. Point 5 is a condition that its epoch needs in order to work, and that it did not state.

## Consequences

- **A first program need not know about consumer groups,** as long as `$Default` has room for its reader, and nobody reads the partition exclusively there.
- **`$Default` is shared, and the documentation has to say what that means:**
  - An exclusive reader there, such as an Event Processor, keeps Spruit's non-exclusive receiver out, or disconnects it when it arrives.
  - It has room for five non-exclusive readers of a partition.
  - Two copies of a program without a coordinator do not share the work. Each reads the events for itself.
- **A refusal can come late.** A read that begins with files opens its receiver only when it goes live, perhaps hours later. What the reader does when it is refused is open ([#27](https://github.com/pcshrosbree/spruit/issues/27)).
- **So the documentation advises a group of its own** for every program that keeps running.
- **The same settings can work without a coordinator and be refused with one.** The error comes at the start, and says what to add.
- **A coordinator can still disconnect other readers in the group that the program named.** Naming it makes that a choice, and does not prevent it. An exclusive reader with a higher epoch, whoever runs it, can also keep Spruit out. What the hub does between equal epochs is not checked.
- **Today no read that names a hub is sure never to need a consumer group.** If Capture stalls, the reader goes live, whatever lag the program accepts ([Switching policy](../design/reader.md#switching-policy)). A read from files alone, with a hub or without one, is [#112](https://github.com/pcshrosbree/spruit/issues/112) and not decided.
- **The default cannot be changed quietly later.** Another one would move running programs to another group. An option for exclusive access can still be added.

This decision does not depend on whether requests for a partition's properties count against the limit on readers, which is still to be measured ([#12](https://github.com/pcshrosbree/spruit/issues/12)).

## Alternatives considered

- **No default: every program names a group,** as with `EventHubConsumerClient` in .NET. Nobody shares `$Default` by accident. But a program that never expects to go live would have to name a group too, and most would write `$Default`, without having thought about it.
- **`$Default` with a coordinator too, and a warning in the documentation.** One rule for all. But the first run of a new program could disconnect another team's readers, and their owners would see the fault, not the one who caused it.
- **A default of Spruit's own, such as a group called `spruit`.** It would not exist on any hub until someone created it, so the default would fail everywhere at first. Two Spruit programs would still share it.
- **`$Default` with a coordinator, but without the epoch.** It would disconnect nobody, but the broker would no longer stop a stale owner, which decision 0016 relies on.
- **Exclusive access without a coordinator, as a default or as an option.** Two copies of a program would then not both read. But as a default it disconnects others, and without a coordinator nothing says which epoch a program should use. A coordinator with a fixed assignment is there for this.
