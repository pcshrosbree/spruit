# Roadmap

> *Spruit has a design, and can read one Capture file, from a local disk or from bytes that a program supplies. It has
> no public way yet to read a partition. The work comes in six stages: spikes
> against real Capture files and a real hub, a written specification with golden test data, the
> per-partition reader in .NET and Rust, then groups, merging and coordination, then the
> adapters. The sixth is sending events, with an identifier and a counter in each. It comes before
> the first release. The first three overlap: a part of the reader can be built once the rules that it
> rests on are accepted and have golden data.*

[Spruit](README.md) is a client library for .NET and Rust that will present each Azure Event
Hubs partition as one continuous stream, reading old events from Event Hubs Capture blobs and
recent ones from the hub over AMQP.

Each stage will be tracked as a milestone on GitHub, and each piece of work as an issue. This
page changes by pull request, like the rest of the repository.

## 1. Spikes

Spikes are short experiments against the real service. Each answers questions the design
leaves open, collected in [Platform facts](docs/design/platform-facts.md), the
[reader design](docs/design/reader.md) and the decision records, and its results become
issues, test data or decision records. All four need an Event Hubs namespace; A and B also need
Capture writing to a storage account. A, B and C can share one Standard namespace; B also needs
a Premium namespace for a few hours.

- **A. Capture files.** Read real Capture blobs: the exact formats of `EnqueuedTimeUtc` and
  `Offset`, how non-binary AMQP bodies are serialised, how a blob's name relates to the times of
  its events, whether consecutive blobs can overlap, how a custom name format that does not
  sort by time can be searched, and whether one ranged read of a blob's start yields its first
  record. The libraries that read the files are chosen
  ([decision 0072](docs/decisions/0072-the-storage-library.md)).
- **B. Throughput.** Compare reading a range of events from blobs with reading it from the hub,
  on the Standard and Premium tiers ([Performance](docs/design/performance.md)). On one partition,
  with decoding included, blob reads gave about 1.9 times the events per second of a tuned
  receiver from the official Event Hubs SDK on Premium, and about 25 times on Standard
  ([results](spikes/results/spike-b.md)). This spike was to be the gate: a rule fixed before
  measuring said that a Premium ratio below 2 means stop. The maintainer withdrew that rule after seeing
  the result, and [decision 0034](docs/decisions/0034-spike-b-does-not-decide-whether-to-build.md)
  says why the work goes on.
- **C. Seam behaviour.** What the hub returns for an inclusive start at a position it no longer
  retains; whether management requests take a receiver slot in a consumer group; whether
  sequence numbers skip, as seen in production; and whether enqueued time can go backwards
  within a partition ([Groups and merge](docs/design/groups-and-merge.md)).
- **D. The AMQP libraries.** For .NET, the checks in [decision
  0018](docs/decisions/0018-dotnet-amqp-transport-microsoft-azure-amqp.md), which must be cleared
  before a release contains the .NET live reader. For Rust, the question was how mature
  `fe2o3-amqp` is. Since [decision 0160](docs/decisions/0160-rust-speaks-amqp-itself.md), Spruit has code of its own for
  AMQP there. In [Rust's second run on Azure](spikes/results/rust-second-read-run.md), it received events from a real hub.

The behaviour of the seam check after a forced geo-replication promotion needs a Premium
namespace with geo-replication; it will be tracked as its own issue rather than as part of
these spikes.

**Done when** every question above has an answer on record or an issue that says why it cannot be
answered yet.

## 2. Specification and golden data

Write [`spec/`](spec/README.md) for one partition: the event model, the stream items and the
rules for switching between files and live. Fill [`testdata/`](testdata/README.md) with
Capture blobs, recorded AMQP messages and the item streams both implementations must produce.

**Done when** the specification covers one partition end to end and every rule in it has golden
data.

Stage 3 need not wait for that. A part of the reader can be built once the rules that it rests on
are accepted and have golden data ([decision 0068](docs/decisions/0068-the-reader-is-built-part-by-part.md)).
The first parts, in this order:

1. **The Avro decoder,** by [its own page](spec/capture-file.md) and that page's shared test
   files. Both libraries have its parts.
2. **Reading one Capture file,** from bytes that a program supplies
   ([decision 0039](docs/decisions/0039-a-capture-file-in-memory-and-no-channels-in-the-api.md)) or from a local disk
   ([decision 0080](docs/decisions/0080-a-capture-file-is-read-from-a-local-disk.md)).
   Both libraries have the plain calls for it, and not yet the stream of items.
3. **Reading a partition from its Capture files alone.** Both libraries have an internal reader for
   it ([Where to start](#where-to-start)).

The live reader and the switches between the two sources, in both directions, have rules in
[Stream items](spec/stream-items.md). Some points of these are still open. The [golden data](testdata/live/README.md)
covers live reads, switches from files to live and back, and checks that fail there. It doesn't cover everything yet:
a question to the hub that gets no useful answer after Capture has stalled, and a break after which the hub refuses the place, for example, still need cases.

Rules and golden data for behaviour that neither language has yet may land before the code. When
a rule or a golden case changes, every implementation that already has the behaviour gets the
changes that it needs, in the same pull request.

## 3. The per-partition reader

Built in .NET and Rust side by side, from the same specification and the same golden data
([reader design](docs/design/reader.md)):

- the Avro decoder ([decision 0012](docs/decisions/0012-hand-written-avro-decoder.md));
- event batches, with the memory rules of
  [decision 0036](docs/decisions/0036-who-owns-an-events-memory.md);
- blob listing, indexing and seeking;
- the AMQP transport in each language;
- the hybrid reader: files mode, live mode, the checks at each switch, and noticing a live
  link that has stalled while Capture keeps writing;
- fake sources and a test harness.

**Done when** both kinds of test in [the testing guide](docs/contributing/testing.md) pass:
cross-implementation tests, in which the .NET and Rust readers give the same events, mode
changes and gap items in the same order, and the same end of the stream, from the same inputs;
and differential fidelity tests, in which the same range read from blobs and from the hub gives the same events, as [invariant 8](docs/design/invariants.md) defines it.

**The first release waits for this stage and for [stage 6](#6-an-identifier-and-a-counter-in-each-event).**

**Before the first release that can read from storage or from a hub,** Spruit's telemetry shows three kinds of failure: a
mistake in Spruit that stops a token's renewal or that the program gets no error for, a
failure of the program's retry strategy that the program doesn't hear of, and any other error that gives way to another one when a read ends
(decisions [0132](docs/decisions/0132-when-a-fault-stops-the-fetch-of-a-token.md), [0137](docs/decisions/0137-when-memory-runs-out-or-spruit-makes-a-mistake.md) and [0200](docs/decisions/0200-which-error-ends-a-read-when-several-wait.md)).

**At the first release,** the pages [Why Spruit](docs/design/why-spruit.md) and
[The same tasks with both libraries](docs/design/side-by-side.md) are brought up to date: what is in
place, what changed, and what is still planned. The README then also shows one job done with the
Azure SDK and with Spruit, side by side. The documentation site's home page may show it too.

## 4. Groups, merging and coordination

[The merge rules](spec/merge.md) are specified, with some points still open, and have
[golden data](spec/merge.md#golden-merge-cases). None of this stage is built yet. What is left to build: partition groups,
the merge and its watermarks ([Groups and merge](docs/design/groups-and-merge.md)), and
ownership and checkpoints across instances ([Coordination](docs/design/coordination.md)).

## 5. Adapters

F#, Reactive Extensions (Rx) and Trill, a streaming query engine
([decision 0015](docs/decisions/0015-fsharp-package-priorities.md)). In Rust, the
Arrow adapter ([decision 0036](docs/decisions/0036-who-owns-an-events-memory.md)).

## 6. An identifier and a counter in each event

**This stage comes before the first release.** It has the last number because other pages and
decision records name the stages by number.

Azure gives each event a sequence number, a time and an offset. These alone can't always show
whether an event is missing or came twice. If the sender gives each event an identifier and numbers
its events without holes, a reader can find both.

The stage has three parts. [Decision 0125](docs/decisions/0125-spruit-can-send-events-and-number-them.md)
settles the format, and what a sender has to do:

- **Envelopes** writes and reads the identifier and the counter, in .NET and in Rust. A program can
  use it without the rest of Spruit. If a program sends by itself, Envelopes counts its events
  ([decision 0140](docs/decisions/0140-envelopes-counts-the-events-that-it-writes.md)).
- **A check when reading** reports missing events, and leaves out the repeats that it recognises and
  counts them, in .NET and in Rust.
- **A writer** sends events with these fields. The first release waits for the one in .NET alone,
  which sends through Microsoft's own client. A writer in Rust will send with Spruit's
  own AMQP code ([decision 0195](docs/decisions/0195-a-writer-in-rust-sends-with-spruits-own-amqp-code.md)).

**What the check can't do:** it works only for events that were sent with these fields. It can report a
missing event, but not bring it back. If the newest event is missing, that shows only when a later
one arrives.

[The format](spec/envelopes.md), [the counting](spec/counting.md) and [the check](spec/check.md) are specified,
with [shared test data](testdata/README.md#who-runs-what).
Envelopes reads the fields, numbers the events that a program sends by itself, and makes the fields for
them, in .NET and in Rust. Spruit sends no events yet. A first step of the check is
built inside both packages, and no program can use it yet. The list with which the check is to
leave repeats out is built in both too. So far, only tests call it.

**Done when** Envelopes and the check pass the same tests with the same data in .NET and in Rust, the
writer in .NET passes its own, and a run in Azure has shown that the fields come through Capture
unchanged.

## Later

This work comes after the reader in stage 3.

**Going on past a damaged part of a Capture file.** Today the reader normally delivers the good events before the
damage, and then the read ends with an error
([decision 0070](docs/decisions/0070-a-file-that-cannot-be-read-ends-the-read.md)). For damage found in the
middle of reading a partition, an option is planned that a program can turn on. The read would then report
the damage as an item in the stream and go on. It could continue with the next file or, if the read may use
the hub and the hub still has the events, from the hub. Without the option, the read would still end with
an error.

How this works isn't decided. Open points are where the read goes on, and what a checkpoint says once
events have been left out.

## Where to start

This is what exists in each language today:

| Part | .NET | Rust |
| --- | --- | --- |
| Read one Capture file | a program can use it | a program can use it |
| Read the identifier and the number that a sender gave an event | a program can use it | a program can use it |
| Make these fields for an event, or refuse it | a program can use it | a program can use it |
| Count the events that a program sends to one partition | a program can use it | a program can use it |
| Read a partition's Capture files one after the other, from memory | built, not yet exposed | built, not yet exposed |
| Ask storage for one page of the list of files | built, not yet exposed | built, not yet exposed |
| Ask storage for the whole list, page after page | built, not yet exposed | built, not yet exposed |
| Ask storage for one part of a file | built, not yet exposed | built, not yet exposed |
| Read one Capture file from storage | built, not yet exposed: part by part | built, not yet exposed: part by part |
| Read a partition's Capture files from storage, one after the other, from the earliest event | built, not yet exposed | built, not yet exposed |
| Begin a read of a partition's files from storage at a sequence number, at a time, at or behind an offset, behind the newest event in the files, or at a checkpoint | built, not yet exposed | built, not yet exposed |
| Sign in to storage before a request | built, not yet exposed | built, not yet exposed |
| Get a new token for storage before the old one runs out | built, not yet exposed | built, not yet exposed |
| Try a request to storage again, with waits and a time limit | built, not yet exposed | built, not yet exposed |
| Tell by the names which files belong to a partition | built, not yet exposed | built, not yet exposed |
| Leave real folders out of the list of files | built, not yet exposed | built, not yet exposed |
| Make an event from the bytes of a live message | built, not yet exposed | built, not yet exposed |
| Read the hub's answer on how far a partition goes | built, not yet exposed | built, not yet exposed |
| Ask the hub that question, over HTTPS | built, not yet exposed | built, not yet exposed |
| Open an encrypted connection to a hub | built, not yet exposed | built, not yet exposed |
| Open an AMQP connection on it, and notice when it breaks or falls silent | built, not yet exposed | built, not yet exposed |
| Hand the hub a token on it, and hear whether the hub takes it | built, not yet exposed | built, not yet exposed |
| Get the token for a hub from your credential, and try to renew it before it runs out | built, not yet exposed | built, not yet exposed |
| Receive the messages of one partition from a hub | built, not yet exposed | built, not yet exposed |
| Read one partition from a hub, as events and gap items, up to the first failure | built, not yet exposed | built, not yet exposed |
| Try to open the hub again after a break, and check where to go on | built, not yet exposed | built, not yet exposed |
| Go on from the files to the hub in one stream, once the files have run out | built, not yet exposed | built, not yet exposed |
| Give a checkpoint with each batch of events | built, not yet exposed | built, not yet exposed |
| Say before the first event where a later read would begin | built, not yet exposed | built, not yet exposed |
| Look for new files as long as the hub can't take over | built, not yet exposed | built, not yet exposed |
| Go back from the hub to the files, if the hub no longer has the read's last event | built, not yet exposed | built, not yet exposed; not at a jump in the numbers yet |

**Built, not yet exposed** means: the code is in the libraries, with tests. There is no public API for it yet.

**A program can read one Capture file,** in .NET and in Rust: from a local disk, one block at a time, or from
its bytes.

**Inside both libraries, there is a reader of a partition's Capture files.** It passes the
shared [partition cases](testdata/partition/README.md), which cover each kind of start and resume. In .NET, only the
reader from storage runs the cases in which storage refuses a file, or cannot establish the length of its listed version. No
program can call it yet. It gets a list of files, each either whole in memory or marked with the
reason why its bytes cannot be had, and the read ends with that list. By itself, it asks no storage for files.

**In .NET, the same rules also read a partition's files from storage,** to the end of the list. The read can begin at the earliest event, at a sequence number, at a time, at or behind an offset, behind the newest event in the files, or at a checkpoint. If a checkpoint names an event, it says whether to resume at that event or right behind it. Inside the library, each batch of events gives a checkpoint, from which a later read can go on. Before its first event, a read can say where a later one would begin. Both have met only our own tests. Spruit lists the files, and then gets
one part of one file at a time. Our tests read the same files with it, from a server of our own, and with the reader from memory, and compare the two. In [one run on Azure](spikes/results/first-read-run.md), with one small hub, it gave the events of two partitions' files, each once and in order.
Reading ahead is still missing.

**A second reader in .NET goes on from the files to the hub, in one stream.** When the files have run out, it lists them again, and reads the new ones that come after the last file with an event. If they bring no event, it normally looks in the hub for the last event of the files. Once it finds it there, the read goes live. Otherwise it normally stays in the files for now, and lists them again from time to time. If the look brings nothing in time, and a receiver is open at that moment, the reader asks the hub for its newest event. A later one than the files have shows that the hub is ahead ([decision 0192](docs/decisions/0192-the-reader-asks-the-hub-if-a-check-brings-nothing.md)). If the check itself finds another event under the last event's sequence number, the reader reports the disagreement once with a gap item, and normally stays in the files.

If the hub is known to be ahead, and no file brings an event for a set time, the reader normally lists the files once more. If they still bring no event, Capture counts as stalled, and the reader opens the hub to go live ([decision 0187](docs/decisions/0187-before-a-switch-after-a-stall-calls-events-lost.md)). If the hub no longer has the last event of the files, the read normally goes live all the same, and a gap item says that events may be missing. If the hub brings nothing, the reader asks it for its newest event. If that is a later one, the reader opens a second receiver. If that one brings nothing either, the gap item names no next event. Without a useful answer, the read waits. If a new file brings an event before the switch is settled, the read normally goes on in the files. If a disagreement over an event is still unresolved when the switch is settled, the read ends with an error. If the hub isn't known to be ahead, but stays out of reach for the whole set time, the reader can't tell whether the partition is only quiet. Then too, it lists the files once more, and if they bring no event, it takes Capture for stalled. It tries to open the hub, and goes on looking for files meanwhile. If no file brings an event and the tries run out, the read ends with an error.

**This read can start at the earliest event, at a sequence number, at a time, at or after an offset, at the newest event, or from a checkpoint.** At the earliest event, it begins in the hub if no file has an event. Otherwise, the reader compares the first events of both sources before its first item. If the hub begins with an older event than the files, the read is live from the start. If the two don't fit together, or the hub gives no event in time, the read ends with an error. If the hub can't be read, the read ends with an error, as a rule after further tries.

At a sequence number, the read begins with the event of that number if the files have it. If they lack it, the reader asks the hub how far the partition goes, and normally begins with the event that comes first from that number on, in the files or in the hub. If the first events of the two don't fit together, the read ends with an error. If the hub's answers still fall short of the last event of the files that the reader has in hand when the answer time runs out, the read ends with an error. At the newest event, the reader skips the files and begins right after the newest event that the hub reports.

At a time, the read normally begins with the first event of that time or later, whether a file or the hub has it. The reader looks in the files first. If they hold an event of that time or later, and the last event that the reader passed over there has the number right before it, the read begins in the files, and the hub isn't asked. Otherwise, the reader asks the hub how far the partition goes, and looks there too if it can hold an earlier event of the read. If the reader finds that events of the read can have gone in front of the first one, a gap item says so first, but some such losses stay unnoticed ([known limitations](docs/design/known-limitations.md#retention-is-not-an-exact-age)). If files and hub don't fit together, or the hub gives no useful answer in time, the read ends with an error.

At or after an offset, the reader lists the files, and then normally looks for the event in the hub first. Some offsets can't be written into a request to the hub, and for those it looks in the files alone. It doesn't recognise yet when an offset is too large for one. If the hub's first event comes in time and matches the start, the read is normally live from there on. If the hub refuses the offset or gives another event first, or if an open receiver gives none in time, the reader normally looks for the offset in the files. If it finds the event there, it can begin in the files, and go on to the hub later. If neither source gives it, the read ends with an error. This start still has limits. If the hub can't be reached, or if the reader doesn't take its refusal for one of the offset, the read ends with an error, and the files aren't searched. And if a read is to begin after the last event of the files, and the hub doesn't have that event, it ends with an error too, and doesn't wait for the next one.

From a checkpoint that names an event, the reader looks for that event in the files first. If they hold it, the read begins there. If they don't, it normally looks in the hub. If the hub doesn't bring it either, the read normally goes on with the earliest later event that the two have shown, as a rule behind a gap item, or waits if neither has shown one yet. If the two don't fit together, the read normally ends with an error. So it does, as a rule, if the hub refuses the read, or if a file that could hold the event can't be read and the hub doesn't bring it. The option to go past such files is still missing.

In the same run, this reader went from 30 files into the hub without a reported error, and gave 12,432 events, each once and in order. At that commit, it listed the files only once. Looking for new files, and what follows if the check at the switch fails, have met only our own tests.

**In Rust, a read of a partition gets its files from storage, too,** by itself or with the hub behind them. It can begin at the same places as in .NET. A read of stored files alone goes on looking for its start after a failed request, where the rules allow it. In a read of files and hub, the first failed request that leaves this search without a byte it needs ends the read with that error. But if storage refuses the program the right to read a file, that counts in both reads as a fault of this file alone, and the search goes on without it where the rules allow it. A read of files and hub needs no list of files to start at the newest event. Otherwise, Spruit needs the whole list of files before the first event. When a file's turn comes, it asks for that file in parts of at most 4 MiB, as it needs the bytes. So it need not hold the whole file in memory, and events can come out while later parts are still to come. If an answer with a part breaks off, the next try goes on at the first byte that does not count yet. If a request
for a part fails for good, the events that are due from the bytes that came still come out, and then the read normally ends with an error. So it does, on a 32-bit system, at a file of 4 GiB or more. If the list names a file without a length, Spruit takes the length from storage's own answer about that file. The read normally ends with an error when it gets to the file if that answer gives no usable length either, if the file is empty or has changed, or if the list says 0 and the answer more. The list can have any number of pages. But the read ends with an error if Spruit notices that they lead round in a circle ([decision 0135](docs/decisions/0135-how-far-spruit-goes-to-notice-a-list-of-files-that-goes-back.md)). So it does if the list has more than 10,000,000 names of the partition's files, if the extra numbers that can follow the name format in these names have more than 200,000,000 digits together, or if the ETags of these files have more than 400,000,000 characters together (decisions [0111](docs/decisions/0111-when-storage-gives-wrong-answers-or-lists-without-an-end.md) and [0130](docs/decisions/0130-more-exact-rules-for-reading-files-from-storage.md)).
Only a build with a special compiler flag, for the project's own trial runs, has a way in to it, and only for a read from the earliest event. In [one run on Azure](spikes/results/rust-first-read-run.md), an earlier version gave the events of two partitions' files, each once and in order. The other starts have met only our own tests.

**Both libraries have these parts too:** signing in to storage, asking it for one page of the list of files,
the rules for trying a request again, those for file names, those for telling a folder from a file, making an event from the
bytes of a live message, and reading the hub's answer to the question how far a partition goes. Both can also send that question, over HTTPS. In both, a read from the hub normally asks it for a start at a sequence number, at a time or behind the newest event, at a jump in the numbers, after a silence, and after a break if nothing comes. If a question at a start gets no useful answer, and another try can help, both normally ask again until the answer time is over.
.NET can also open an encrypted connection to a hub. It checks the
hub's certificate, speaks AMQP on that connection, gets a token from the program's credential, hands it to the hub there, and
renews it in time. It opens a receiver for one partition at a given place, and gives events and gap items from there on. A read can begin at the earliest event, behind the newest one, at a time, or at or behind a sequence number, an event or an offset. In [.NET's first run on Azure](spikes/results/first-read-run.md), it read a partition from the beginning, and again from behind a given event.

**If the connection breaks, .NET tries to open the hub again.** Before the read has its first event, it keeps the place of its start, also if it began at the newest event. If it has reported only events that it can't read by then, it opens the hub at the newest of them instead, unless the start itself names an event ([decision 0171](docs/decisions/0171-where-the-hub-is-opened-again-behind-an-unreadable-event.md)). Once the read has given out an event, or has found the event that it resumes behind (a checkpoint's, an offset's, or the last one of the files), it opens the hub there again, and what the hub gives has to match by number, time and offset. If the hub has removed that event meanwhile and gives a later one first, the read normally goes on, with a gap item that says that events may be missing. If the hub gives something else there, or refuses the place, the read normally ends with an error. If nothing comes, the reader asks the hub for its newest event. If that is the read's last one, the reader takes the partition as quiet, and the read goes on. If it is a later one, the read normally goes on behind a gap item. Without a useful answer, the reader tries again. If no try helps in time, the read ends with an error, and at once if only a person can mend the failure. If a gap item covers the break already, the read's last event need not come again, and the read needs no such answer. If a read goes on from a checkpoint's event, and the connection breaks before the hub has given anything, the reader normally asks too if nothing comes. All this came after the run on Azure, and has met only the hub of our own tests.

**If the numbers jump in a live read, .NET normally asks the hub whether it has removed events there,** before the next event comes out. If the hub no longer has the reader's place, or no answer helps, and the read goes on, a gap item normally comes first ([decision 0163](docs/decisions/0163-events-that-the-hub-removes-under-a-live-read.md)).

**If a live read hears nothing for a while, both libraries normally ask the hub for its newest event** ([decision 0166](docs/decisions/0166-when-a-live-read-hears-nothing.md)). By default, that is after one minute and a share of up to half a minute. If the hub names a later event than the read's last one, the reader normally opens the hub again at its place. If nothing comes there within a set time, a gap item normally says that events may be missing, and the read goes on. That one item covers everything up to the next event. Some losses still pass without a sign ([known limitations](docs/design/known-limitations.md#retention-is-not-an-exact-age)).

**If the hub no longer has the last event of a live read, .NET's read of files and hub can go back to the files** ([decision 0186](docs/decisions/0186-the-look-into-the-files-at-a-lost-place.md)). It normally looks there once it has found, after a break, a jump in the numbers or a silence, that this event seems to be gone, or once the hub has refused the place. If the read has given no event from the hub since it came from the files, it normally goes back only if they hold something new that it can go on with. If the files can go on without going past the hub's next event, the read normally goes back to them, and later goes live again. If they hold its last event, that normally needs no gap item. If they hold it, but would then go past the hub's next event, the read normally stays live, and a gap item comes unless an earlier one covers the break ([decision 0194](docs/decisions/0194-the-hubs-next-event-can-come-before-the-one-in-the-files.md)). But if that event of the hub is more than ten seconds later than the files' next one, or its time or offset can't be used, the read normally goes to the files all the same. If they then pass the hub's event without giving it, a gap item normally says so. If they can't go on, the read normally does what a read of the hub alone does. If files and hub contradict each other, it normally ends with an error. This has met only our own tests. Silence alone doesn't make the reader look into the files yet. Rust's read of files and hub does less so far. It looks into the files only if it has opened the hub again, after a break or a silence, and the new receiver brings a later event that shows that the last one is gone. The hub must have given this read that last event before. A jump in the numbers on an open link doesn't make it look yet. It goes back only if the files hold its last event, and if the hub gave that event and its next one with the same epoch, a number that the hub puts on its live events. Otherwise it normally stays live behind a gap item, also if files and hub contradict each other. If the hub's first event has another epoch when the read comes back to the hub, or none, the read ends with an error. This too has met only our own tests.

**Rust has a reader of one partition from a hub, one that goes on from the files to the hub, and the receiver under them,** which connects to a hub, signs in and renews its token. In our tests, that receiver talks to a hub in memory that speaks AMQP. In [Rust's first run on Azure](spikes/results/rust-first-read-run.md), it met a real one, and no receiver opened: that hub said that it settles its messages by itself, and Spruit refused that. The library has been changed since. In [Rust's second run](spikes/results/rust-second-read-run.md), an earlier version of these readers read a partition from the hub alone, and from its files on into the hub. In a separate read of another partition, the one from the hub alone went on past the end of its first token. What has come since has met only our own tests. The first reader can begin at the earliest event, at a sequence number, at a time, at or behind an offset, behind the newest event, or at or behind a given event. At an offset, it checks only the first event that the hub gives there. If the offset of that event doesn't match, or its sequence number if the start includes one, the read ends with an error. So it does if no event comes in time, or if the hub refuses the offset or can't be asked for it. The second can begin at the earliest event, at a sequence number, at a time, at or after an offset, at the newest event, or from a checkpoint that names an event. At the newest event, it begins in the hub, right behind the event that the hub names as its newest one, without listing the files first. At any other start, it gets its files from storage, one after the other and part by part. If the read begins in the files, it lists them again from time to time once they have run out. It reads the new ones that come behind the file with its last event, one after the other. From time to time, it also checks whether the hub has the last event of the files. If it does, the read normally goes live behind it. On a return to the hub, the check of the epoch above has to pass too. If a check finds a later event instead, the reader normally waits until the files have reached that event before it checks again. If a check brings nothing in time, and a receiver is open at that moment, the reader asks the hub for its newest event, as .NET's does ([decision 0192](docs/decisions/0192-the-reader-asks-the-hub-if-a-check-brings-nothing.md)). If the hub is known to be ahead, and no file brings an event for a set time, the reader lists the files once more. If they still bring no event, Capture counts as stalled, and the reader opens the hub to go live ([decision 0187](docs/decisions/0187-before-a-switch-after-a-stall-calls-events-lost.md)). If the hub no longer has the last event of the files, the read normally goes live all the same, and a gap item says that events may be missing. If the hub brings nothing, the reader asks it for its newest event. If that is a later one, the reader opens a second receiver. If that one brings nothing either, the gap item names no next event. Without a useful answer, the read waits. If a new file brings an event before the switch is settled, the read goes on in the files. If the files go past an event of the hub that the reader remembers, and that no gap item covers, a gap item normally comes first, and the read goes on ([decision 0191](docs/decisions/0191-more-events-are-remembered.md)). If the hub isn't known to be ahead and stays out of reach for that time, the reader goes on looking for files while it tries to open the hub. If no file brings an event and the tries run out, the read ends with an error. At the earliest event, it also ends with an error if the hub gives no event in time for the first comparison. At a sequence number or a time, the read also ends with an error if the hub may hold an event of the read before the first one that the files hold, and gives no event of the read in time. At a checkpoint, the read can then go on in the files or wait in the hub. At an offset, the reader normally asks the hub first. If the hub's first event there is the one that is meant, the reader normally looks for it in the files too. If they hold it, the read normally begins in the files. If the search completes without finding it, the read goes on in the hub. If a request that the search needs fails for good, the read ends with that error. If storage refuses the program the right to read a file, the read ends only if that file can hold the event. If the hub gives another event first, refuses the offset, or can't be asked for it, or if an open receiver gives none in time, the reader normally looks for the offset in the files. If neither source gives the event, the read ends with an error. If the hub can't be reached in time, the read ends with an error too, and the files aren't searched. An event or a file that can't be read can also end this start with an error. If the connection breaks, both try to open the hub again. If a read has reported only events that it can't read by then, it opens the hub at the newest of them, unless it began at or behind an offset or a given event. Once a read has given out an event, it looks in the hub for the last one. If the hub gives it again, its number, time and offset have to match. If that event has gone, the newest one behind it that was reported as unreadable can still show that the place is right. If the hub gives a later event than these first, the read normally goes on with a gap item that says that events may be missing, or, in a read of files and hub, goes back to the files as described above. If the hub has another event under the number of one of these, or refuses the place, the read ends with an error. If nothing comes within a set time, and the read has an event to look for, they normally ask the hub for its newest event. If that is the last one that the reader has got, readable or not, the read goes on. If it is a later one, the read goes on, normally behind a gap item. Without a useful answer, they normally try again, as long as the retry strategy and the limit of time allow it. At a jump in the numbers, both normally ask the hub what it still holds, as .NET's do. If no answer helps and the read goes on, a gap item comes first. The question goes out over HTTPS. So far, only our own tests have shown it at work, and no run on a real hub has.

**Next in Rust is a read of files and hub that goes on looking for its start at a sequence number after a failed request,** where the rules allow it. At a checkpoint, this comes later. Before their first event, the internal readers of both libraries can say where a later read would begin ([decision 0197](docs/decisions/0197-the-checkpoint-in-front-of-the-first-event.md)). After the last event of each batch, all of them can give a checkpoint, and a later read can go on from it. None can be stored yet. Before a release that can read from a hub, both libraries get the rules for how a live read goes on after a failover to another region.

What the partition cases leave out is listed on their page. The AMQP messages in `testdata/live/` are made up. The first
59 recorded ones are in [`testdata/pairs/`](testdata/pairs/README.md), and more are to come ([#19](https://github.com/pcshrosbree/spruit/issues/19)).

The spikes go on beside it. What they have still to find out decides open points of the rules for the live
reader, and for finding a time in the Capture files.

[CONTRIBUTING.md](CONTRIBUTING.md) says how to set up and how changes are made.
