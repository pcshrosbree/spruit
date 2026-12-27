# 0117. Requests to the outside do not become data with one handler

> *Spruit's tests have to be able to make requests fail, several of them together. One way is to write down each request as a small object, and let one shared handler carry them all out. We tried it for storage and do not take it: in .NET it was clearly harder to change, it cost a little more, and what it gave can be had without it. Instead, one short layer stands around each request. This record keeps the result, so that nobody has to repeat the trial.*

- **Status:** Accepted
- **Date:** 2026-12-27
- **Deciders:** Peter Shrosbree
- **Issue:** none

## Context

**The reader's rules send nothing.** They say what to do next, and a driver does it ([The rules and the driver](../design/reader.md#the-rules-and-the-driver)). For example, the rules for retries say "try again in two seconds", and the driver waits and sends the request.

**Between the two is the place where a test can put a fault.** One outage hits many requests at once: every request to one storage account fails, then all recover. A test for that needs a place that all requests pass, and one source that decides for all of them.

**There were two ways to build that place:**

- **A plain layer.** A short piece of code stands around each request. Before the request goes out, it asks the shared source: go ahead, wait, refuse, or send it and lose the reply.
- **Requests as data.** Each request becomes an object, such as "read this part of this file". One handler takes all of them and carries them out, and a second handler with the faults can stand in front of it. Some languages have this built in, under the name *effect handlers*. C# and Rust do not, so it would be ordinary types.

## Decision

1. **Requests as data with one shared handler are not adopted,** neither for storage, nor for AMQP, nor for tokens.
2. **The plain layer is the way to add faults.** It stands around one try. It is off unless code switches it on, and all layers ask one shared source. It only decides, and cannot supply, change or reorder an answer. The one short wrapper through which the answer passes is code that we have to trust.
3. **Whoever builds the real place that joins a request with the rules measures what faults cost there,** in allocations and in bytes: once without the layer, once with the layer and no source of faults, and once with a source. The trial could not show this cost (below).
4. **None of this is for code that runs for each event.** It is for requests, and for batches at most.

Decisions [0007](0007-connector-interface-stays-internal.md), [0060](0060-the-testing-packages-and-their-reach.md) and [0072](0072-the-storage-library.md) stay as they are. All of this is internal.

## What the trial showed

Both ways were built for storage's requests, in .NET and in Rust, with the same tests and the same three faults. One of the three was kept secret until both versions were finished: each request that an outage had refused then loses the reply to its first try after it. A reader who had built neither version, and did not know which one we preferred, wrote the change for both, in both languages. Somebody else put the four changes in and ran the tests. All four worked as they were. To adopt requests as data, all six points had to hold in both languages.

| Question | Plain layer | Requests as data |
| --- | --- | --- |
| Does it cost nothing without faults? | Not shown | No: more than the plain layer |
| Can faults that belong together be a layer? | Yes | Yes |
| Is it no harder to follow and to change? | .NET: clearly the easier one. Rust: a little easier to change | .NET: **no.** Rust: a little nicer to maintain |
| Does all that is accepted still hold? | Yes, as far as our tests reach | The same |
| Is the layer unable to falsify an answer? | Yes. Whoever decides on the faults cannot, by the types. The wrapper is trusted, and in .NET the types hold it less than in Rust | Not looked at |
| Is it better than the simpler way? | – | **No** |

**The cost of one request,** without a source of faults:

| | Without either | Plain layer | Requests as data |
| --- | --- | --- | --- |
| .NET 10 | 1,312 bytes | 1,472 | 1,512 |
| .NET 11 | 1,280 bytes | 1,440 | 1,480 |
| Rust | 3 allocations, 1,664 bytes | 4, and 1,960 | 4, and 2,194 |

- **"Not shown" for the plain layer means just that.** The first column has no place yet that joins a request with the rules, and any real driver needs one. Nobody measured such a place without the possibility of faults. So we do not know how much of the difference belongs to the faults, and point 3 asks for it.
- **Why the plain layer was easier in .NET:** the secret fault needs a memory for each request. The plain layer is made anew for each request and had a place for it. The shared handler is one object for all requests, and its interface had to change.
- **What requests as data gave can be had without them.** Requests with a name, which a reader liked in Rust, took 12 lines more in the plain version, with no more allocations and slightly fewer bytes. Recording a run and playing it back worked in both .NET versions. For Rust, no recorder was built.
- **The rules can be copied, state and all,** because they send nothing and read no clock. So a test can walk through every outcome of a small part. In Rust, one walked through 5,187 and 13,911 states in 0.2 seconds. Of seven faults put into the rules on purpose, it noticed four, and the ordinary tests noticed all seven. So it adds to them and replaces none. Both versions can have it.

## What the trial does not say

- **Nothing about reading a part of a file.** It is probably the most awkward request, since it has a memory of its own.
- **Nothing about a request's network path.** In both versions, a request names its account and its kind.
- **Nothing about AMQP or tokens.** Neither was tried. Point 1 covers them all the same, because the reasons do not depend on storage. That is a judgement and no result.
- **The two languages were not tried alike.** .NET ran its real storage code against a server on the same machine. In Rust, storage was simulated, since that code did not exist yet.
- **"Easier to change" rests on one reader and one fault.** The secret fault needs a memory for each request, and that is exactly where one shared handler is weak. A fault that needs a request's arguments might have favoured the handler.

## Consequences

- **The layer that the trial built is not taken over as it is.** The real one comes with the code that sends requests.
- **Each new kind of request has to go through the layer.** If one does not, the faults that belong together do not reach it. A simulated service or a server in a test can still make it fail by itself.
- **What the trial's code showed, and the real code has to avoid.** In .NET, the end of a request and its answer stood side by side, so a caller who forgot to look at the end could take an empty answer for a good one. The real code gives one result, which is an answer or a failure. Two more places were seen in reading and not tried: in .NET, a very long delay from the layer can make the timer throw; and in Rust, if a delay ends at the very moment when the time of the try is over, the request can still go out.
- **A fault that cuts off a file's part in its middle** needs more than the layer has now: the decision then has to name a number of bytes.

**When to look again:** if a layer needs the arguments of many kinds of request, or if recording and replaying becomes a need of its own.

## Alternatives considered

- **Requests as data in Rust alone.** There, the two came out close. But the two libraries would be built in two ways, for a small gain.
- **A second try, shaped for the fault that caused the trouble.** It would show nothing, since the fault is known now.
- **A library for effects.** It would be a new dependency for something that ordinary types can do.
