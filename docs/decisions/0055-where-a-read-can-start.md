# 0055. Where a read can start

> *A read can start wherever Event Hubs lets one start: at the earliest or the newest event, at a time, at or after a sequence number, at or after an offset. It can also start at a checkpoint. Each start means the same in .NET and in Rust, and for files as for the live hub. If the reader does not find an event with the given offset, the read ends with an error and does not begin somewhere else.*

- **Status:** Superseded in part by [0064](0064-a-read-can-end-when-it-has-caught-up.md), [0076](0076-a-resume-when-the-checkpoints-file-cannot-be-read.md), [0093](0093-more-exact-rules-for-waiting-and-trying-again.md), [0098](0098-when-only-the-offset-differs.md), [0112](0112-how-much-of-a-files-name-an-error-keeps.md), [0161](0161-a-second-question-to-the-hub-at-a-start-at-a-number.md), [0162](0162-another-history-at-a-start-or-a-resume.md), [0164](0164-a-start-at-a-number-in-the-files-and-the-hub.md), [0165](0165-events-that-are-gone-at-a-start-at-a-time.md), [0182](0182-a-damaged-event-where-a-read-of-files-and-hub-begins.md) and [0184](0184-an-offset-that-the-hub-cannot-be-asked-for.md)
- **Date:** 2026-12-24
- **Deciders:** Peter Shrosbree
- **Issue:** [#28](https://github.com/pcshrosbree/spruit/issues/28) and [#10](https://github.com/pcshrosbree/spruit/issues/10), the parts on which event a start selects

## Context

The API sketch has five starts: earliest, newest, a time, a sequence number and a checkpoint. A program that comes from one of Microsoft's clients also knows a start at an offset, and a start just *after* a given event. [ITEM-19](../../spec/stream-items.md#starts-and-resumes) left several points open: whether a time includes an event at exactly that time, what "newest" means, and a time before everything that is held.

**Microsoft's clients do not agree with each other.** Their source, at [.NET 5.12.2](https://github.com/Azure/azure-sdk-for-net/blob/11598634ace84b3bfdbed33231cf048dac70eb8b/sdk/eventhub/Azure.Messaging.EventHubs/src/Amqp/AmqpFilter.cs) and [Rust 0.17.1](https://github.com/Azure/azure-sdk-for-rust/blob/8a953ef10fe9b0fd8815dddcfefd813f4612d76f/sdk/eventhubs/azure_messaging_eventhubs/src/consumer/mod.rs), asks the hub for this:

| Start | .NET | Rust |
| --- | --- | --- |
| At a sequence number or an offset | That event is included, unless the program says otherwise | That event is left out, unless the program says otherwise |
| At a time T, in whole milliseconds | Events after T. The documentation says "on or after" | Events after T, unless the program asks for "at or after" |

Both drop what is finer than a millisecond in T.

So the same call can begin later in one language than in the other. What the hub returns for an event at exactly the given time is still to be measured ([#12](https://github.com/pcshrosbree/spruit/issues/12)).

## Decision

1. **These are the starts,** in both languages. The names are the sketch's:

   | Start | The first event of the stream |
   | --- | --- |
   | `Earliest` | The one with the lowest sequence number that either source holds |
   | `Newest` | The first one after the end that the hub reports for this start |
   | `At` a time T | The first one, in the order of the partition, with an enqueued time of T or later |
   | `AtSequenceNumber` N | The first one numbered N or greater |
   | `AfterSequenceNumber` N | The first one numbered greater than N |
   | `AtOffset` | The one with that offset |
   | `AfterOffset` | The next one after the event with that offset |
   | From a checkpoint | The one after the checkpoint's event |

2. **The name says whether the given event is included.** There is no flag, and so no default to look up.
3. **There is still no default start.** A program always names one.
4. **`AfterSequenceNumber` N is `AtSequenceNumber` N + 1.** There is no whole number in between, so every rule for "at" holds for it. A start after the highest possible number is refused as a mistake in the program.
5. **`Newest` starts right after the end that the hub reports for this start.** If the partition is empty then, it starts with the next event enqueued there. For a files-only read, the end is that of the files as the reader finds them. How the reader learns the hub's end is not settled here.
6. **A time is compared in whole milliseconds,** as enqueued times are. A finer T is rounded up, so that no event before T is let in. Once the stream has begun, every later event of the partition follows, even one with an enqueued time before T. For a start strictly after T, a program asks for the first whole millisecond after T.
7. **A start that lies ahead waits.** If no source holds an event that fits a time or a sequence number yet, the reader waits for the first that does, and passes over what comes before it. That is no gap.
8. **A time before everything that is held** starts at the earliest event, with no gap item. The program named a time and no event, so nothing that it asked for is known to be missing.
9. **A sequence number before everything that is held** gives a gap item with the reason `start-unavailable`, as before, and then the earliest event. For `AfterSequenceNumber` N, the number in the item is N + 1. The reader makes this comparison once, when it looks for the start, and leaves out a source that holds nothing. If there is nothing to compare with, it waits as in point 7.
10. **An offset is only ever compared for equality,** as text ([EVENT-5](../../spec/event-model.md#fields)). The reader cannot say that one offset comes before another. So if it does not find the event, it does not know where to begin.
    - It looks in the hub first, whatever the choice of source: it opens a receiver at the offset, inclusive for both starts, and compares the first event. It waits for that only for a set time ([#28](https://github.com/pcshrosbree/spruit/issues/28)). Then it looks through the files that there are. A files-only read looks in the files alone.
    - If the search ends without the event, the read ends with an error before its first item. The error says whether the hub gave an answer, and which files could not be read. The event may still be there or in one of them.
    - A file that cannot be read during the search gives no gap item. If the event is found in a later file, the unreadable file lies before the start, and the program did not ask for its events.
    - `AtOffset` delivers the event that was found. For `AfterOffset`, that event takes the place of a checkpoint's event until the first delivery: for the choice of source, the checks and the bounds of a gap item. It is never delivered. It has no saved merge time and gives none: for that, this is a fresh start.
    - If the hub returned another event, and the files have the one asked for, the reader treats that as a check of the hub against the event that it found. It remembers a later event of the hub, as after a failed check (decision 0054, point 4). Another event under the same number gives a gap item.
    - If the reader then begins in the files, it closes the receiver that it opened for the search.
11. **Once the reader has found the first event, that stays the first event.** The reader keeps it until it has delivered it, or has the same one from the source that it reads from. It never looks for the start again from a later place, even if the hub has removed the event in the meantime. "The same" means that the sequence number, the offset and the enqueued time agree. Which source supplies it follows [decision 0053](0053-which-source-a-read-uses.md), point 7. A files-only read looks at the files alone for every start.
12. **Sequence numbers and offsets are for one partition.** They mean something else in each, so a group cannot start at one. `Earliest`, `Newest`, a time and checkpoints work for a group, for each of its partitions. The Event Hubs package offers the starts by number and offset, since these are Event Hubs' own terms.

## Consequences

- **A program that moves from one of Microsoft's clients** finds each of its starts. Compared with a filter that asks for events after T, a start at T can also bring the events enqueued at exactly T. There can be several in one millisecond.
- **A start at an offset opens a receiver,** even if the program accepts a long lag and then reads from files for a long time. While that receiver is open, it takes a place in the consumer group, and with a coordinator it can disconnect another reader. The hub can also refuse it at once, and not only when the read goes live, as [decision 0052](0052-the-consumer-group-of-a-live-read.md) says of a read that begins with files. A files-only read opens none.
- **A start at an offset can be slow on files.** The index of the files holds no offsets, so the reader reads one file after the other until it finds the event. A program that has the sequence number should start at that.
- **An offset that is gone from every source is an error, and not another start.** In one run, a client that opened at an offset which the hub no longer kept got the oldest event, with no error ([spike C](../../spikes/results/spike-c.md#a-start-at-a-position-the-hub-no-longer-keeps)). Spruit compares, so a program does not read days of events by mistake.
- **A start by number is no resume.** A checkpoint holds the number, the offset and the time, so the reader can check that nothing was lost since. A number alone cannot show that it still names the same event.
- **[Stream items](../../spec/stream-items.md) changes with this record:** ITEM-16, ITEM-18 and ITEM-19. The shared cases come with [#19](https://github.com/pcshrosbree/spruit/issues/19).

**Not settled here:**

- **How long the reader waits for the hub** before it knows which event is the first, or gives up on an offset ([#28](https://github.com/pcshrosbree/spruit/issues/28)).
- **How the reader finds a time in the files.** Files are named by the start of their window, and an event can be in a file whose name is earlier than the event's time ([#10](https://github.com/pcshrosbree/spruit/issues/10)).

## Alternatives considered

- **A flag for "inclusive",** as in Microsoft's clients. A flag needs a default, and the two clients have opposite ones.
- **No start at an offset.** It is the weakest of the starts, and a sequence number does the same better. But a program may have stored only offsets, and older checkpoints of other tools hold them.
- **A gap item for an offset that is not found.** An offset that is not there says nothing about which event should come next. To go on would be to guess a start.
- **A gap item for a time before everything that is held.** "Everything since January" is a common way to ask for all there is. The item would come at almost every such start and say nothing new.
