# 0119. A start at an offset can also carry the number

> *A program can start a read at the offset of an event. After a forced promotion of a hub with two regions, two events of one partition can have the same offset. So the program can give the event's sequence number too. Spruit then takes only the event that has both, and ends with an error if there is none.*

- **Status:** Superseded in part by [0182](0182-a-damaged-event-where-a-read-of-files-and-hub-begins.md) and [0184](0184-an-offset-that-the-hub-cannot-be-asked-for.md)
- **Date:** 2026-12-27
- **Deciders:** Peter Shrosbree
- **Adds to:** [0055](0055-where-a-read-can-start.md) (its starts at and after an offset) and [0092](0092-names-for-opening-a-hub-and-reading-it.md) (their names)
- **Issue:** none

## Context

**An offset does not always name one event.** If a hub's second region is made the main one by force, the last events can be lost, and Capture's files then hold more than one *history* of a partition ([decision 0097](0097-capture-files-can-hold-two-histories.md)). In a later history, offsets can come again, with other events.

**A search by the offset alone takes the first event that has it.** Spruit looks in the hub first, unless the program reads files only, and then in the files, in their order. If the program means the later event, it can get the earlier one, and nothing says so.

**The number alone does not help either.** Numbers can come again too, and a start at a number then goes by the later history (0097, point 6).

**Many programs know both.** Microsoft's event processor [stores the offset and the sequence number](https://learn.microsoft.com/azure/event-hubs/event-processor-balance-partition-load#checkpoint) of an event in its checkpoints. A checkpoint of Spruit's that names an event has number, offset and time, and is not affected.

## Decision

1. **A start at or after an offset can also carry a sequence number.** Without one, everything stays as it is.

   ```csharp
   PartitionStart.AfterOffset("30064771072", sequenceNumber: 22910)
   ```

   ```rust
   PartitionStart::AfterOffset { offset: "30064771072".into(), sequence_number: Some(22910) }
   ```

2. **With a number, Spruit takes only an event that has both.** An event with only one of the two is not the one.
   - *In the hub,* Spruit opens a receiver at the offset, as today, and looks at the first event alone. If that is not the one, Spruit looks in the files.
   - *In the files,* it goes through the events in their order and takes the first one that has both.
   - *If the hub gave another event and the files have the right one,* that is a check of the hub, as today: Spruit remembers a later event, and another event under the same number gives a gap item ([ITEM-18](../../spec/stream-items.md#gap-items)).
3. **If Spruit has looked everywhere and no event has both, the read ends with the error for an offset that is not found,** before its first item. As today, the error names the files that could not be read. It also says whether Spruit has met an event with that offset and another number, and gives the number of the first such event. It holds nothing else of it.
4. **If the hub gives an event with the offset, and the number of that event cannot be used, the read ends,** as before. Spruit cannot tell whether it is the one that is meant. In a file, an event always has a number.
5. **Once the event is found, all is as at a start without a number.** From then on it is the event that Spruit looks for in the other source. There, an event with the same number and time and another offset is probably the same one, and a gap item says so ([decision 0098](0098-when-only-the-offset-differs.md)). In the search itself, another offset never fits.
6. **As long as Spruit has not found the event, a checkpoint holds the start as it was given,** with its number. After that, it holds the event itself, as [decision 0066](0066-a-checkpoint-can-hold-a-start.md) says for every start.
7. **These are the names:**

   | | .NET | Rust |
   | --- | --- | --- |
   | At the event | `PartitionStart.AtOffset(offset, sequenceNumber)` | `PartitionStart::AtOffset { offset, sequence_number }` |
   | After it | `PartitionStart.AfterOffset(offset, sequenceNumber)` | `PartitionStart::AfterOffset { offset, sequence_number }` |

   In .NET, the number is optional and can be left out. In Rust, it is an `Option`, and a program without one writes `None`.

## Consequences

- **A program that gives only the offset can still begin at the wrong event.** The documentation says so, and says what to give instead: the number too, or a checkpoint.
- **Nothing promises that number and offset together never come again.** In our run with two regions, they never did. A program that has the enqueued time too is safer with a checkpoint of Spruit's.
- **A search can take longer.** If the first event with the offset is not the one that is meant, Spruit reads on. If no event has both, it reads every file before it gives up, as it does today for an offset that nobody has.
- **A file that is damaged or in the archive tier is passed over, as before** ([decision 0093](0093-more-exact-rules-for-waiting-and-trying-again.md), point 14). With a number, Spruit does not take an event with another number in its place. If the right event is in a later file, the read begins there. If it is nowhere, the error names the file. A request to storage that fails for good ends the search at once.
- **The specification changes in ITEM-19 and ITEM-22,** and the shared cases get new ones. Both libraries have a search in files already, so the rule, the cases and the code come together.

**Not settled here:**

- **How a program makes a checkpoint of Spruit's from one of the event processor's** ([#31](https://github.com/pcshrosbree/spruit/issues/31)).
- **Whether the number may make the search faster,** by choosing where in the files it begins. The result has to be the same.

## Alternatives considered

- **To change only the documentation.** No new argument. But a program that means the earlier of two events has no way to say so.
- **To look on after the first hit, and to end with an error if there is a second one.** It needs nothing from the program. But every start at an offset would read all of Capture's files before the first event, and the program still could not say which one it means.
- **To ask for the number always.** No program could begin at the wrong event by leaving it out. But one that has stored only offsets could not use them any more.
- **In Rust, a second pair of variants** for a start with both. A program without a number would write what it writes now. But there would be four variants for two starts.
- **In Rust, a type for the offset,** to which a program can add the number: `AfterOffset(Offset::new("…").sequence_number(22910))`. A program without a number would write what it writes now. But there would be one more public type.
