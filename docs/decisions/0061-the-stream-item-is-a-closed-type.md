# 0061. The stream item is a closed type

> *An item of a stream is one of four kinds: events, a watermark, a mode change or a gap. No program can add a fifth. In C#, the four kinds derive from one base class, and a program matches on the item itself. On .NET 11 the base class is also marked as a union, so the compiler can warn about a `switch` expression that forgets a kind. On .NET 10 the compiler cannot tell.*

- **Status:** Accepted
- **Date:** 2026-12-24
- **Deciders:** Peter Shrosbree
- **Issue:** [#17](https://github.com/pcshrosbree/spruit/issues/17), in part

## Context

A program that forgets the gaps in a stream may miss events without knowing it ([invariant 7](../design/invariants.md)). So the compiler should help it to think of every kind of item. Rust does that for an enum. The F# package has a union of its own for it ([decision 0015](0015-fsharp-package-priorities.md)).

C# 15 has [union types](https://learn.microsoft.com/dotnet/csharp/language-reference/builtin-types/union): the compiler knows every type that such a value can hold. But C# 15 is the default for .NET 11, and [Microsoft supports it only there](https://learn.microsoft.com/dotnet/csharp/language-reference/language-versioning). A program for .NET 10, which Spruit serves too ([decision 0005](0005-dotnet-sdk-and-targets.md)), has C# 14.

Two forms can carry the union:

- **A base class.** The four kinds derive from it. The build for .NET 11 marks it as a union.
- **A struct.** It holds one of four kinds that have nothing in common, in a property `Value`. This is what the `union` keyword makes.

**Trials with small libraries,** on 24 December 2026 with SDK 11.0.101, showed what a program meets with each. It has its target's default C# version here. Where there is an error, only the error is given:

| In the program | Base class, .NET 10 | Base class, .NET 11 | Struct, .NET 10 | Struct, .NET 11 |
| --- | --- | --- | --- | --- |
| `switch` expression on the item, all four kinds | Warning CS8509 | No warning | **Error CS9327:** unions need C# 15 | No warning |
| The same, the gap forgotten | Warning CS8509 | Warning CS8509 | Error CS9327 | Warning CS8509 |
| `switch` statement on the item, the gap forgotten | No warning | No warning | Error CS9327 | No warning |
| `switch` expression on `item.Value`, all four kinds | (not needed) | (not needed) | Warning CS8509 | Warning CS8509 |

So the base class can be matched directly on both targets. The struct can be matched through `item.Value` on both, where the compiler cannot help. And only in a build for .NET 11 does CS8509 tell a forgotten kind from a complete list, in either form.

## Decision

1. **There are four kinds of item, and the set is closed,** as [the specification](../../spec/stream-items.md) has it. A fifth breaks programs in both languages: it needs a decision record and a new major version.
2. **In C#, the item is an abstract base class,** `StreamItem<TEvent>`. Its only constructor is `private protected`, so a class can derive from it only in the assembly that defines it, or in one to which that assembly opens its internals, such as Spruit's own tests. The four kinds are sealed classes that do: `EventBatch<TEvent>`, `Watermark<TEvent>`, `ModeChange<TEvent>` and `Gap<TEvent>`. A program matches on the item:

   ```csharp
   string Describe(StreamItem<EventHubsEvent> item) => item switch
   {
       EventBatch<EventHubsEvent> batch => $"{batch.Count} events",
       Gap<EventHubsEvent> gap => $"gap: {gap.Reason}",
       ModeChange<EventHubsEvent> change => $"now from {change.To}",
       Watermark<EventHubsEvent> watermark => $"watermark: {watermark.Time}",
   };
   ```

3. **In the build for .NET 11, the base class is also a union,** with the attribute that C# 15 looks for. A nested public interface names the four kinds, since the constructor is not public. A test checks on both targets that these four are the only classes that derive from the base class: the attribute itself does not see to that.
4. **In the build for .NET 10, it is a base class and nothing more.** The attribute is left out, because C# 14 refuses to match on a type that has it.
5. **In C#, every kind names the event's type,** as [decision 0045](0045-the-event-model.md) found: a class without the parameter cannot be a `StreamItem<TEvent>` for every `TEvent`.
6. **In Rust, the item is an enum without `#[non_exhaustive]`.** A `match` that lists the kinds and leaves one out does not compile.
7. **The documentation shows how to get the compiler's help, and where there is none:**
   - for .NET 11, a `switch` expression with all four kinds and no arm for anything else;
   - for .NET 10, the same with a last arm that throws, which keeps the build free of the warning;
   - for a project with both targets, that last arm between `#if !NET11_0_OR_GREATER` and `#endif`. The .NET 11 build then finds a kind that the shared code forgot;
   - that a `switch` statement is never checked for a forgotten kind, and that an arm for anything else turns the check off. If that arm does nothing, a forgotten gap is lost in silence;
   - the [read of the events alone](0050-an-events-read-beside-the-combined-one.md), for a program that wants no other items: it cannot be started without a function for the gaps.

All names are open.

## Consequences

- **Programs for .NET 10 and .NET 11 can match on the item in the same way.** The gain from the union is small as long as most programs run on .NET 10, and grows when .NET 10 leaves support. Point 4 falls away then.
- **A program for .NET 11 that sets C# 14 itself cannot match on the item:** it gets the error CS9327, as with the struct. It has to drop that setting, or convert the item to `object` first.
- **A gap from one kind of event is another type than a gap from another.** One method for whole gaps, whatever their events, has to be generic, and a `List<Gap<TEvent>>` can hold gaps of only one event type. The same goes for watermarks and mode changes. A program with one kind of event only has longer names to write. **A way out stays open:** the gap can later implement a small interface without a type parameter that says what a gap says. In a trial, one list and one method then took the gaps of two streams, on both targets, and the compiler still found a forgotten gap. It is not added now, because nothing needs it yet.
- **The .NET 11 build has more in its public interface,** the attribute and the nested interface. Programs have no use for either. The checked list of the public interface has to allow for the difference.
- **An item is never empty.** The variable can be `null`, as with any class. A struct has the value `default`, for which a `switch` expression with all four kinds has no arm: it fails when it runs, and the compiler does not warn.
- **Every item is an object.** That is no difference between the forms as long as the kinds are classes, and nothing about speed was measured. The [rule for hot paths](../contributing/dotnet.md#hot-paths) allows no allocation for each batch once a read is under way. The exception in [decision 0036](0036-who-owns-an-events-memory.md) covers each event's record and memory, and not the batch object. How the batch type meets that rule, with pooled memory and without, is settled with that type. A new exception would need a decision.
- **F# programs that use the C# type** match with type tests. In the trials the F# compiler warned with four kinds as with three, and with a wildcard not at all, for both forms. That is what the F# package's union is for.
- **The trials found nothing in the way:** the package check of the SDK accepted the difference between the two builds, for both forms, and refused a control in which a type was missing. A library for .NET 10 worked in a program for .NET 11, which loaded the .NET 11 build. Spruit's own packages have to show the same.

## Alternatives considered

- **A struct with four independent kinds.** This is the real alternative. `Gap`, `Watermark` and `ModeChange` would each be one type for all streams, with short names, and one method or list could take them from anywhere. On .NET 11 it gives the same check. But on .NET 10, the long-term release, the natural `switch` on the item is an error with the default C# version. The program has to write `item.Value`, where the compiler no longer knows which types are possible. Code for both targets that does the same has no check in either build. It can keep the check for .NET 11 if it chooses with `#if` what to match on, `item` or `item.Value`. A trial showed that this works, with the last arm of point 7. This form would also change what decision 0045 says of the kinds in C#.
- **The same struct without the attribute on .NET 10.** A `switch` on the item is an error there too, CS8121: the compiler sees that the struct can never be one of the four kinds.
- **A base class without the attribute.** One build for both, but no check on .NET 11 either.
- **The attribute on the base class in both builds.** In the trial, a program for .NET 10 then got the error CS9327.
- **A method that takes one function for each kind,** such as `item.Match(onEvents, onGap, …)`. The compiler would insist on all four in every version. But such a function cannot leave the caller's loop or return from its method, which a loop over a stream often has to do, and a program would have to supply all four even if it needs two.
- **`#[non_exhaustive]` in Rust.** A fifth kind would then break no program at compile time. But every `match` outside Spruit would need an arm for anything else, and a forgotten gap would end up there.
