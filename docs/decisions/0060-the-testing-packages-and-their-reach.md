# 0060. The testing packages, and how they reach into the libraries

> *There is to be one testing package for each language. With it, a program's tests run the real reader over a simulated service in memory, on simulated time. For that, the package needs parts of the libraries that are not public. In .NET it gets them through `InternalsVisibleTo`. In Rust they are in a module of `spruit-eventhubs` that is public but hidden from the documentation, and the simulated service is there too. A checked list names every such part. Spruit still offers no way to attach another source.*

- **Status:** Superseded in part by [0092](0092-names-for-opening-a-hub-and-reading-it.md)
- **Date:** 2026-12-24
- **Deciders:** Peter Shrosbree
- **Issue:** [#95](https://github.com/pcshrosbree/spruit/issues/95)

## Context

A program that uses Spruit has to handle a switch, a gap, a restart and a failed save. Its author wants to test that without Azure, and [#95](https://github.com/pcshrosbree/spruit/issues/95) asks how. A test can hand the program's handler a gap that it made up, and see what the handler does. That does not show whether the reader would give such a gap, or what the program does around a switch. Microsoft's [emulator](https://learn.microsoft.com/azure/event-hubs/overview-emulator) does not help, because it [has no Capture](../design/platform-facts.md).

So the design is a **simulation**. The test states which events a partition has, when Capture writes its files, and when the program starts. The real reader then reads from a simulated service. The test names each way in which the service is to behave differently, such as "the hub no longer holds the events below 69". **Nothing of this is built yet.** This record settles the packages and how they reach the reader. The simulation itself gets a design page.

**The two languages differ in what they let another package see.** In .NET, a library can open its internals to an assembly that it names. In Rust, another crate sees only what is public. But the connector interface stays internal ([decision 0007](0007-connector-interface-stays-internal.md)), and so do the reader's transports for AMQP and storage ([decision 0010](0010-amqp-transport.md), [the testing strategy](../design/testing-strategy.md#fakes)). What the testing crate needs must not become a way to attach another source.

**Internals change from one version to the next,** so a testing package fits only its own version of the library. Trials with small packages made for this, on .NET 10 and Rust 1.100.1, showed what the package managers do about that:

| The program asks for | Result |
| --- | --- |
| NuGet: a newer library; the testing package says `[1.0.0]`, its exact version | The build gives the warning NU1608 and takes the newer one. The test fails with a `MissingMethodException`. If warnings are errors, the build fails |
| NuGet: a newer library; the testing package says "1.0.0 or newer", as it does when it is packed from a project reference | The build gives no warning, and the test fails in the same way |
| Cargo: library 1.1; the testing crate says `=1.0.0` | Cargo finds no solution |
| Cargo: library `^1.0`; the testing crate says `=1.0.0` | Cargo takes 1.0.0, although there is a 1.1 |
| Cargo: library 0.2; the testing crate says `=0.1.0` | Both are built. The test does not compile, because the types differ |

## Decision

### The packages

1. **There is one testing package for each language:** `Spruit.EventHubs.Testing` and `spruit-eventhubs-testing`. It holds what a test calls: the simulation, its clock and stores, the hubs and their partitions, and the log. A part that knows nothing of Event Hubs is split off when a second connector exists, and not before.
2. **`Spruit.FSharp.Testing` holds the F# functions,** once `Spruit.FSharp` exists. It uses only what `Spruit.EventHubs.Testing` and the libraries make public.
3. **They are for tests.** The documentation shows them as a reference of a test project, and as one of a crate's `[dev-dependencies]`. For their sake `spruit-eventhubs` takes no dependency and turns on no feature of tokio. The testing crate turns on what it needs, such as tokio's paused clock.
4. **A testing package depends on the exact version of each library whose internals it uses,** and is released together with it. The release checks that in the finished package. In .NET, the testing package also checks when it runs that each of these libraries has the package version that it was made for, pre-release part included. If one that the runtime can load has another, the test fails with a message that names both versions. The check comes before anything that needs an internal part. Before each release, a test tries that with the finished packages, on both frameworks, with each library in turn in another version.

### The reach in .NET

5. **`Spruit.EventHubs` and `Spruit.Core` name `Spruit.EventHubs.Testing` in `InternalsVisibleTo`.** The simulated service is in the testing package, behind the reader's internal interfaces. No other published package gets such a grant for the sake of testing.
6. **The grant opens every internal part of the assembly.** The compiler cannot limit it to a few, so the list of point 9 does.

### The reach in Rust

7. **`spruit-eventhubs` has one public module that is hidden from the documentation,** with a name that says it is not for programs, such as `__testing`. It holds **one concrete simulated service in memory** and the functions that the testing crate needs, such as one that opens a hub on that service. It is always compiled, and not behind a Cargo feature. It offers no trait to implement, and no channel on which somebody could answer the reader's requests. Two rules keep it out of finished programs:
   - **The reader reaches the simulated service through a private trait:** it calls a trait object, or is generic over a transport that implements the trait. The simulated service is never one of two fixed kinds in an enum.
   - **A release program whose code has no way to open a simulation contains nothing of the simulated service.** CI builds two programs, one with the real service alone and one with the simulation, and looks for a marker text of the simulated service. It fails if the first has it or the second doesn't. This finds the part that holds the marker; another part could get past it. The check comes with the module's first code.
8. **The module is the testing crate's only way in, and Spruit promises nothing about it to anybody else.** It can change in any release, and its documentation in the source says so. If `spruit-eventhubs` itself needs a hidden part of `spruit-core`, for this or for anything else, that part gets a list as in point 9, and `spruit-eventhubs` depends on the exact version of `spruit-core`.

### The list

9. **Each library keeps a checked list of the parts that its testing package uses and that are not for programs.** Each entry gives the signature, and for a constant its value:
   - **in .NET,** every type and member that is not public to programs and that `Spruit.EventHubs.Testing` uses, also where the compiler adds the use. The testing package reaches none of them by reflection, `dynamic` or `UnsafeAccessor`, since the compiler does not see that;
   - **in Rust,** everything that the hidden module adds to what another crate can reach: its functions and types, with their public fields, variants, methods and trait implementations. Nothing for tests is added to a type that programs use, because that would be reachable without the module.

   Spruit's own build and its CI fail if the list and the code differ in any entry, on every target that Spruit supports. The check comes with the first entry, and is shown to fail for one that is missing, left over or changed. In Rust it cannot tell whether a test still needs an entry; a reviewer looks at that.
10. **A new, changed or removed entry is the maintainers' decision,** like a change to a public signature, as the [.NET guide](../contributing/dotnet.md#stop-and-report) already says of an internal member that another product assembly uses. An entry comes with the test that needs it, and only if nothing public serves. It is no promise to users: point 4 keeps both sides at one version.

These are the entries that the design is expected to need. The code decides.

| What crosses | What needs it |
| --- | --- |
| Opening a hub on the simulated service, with the program's own settings and no credential | Every simulation |
| In .NET, the reader's internal interfaces for AMQP and storage, with their types for requests, answers and failures | Every simulation: the simulated service implements them |
| In Rust, filling the simulated service: events, the times at which files appear, and faults | Every simulation |
| The simulation's clock for the reader. In Rust its timers follow tokio's paused clock, and only the time of day crosses | Tests of anything that depends on time, such as a wait limit, or how long Capture has written nothing |
| A report when the reader hands the program something, and when the program asks again | Moving the simulated time only when nothing is left to do. Whether this is enough is open, see below |
| Whether the reader is connecting again, or repeating a request | Ending a run only when nothing more can come. Only if the design page's rule for the end of a run needs it |
| A report of what the reader delivered in each run, and where it switched | The log that a test compares with |
| The largest batch, as a setting | Running a test with batches of one |
| Making a batch from a history, by the rules for a real one | Testing a program's handler alone |
| Making a checkpoint as a read of a stated history would give it | Starting a test from a saved position |
| The coordinator's grant and its conditional save | A simulated hand-over with the real rule. Comes with the coordinator |

The simulation's checkpoint stores are to be ordinary stores behind the public interface, and then need no entry.

## Where a fault comes from

The faults that #95 names, and others that the design has:

| Fault | Who answers with it | When |
| --- | --- | --- |
| The hub no longer holds a position | The simulated hub | First release |
| Capture stops writing files | The simulated container | First release |
| A checkpoint cannot be loaded or saved | The simulation's store | First release |
| A link drops, goes quiet or is refused | The simulated hub | Later |
| A file is missing, damaged or in the archive tier | The simulated container | Later |
| A request for a file fails or is throttled | The simulated container | Later. The design has no form for it yet |

In .NET the simulated hub and container are in the testing package, so a new fault adds nothing to the list unless it needs a new internal part. In Rust they are in the hidden module, so each fault there adds the entry with which a test asks for it.

## Consequences

- **A program is tested with its real settings, the real hub type and the real reader.** It must be written so that a test can give it the hub and the checkpoint store.
- **The rules of the simulated service live in another place in each language:** in Rust in `spruit-eventhubs` itself, in .NET in the testing package. So the published Rust library contains the simulated service. #95 wanted what is adopted to live in optional packages. For Rust that holds for what a test calls, and not for the service, because a service outside the crate would need a public way to answer the reader. Every build of the crate compiles it, and it will grow. It adds no dependency. If compiling it becomes a burden, a later record can put the module behind a Cargo feature, which would break no program that keeps to the public interface.
- **How the reader calls its transport decides what a finished program contains.** In a trial with small crates, the marker text was in the release program, although no simulation was opened, when the transport was an enum with a real and a simulated case. The [Rust guide](../contributing/rust.md#seams) allows no enum case that only tests use anyway. The marker was gone when the reader called the transport through a private trait object, and when the reader was generic over a private trait and the hub reached it through a channel. The first costs a virtual call for each request, which on a hot path the design has to name. In the second, the hub and the reader talk through a channel. The compiler can generate a separate version of the reader for each transport, and the linker can discard an unused version. The transport's design takes the cheapest form that serves.
- **Neither way in is a lock.** In .NET, a grant goes by the assembly's name and key, and [Spruit's key is public](0038-strong-names-for-the-dotnet-assemblies.md). In Rust, any crate can call the hidden module. Whoever calls the module finds a simulated Event Hubs partition to fill with events, and no interface for a source.
- **Users update a library and its testing package together.** In Cargo, a testing crate that is left behind can hold the library back, also for the program itself.
- **A simulated service can be wrong about the real one,** and then a test can pass that should fail. The design page says how its rules are checked.
- **[Decision 0027](0027-core-packages-take-only-needed-dependencies.md) stays as it is.** It limits the dependencies of the core packages, and these get none for tests. Its point 4 puts optional support, such as that for a fault-injection library, into packages of its own, and such a package can use only what the core packages make public. Spruit's own simulated service is no such library: this record allows it inside `spruit-eventhubs`, and the reach described here is meant for the testing packages alone.

**Not settled here:**

- **Every name,** those of the packages and of the module included. They are looked at once more, against the real packages, before the first release.
- **How the check of point 9 is made.** A trial that read two finished .NET assemblies found the internal method that one calls in the other, and missed an internal constant, because the compiler copies its value. So the check has to work on what the compiler sees. For Rust, nothing has been tried.
- **How the version check of point 4 is made.** In a trial on .NET 10 and 11 with an internal method, class or struct removed, a check in the first line of the method that uses it came too late in all six cases, because the runtime had failed before that line. A check in a separate public type, whose fields and signatures named nothing internal, gave its message in all six. These were debug builds, without finished packages.
- **How the simulation learns that everything is idle,** above all in Rust: tokio's paused clock needs a single-threaded runtime, moves tokio's own timers only, and moves by itself when the runtime has nothing to do. And in Rust, a stream cannot tell a wait that the program gave up from a long one ([decision 0056](0056-a-wait-limit-and-how-far-behind-a-read-is.md), point 7).
- **Whether the simulated files are real Avro files** that go through the decoder.

## Alternatives considered

**Other ways of injecting faults,** which #95 asks about. Their documentation was read on 24 December 2026; none was run.

| | Where it hooks in | In production | With [decision 0027](0027-core-packages-take-only-needed-dependencies.md) |
| --- | --- | --- | --- |
| [Polly's chaos strategies](https://www.pollydocs.org/chaos/) 8.9.1, .NET, [BSD-3-Clause](https://github.com/App-vNext/Polly/blob/8.9.1/LICENSE) | Around a call that goes through Polly. A program can wrap its own checkpoint store today. For the reader's requests, Spruit would have to let a program wrap them, or make them through Polly itself | If the program wraps: a call through its wrapper, and no dependency of Spruit's. If Spruit does: a dependency, and Polly's work on every request | Not in a core package |
| [`fail`](https://docs.rs/fail/0.5.1/fail/) 0.5.1, Rust, [Apache-2.0](https://crates.io/crates/fail/0.5.1) | At points written into Spruit's code | A dependency of the crate. Its points produce no code unless its feature is on, so a test runs another build than production | Not in a core crate |
| [`turmoil`](https://docs.rs/turmoil/0.7.2/turmoil/) 0.7.2, Rust, [MIT](https://crates.io/crates/turmoil/0.7.2) | In place of tokio's network types. Somebody has to write the server on the other side | Spruit would need a way to exchange its network types, such as a type parameter. The simulated ones are then left out | Only as a dependency for tests |
| The [Event Hubs emulator](https://learn.microsoft.com/azure/event-hubs/overview-emulator), [Microsoft's own terms](https://github.com/Azure/azure-event-hubs-emulator-installer/blob/main/EMULATOR_EULA.md) | A server beside the test | Nothing | Yes |

What each could give, for the faults that #95 names:

| Fault | Polly | `fail` | `turmoil` | Emulator |
| --- | --- | --- | --- | --- |
| A storage request fails or is throttled | Yes, if Spruit lets a program wrap the request | Yes | A broken connection. "Throttled" only if the server says so | No: it has no Capture |
| A file must be restored first | The same | Yes | If the server says so | No |
| A link drops | An error at the next call | Yes | A broken connection. For a link that closes alone, the server has to do it | Not looked at |
| A link goes quiet | A delay at the next call | A delay at a point | Yes | Not looked at |
| The hub no longer holds a position | One prepared answer; what the hub says next does not follow from it | The same | If the server behaves so | Not looked at. [No documented way was found](../design/kafka-facade.md) to load events with their offsets and times |

To test a switch, the files and the hub must show the same history of one partition. None of these brings such a history; where one can be had at all, the test has to supply it. A program can still use Polly around its own calls.

**Other ways for the Rust crate to reach the reader:**

- **A hidden module with a pair of channels,** and the simulated service in the testing crate. The published library would contain almost nothing of it. But whoever takes the channels can answer the reader's requests from any source.
- **The hidden module behind a Cargo feature** that only the testing crate turns on. With Cargo's resolver 2 or 3, a program that is built alone would then not even compile the simulated service. But the feature is on when the same command also builds the program's tests, or another crate that uses the testing crate in the normal way. And with a transport as point 7 asks for it, the finished program that uses the real service alone had no marker in any of these builds, with the feature or without. So the feature would save compiling, for the price of a second configuration that only tests use. Decision 0027, point 4, prefers a separate package to a feature of a core crate for optional support, too.
- **A small public and documented way in.** Others can reach a hidden module anyway. But it would turn a means for tests into a promise that Spruit has to keep.
- **A public trait for the transports.** Anybody could then attach another source, through an interface made for one.

**Two testing packages for each language,** one of which knows nothing of Event Hubs. The calls that a test uses most name Event Hubs types, such as the one that opens a hub with the program's settings. In Rust, a second crate can add methods to a type of the first only through a trait, which each test would have to import.

**A stream that a test fills item by item,** as part of the package. It can hold what no reader gives, such as a switch without its check. For a handler of events alone, a batch made from a history is enough. The other items come from a simulation, where a reader has given them.
