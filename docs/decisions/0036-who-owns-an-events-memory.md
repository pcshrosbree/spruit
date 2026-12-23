# 0036. Who owns an event's memory: the batch in Rust, the consumer in .NET

> *Both libraries deliver events in batches. In Rust a batch owns its memory and an event is a view into it, which safe Rust does not let
> outlive the batch. In .NET each event has memory of its own by default, so a consumer can keep it as long as it likes; batches in pooled memory
> are an option that the consumer turns on. The core crates no longer use Arrow: `spruit-arrow` makes Arrow data from Spruit's batches.*

- **Status:** Accepted
- **Date:** 2026-12-22
- **Deciders:** Peter Shrosbree
- **Issue:** [#16](https://github.com/pcshrosbree/spruit/issues/16)

## Context

Spruit is a general-purpose library in both languages, and an engine such as Trill is one consumer among others. Two accepted records chose how an
event is held in memory:

- [Decision 0008](0008-pull-based-primary-api.md) gives a .NET event batch pooled memory. An event's body is a slice of it, and a body kept beyond its
  batch's lifetime is a bug in the caller. C# does not stop a caller from keeping such a slice. If the pool then uses the buffer again,
  reading the slice can silently give the caller another event's bytes.
- [Decision 0009](0009-rust-output-is-columnar.md) has the Rust reader decode straight into Arrow arrays. Every Rust consumer then takes Arrow,
  whether it uses Arrow or not, and one that wants single events reads them out of columns.

Many consumers keep events for a while, for example to group them, retry them or pass them to another task. The merge does so too: it holds
events back until their turn comes ([Partition groups and merge](../design/groups-and-merge.md#merge)).

## Decision

1. **Events are still delivered in batches in both languages.** The four kinds of stream item stay as they are ([invariant 9](../design/invariants.md)). This record is about
   the memory of the events in a batch.
2. **Rust: a batch owns its memory, and an event is a view into it.** The view borrows from the batch, so safe code that uses an event after its batch is gone does
   not compile. A consumer that wants to keep an event keeps the whole batch, or copies the event into an owned one, which the crate offers.
3. **.NET: a batch holds simple records, and each record has memory of its own,** the body included. Spruit never uses that memory again for something else. The
   consumer can keep a record as long as it likes, pass it on, and has nothing to give back. This is the default.
4. **.NET: batches in pooled memory are an option** that the consumer turns on. A body is then a `ReadOnlyMemory<byte>` slice of the batch's memory, and it is
   valid only until that memory is given back. The public documentation says who gives it back and with which call, both where the option is turned on and where
   the body is read. A consumer that wants to keep such an event copies everything in it that is borrowed; a copy of the record alone still points at the same memory.
   Whoever has to give a batch back does so exactly once. If nobody does, its bodies stay valid, but its memory is lost to the pool: later batches can need new
   memory, or a pool of a fixed size can run out.
5. **The option changes who owns the memory, and no rule of the stream.** Both forms follow the same specification for the events' values, the items and their
   order, with the same freedoms, such as where a batch ends. An event without a body stays different from one with an empty body.
6. **Arrow is used only in `spruit-arrow`.** The core crates `spruit-core` and `spruit-eventhubs` neither depend on it nor have it in their public interface.
   `spruit-arrow` makes Arrow arrays and record batches from Spruit's batches.
7. **What this replaces.** It supersedes in part:
   - decision 0008: its point on .NET event batches, and the consequence about the lifetime of a body, now describe the option of point 4 and not the default;
   - decision 0009: its first point, by which the reader decodes into Arrow arrays with no row structs in between, and the part of its third point that runs the
     caller's payload decoder inside the reader. The suggested columns and the caller's decoder now belong to `spruit-arrow`, where the decoder runs as the Arrow
     data is made.

   Arrow also leaves the list of capabilities that [decision 0027](0027-core-packages-take-only-needed-dependencies.md) gives for the core packages. Its rule
   stands.
8. **The [.NET guide](../contributing/dotnet.md#hot-paths) gets one exception.** On a hot path, the default form may allocate two things for each event: the record that the
   consumer owns, and the memory for what the record holds, such as its body. Everything else there, and the pooled form as a whole, still must not allocate in steady
   state.

Left open: how a Rust batch lays out its memory inside, the names of the types and of the option, and the call that gives a pooled batch back.

## Consequences

- **By default, a .NET consumer that keeps an event keeps valid data.** It costs memory, and never gives another event's bytes.
- **The .NET default can cost an allocation and a copy for each event.** Spruit's Avro decoder gives a body as a slice of the buffer that it reads
  from ([decision 0012](0012-hand-written-avro-decoder.md)), and an independent record normally needs a copy of a body that is not empty. Rust batches and pooled .NET batches can keep the
  slice. The cost has not been measured; it has to be, for the archive and for the live hub.
- **The two languages differ in their default,** because safe Rust checks how long a view is used, and C# does not check it for a pooled slice.
- **To go on using a view in Rust, a consumer has to keep its batch,** with the memory of all its events. A consumer that keeps a few events for long should copy
  them.
- **The merge has to keep the memory behind each event that it holds,** or copy the event. All of it counts in the group's one read-ahead budget
  ([Partition groups and merge](../design/groups-and-merge.md#merge), [invariant 13](../design/invariants.md)): a copy with its size, and a batch that is kept for
  one event with all its memory. If both a copy and its original are kept, both count. In a group that carries on, the budget still has to leave room for
  the next item of every partition that holds the others back or has been passed over, while the consumer is asking for an item ([MERGE-20](../../spec/merge.md#stall-policy)). Its size is open ([#31](https://github.com/pcshrosbree/spruit/issues/31)).
- **A Rust consumer that does not use Arrow does not take it.** One that does pays for a conversion, which can cost a copy.
- **The Rust reader of stage 3 comes without Arrow output.** That and the payload decoder come with the other adapters, in stage 5 of the
  [roadmap](../../ROADMAP.md).
- **.NET has two forms to test.** The golden data has to pass with both. It does not show whether a pooled buffer was given back too early or used after that,
  which needs tests of its own.

## Alternatives considered

### Pooled batches as the .NET default, as 0008 says

Pooling can take load off the garbage collector. But it comes with a rule about lifetimes that every consumer has to follow, and that the compiler does not check.

### Arrow arrays from the Rust reader, as 0009 says

It suits an engine that works on Arrow columns, and saves it the conversion. Every other consumer would take a large dependency and read its events out of
columns.

### In .NET, bodies as slices of one ordinary array for each batch

The garbage collector keeps an array as long as any slice of it is in use, so a kept body would stay valid, and one allocation could hold all the bodies of a
batch. But one small event that is kept would hold the bodies of its whole batch, and nothing would show it.

### In Rust, owned events as the default

They would match .NET's default, and are easier to keep and to send to another task. But making them can cost an allocation and a copy for each event, which a
consumer that handles a batch at once does not need. A consumer that wants them can make them from the views.

### Memory that the consumer supplies

The consumer would give the reader buffers for the bodies, or an owner of memory, with a stated lifetime. It is an idea to look at later, and nothing here rules it
out.
