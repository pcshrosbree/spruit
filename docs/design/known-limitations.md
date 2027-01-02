# Known limitations and platform issues

> *This page lists the Event Hubs and Capture behaviours that the project's experiments against the real service observed, and that limit what Spruit can deliver, with what Spruit's design proposes for each. The first is the Capture stall: in the experiments, one value of each of three AMQP types stopped Capture for its partition, although the hub had accepted the event that held it. The page offers no workaround.*

> **Status:** as of 1 January 2027. Spruit has no public way yet to read a partition, so "What Spruit
> does" describes the design. Where that rule is in a decision record that is still Proposed,
> the entry says so.

Each entry has the same five parts: what triggers it, what happens and what does not, what Spruit
does, its status, and the evidence. The observations were made in December 2026,
in the experiments (spikes) described in [spike A's results](../../spikes/results/spike-a.md) and
[spike C's results](../../spikes/results/spike-c.md), all on one namespace; in
[spike D](../../spikes/results/spike-d.md), the
[capture files run](../../spikes/results/capture-files-run.md) and the
[Data Lake run](../../spikes/results/data-lake-run.md), each in a deployment of its own; and in the runs that
[decision 0019](../decisions/0019-event-fidelity-across-capture-and-the-hub.md) records. They are
observations, not documented behaviour or bounds. The entry on compacted hubs rests on Microsoft's page alone, the one on the archive tier mostly on Microsoft's pages, and the one on two histories on a page of Microsoft's and two runs. All three say so. Where two sources give different figures, the
entry gives the later one, with its date. The facts that Microsoft documents are on
[Platform facts](platform-facts.md).

## The Capture stall

**What triggers it.** In the experiments, a value of each of these three AMQP types stopped Capture for its
partition:

- a `decimal32`;
- a `decimal64`;
- a character outside the basic plane: one whose code point is above U+FFFF.

Whether other values of these types do the same is not known. One value of each type was probed in each
of two places:

- **As an application property,** on 18 December 2026: a `decimal32` and a `decimal64`, both
  12.5, and the character U+1F600, each sent once, alone on a partition that Capture wrote every
  60 seconds. A `decimal32` property was sent again on 20 December, to two fresh hubs.
- **As the message body,** an AMQP value section, on 20 December: each of the three, sent once,
  alone on a partition. A string and a `long` sent as the value body were stored.

The bytes sent were valid AMQP 1.0. Sent as message annotations, the same three values failed to
send on 18 December; the reason was not recorded. On 21 December they were refused, with `amqp:invalid-field` for the
two decimals and `amqp:decode-error` for the character. The character U+00E9, which is inside the basic plane, was
stored as a string, as a property and as an annotation.

**What happens, and what does not.**

- The hub accepted each event that held such a value, whether the value was an application
  property or the message body.
- Capture then wrote nothing more for that partition, not even an empty file. The hub's other
  partitions went on being captured.
- The three property probes of 18 December were watched for about 7 minutes. On another hub, a
  partition received a burst of probes that held all three values that day. Later ordinary
  events, which the hub accepted, did not restart Capture. At a check on 21 December 2026, about
  63 hours on, Capture had written no new blob for that partition. Nothing was tried to restart
  it.
- No stall ended by itself while it was watched. On 20 December, Capture wrote no file for a
  stalled partition until Capture was turned off, or until the run ended.
- Turning Capture off and on ended both stalls that a `decimal32` application property had
  caused, on 20 December 2026. Capture can be turned off and on only for a whole hub. It resumed
  at the first event after it was turned back on, on every partition. This was not tried on the
  stalls that a message body caused.
- That left holes, which Capture had not filled by the end of the run:
  - On the stalled partition, the files lack every event from the start of the window that
    held the stalled event until Capture resumed. On one hub that was 45 events. They included
    an ordinary event sent about 15 seconds before the event that stopped Capture.
  - On the hub's other partitions with traffic, the files lack the events sent while Capture was off.
- In the files, a hole shows only as windows with no file and a jump in sequence numbers. Spruit's reader will yield a gap item
  there, if it reads events on both sides ([decision 0071](../decisions/0071-a-step-between-two-files-is-a-possible-gap.md)).
- While a stall lasts, a replay from the blobs ends before the event that stopped Capture. On
  one hub, the stalled partition's missing events were still in the hub when Capture resumed.
  Once they expire from the hub, neither source can supply them.
- Whether Capture reported an error anywhere was not recorded.

**What Spruit does.** Under point 15 of
[decision 0019](../decisions/0019-event-fidelity-across-capture-and-the-hub.md), the reader is designed to notice a stall and read live:

- While it waits for the next blob, the reader asks the hub for the partition's newest sequence
  number. If it looks for its place in the hub meanwhile, it asks each time that this brings nothing in time, if a receiver is open at that moment ([decision 0192](../decisions/0192-the-reader-asks-the-hub-if-a-check-brings-nothing.md)). (A files-only read asks for that number only if the program allows it, and does without an answer. For it, only an event within the requested read counts here, and one later than its reference if it has one.) Capture counts as stalled when, for a configured time, the hub has held a later
  event than the files and no blob has brought one. If none of the files holds an event, that counts too:
  any event in the hub is later.
- The reader then tries to read live, whatever lag the consumer accepts, and emits a warning and a
  telemetry count. A files-only read ([decision 0053](../decisions/0053-which-source-a-read-uses.md))
  does not go live: it yields a gap item, and goes on waiting for files. The following points on switching are not
  about such a read.
- When it has a reference, its last delivered event or, after a resume, the checkpoint, it opens
  the receiver at the reference, inclusive, and checks the overlap
  ([invariant 4](invariants.md)). If the stream has already yielded an event, it also emits a
  mode-change item once the check has an outcome, unless the hub disagrees (below). If the overlap holds, there is no gap item, unless only the offset differs ([decision 0098](../decisions/0098-when-only-the-offset-differs.md)).
- If the reader cannot establish the overlap because a later event comes first or every later event seems to have expired, and the hub does not disagree, it emits a gap item, after the mode-change item if there
  is one, with the bounds it knows ([invariant 7](invariants.md)). If every later event seems to have
  expired, it emits the gap item then, with the reference as its lower bound and an unknown upper
  bound; it does not wait for an event to bound it. The item's reason is `live-position-missing`. To
  tell that case from a check still pending, the reader asks the hub for its newest event, and opens a second receiver if that is a later one. Without a useful answer, it waits ([decision 0187](../decisions/0187-before-a-switch-after-a-stall-calls-events-lost.md)).
- If Capture goes on just then, the reader stays in the files, and remembers the event of the hub that it has met. After several such tries, it keeps two of these events: the lowest that is still to come, and the one with the highest number. Of the events that the hub has only named, it keeps two in the same way. If a file lacks another one in the middle, no gap item says so. *For example,* the hub names 6, 8 and 9, and one file holds 4, 5, 6, 7 and 9: nothing tells of 8 ([decision 0187](../decisions/0187-before-a-switch-after-a-stall-calls-events-lost.md)).
- If the check finds another event under the reference's number in the hub, or did so earlier and the switch is settled without finding the reference there, the read ends with an error, and there is no mode change. A gap item comes before the error only if this was not reported yet ([decision 0062](../decisions/0062-another-event-under-the-same-number.md)).
- A new reader that starts at the earliest event, when none of the files holds an event, starts at
  the hub's earliest event and emits no gap item.
- It returns to the files only once a blob holds the last delivered event
  ([invariant 5](invariants.md)), unless the hub has lost the read's place meanwhile ([decision 0186](../decisions/0186-the-look-into-the-files-at-a-lost-place.md)). A hole that begins after that event gives a gap item when the reader comes to the next blob with events ([decision 0071](../decisions/0071-a-step-between-two-files-is-a-possible-gap.md)).
- Until a stall is noticed, the partition delivers nothing.
- Point 5 of the same decision makes the three types unsupported. The live reader drops such a
  value, with a "dropped" indicator, from application properties and from the message
  annotations that point 6 passes to point 5. A message body that holds one is delivered live
  as its bytes as received: the encoded AMQP value section.
- Some details of how the reader detects a stall are open, such as the default time, and when it asks the
  hub if it makes no check there, in [issue #40](https://github.com/pcshrosbree/spruit/issues/40).

**Why Spruit does not repair Capture.** Spruit notices a stall and reads live. It does not restart Capture or fill holes in
what Capture has written: that is a choice, because the fault is the service's, and so is the repair. Capture can be turned off and on only for
a whole hub. In the runs, that ended the stalls it was tried on, but left holes in what Capture had written, on the hub's other partitions
with traffic too. The "not known" list below gives the limits of what was observed; no further runs are planned
([#40](https://github.com/pcshrosbree/spruit/issues/40)).

**Status.** Reported to Microsoft. No fix is recorded. Not known:

- whether a stall ever ends by itself, or ends when the hub drops the stalled event. On the one
  hub where the stalled event left the hub, it left around the time Capture was turned off, and
  the experiment could not establish whether expiry alone would have ended the stall;
- what turning Capture off and on does after a stall that a message body caused;
- whether other values of the three types do the same;
- where between U+00E9 and U+1F600 the boundary lies;
- whether the hub refused the three annotation sends.

**Evidence.** [Decision 0019](../decisions/0019-event-fidelity-across-capture-and-the-hub.md): its
Context ("Three values stopped Capture" and "What ended a stall") and its point 15.
[Spike A, values that stopped Capture](../../spikes/results/spike-a.md#values-that-stopped-capture),
which covers 18 December only. [Issue #40](https://github.com/pcshrosbree/spruit/issues/40), with
its [comment on the 20 December run](https://github.com/pcshrosbree/spruit/issues/40#issuecomment-7909287950).

## Values Capture changes, replaces or leaves out

**What triggers it.** Some application properties and message annotations, message and
correlation ids, and some parts of a message. The hub accepted every one of these sends.

**What happens, and what does not.**

- **The type is lost and the value kept:** integers of 8, 16 and 32 bits, unsigned 64-bit values
  up to the signed maximum, booleans, floats, a character of the basic plane, a UUID, timestamps and a symbol. A boolean becomes the `long` 1 or 0. A float becomes a
  `double`: 0.1 reads 0.10000000149011612.
- **The value is replaced by an error text:** a `decimal128`, a list, a map and an array, as
  application properties and as message annotations, and described types, three as application
  properties and one as an annotation. Each became a string that ends in a space and `cannot be converted to an Avro type`.
  The array came from one client. AMQP does not allow a list, a map or an array as an
  application property value, so those sends show only what happens when a client sends one
  anyway. A sender's own string with that ending is stored unchanged.
- **The value wraps:** each unsigned 64-bit value probed above the signed maximum became a
  negative `long`: 2^63 + 5, 2^63 and 2^64 − 1 as application properties, and 2^63 and 2^64 − 1
  as annotations. The probes of 18 December added all but 2^63 + 5.
- **The value is clamped:** a timestamp after year 9999 is stored as the string
  `9999-12-31T23:59:59.9999999`, and one before year 1 as `0001-01-01T00:00:00.0000000`, both with
  no `Z`. Two values after year 9999 and one before year 1 were sent, as properties and as
  annotations, and every event was stored.
- **A timestamp annotation out of range can also change on its way to a live reader:** the one before year 1
  arrived as the first millisecond of year 1, and 1 January 100000 as 1 January 10000.
- **Ids:** message and correlation ids are stored as strings, whatever type was sent. The stored
  form does not show the type: empty bytes and an empty string both became an empty string.
- **Not stored:** a null annotation, which leaves no entry for its key; the message header, the
  footer, delivery annotations and the hub's `x-opt-sequence-number-epoch` annotation.
- Capture never left a whole event out and carried on, in 91 probes.
- A replaced value leaves only the error text in the file. A changed type and a wrapped value
  leave no sign, and a clamped value leaves only its missing `Z`. The type that was sent cannot
  be recovered from the file.

**What Spruit is to do,** under [decision 0019](../decisions/0019-event-fidelity-across-capture-and-the-hub.md):

- For the storage mappings that the decision's promise covers, an event read from either source is to give the same
  common view, apart from its origin flag and the one exception below. The reader converts live
  values to Capture's form, and message and correlation ids on live events to Capture's string
  form.
- It drops the values it can recognise as changed. From live events: a `decimal128`, a described
  type, a list, a map, an array, an unsigned value above the signed maximum, and a timestamp after
  year 9999. From both sources: a string that ends in a space and `cannot be converted to an Avro
  type`, and a string equal to `9999-12-31T23:59:59.9999999`. In an application property, a
  timestamp before year 1 and its stored text are dropped too. The reader cannot tell a sender's own
  string with one of these texts from Capture's, so it treats both alike.
- A timestamp before year 1 in a sender's annotation, or in a creation or expiry time, becomes the
  first millisecond of year 1 from both sources, without the "dropped" indicator. A sender's own
  string or symbol with exactly the stored text gains the `Z` in an annotation, and in the string
  fields of the properties section, ids included. An annotation named like a field is still left out
  if the real field is set, and dropped if its value does not fit the field's type. A live reader
  cannot tell such an annotation from one that was sent with that value.
- An AMQP value body is stored as its encoded section. Plain data can hold the same bytes, and nothing in the files
  tells the two apart, so the common view does not say which it was ([EVENT-7](../../spec/event-model.md#body)).
- It reports the drops: decoding an event's properties gives a "dropped" indicator, the reader
  warns for the first values it drops, up to a cap, and telemetry counts drops by kind for the
  properties it decodes.
- It cannot catch a wrapped unsigned value in the files. Among the application properties, and
  the annotations the reader keeps, that value is delivered from the files as the negative
  `long`, while the live reader drops it. It is the one known case where the common view depends
  on the source. A message or correlation id is not affected: an unsigned id is delivered as its
  decimal digits, above the signed maximum too.
- An optional native view, off by default, carries what the hub delivered on live events. An
  event read from the files has none.
- **For an event sent through Kafka's endpoint with a key,** Capture stored the key's bytes and not the partition key that a live
  reader gets, in all seven such events measured. Spruit takes the partition key from the key's bytes in both cases, and leaves it out if they are not valid UTF-8
  ([EVENT-17](../../spec/event-model.md#fields)).
- **Of a Kafka header that an event repeats,** the hub passed on only the last value, live over AMQP and to Capture, in the one event measured. Spruit cannot tell that there was another.

**Status.** The .NET SDK's maintainers closed the report,
[azure-sdk-for-net#65782](https://github.com/Azure/azure-sdk-for-net/issues/65782): Capture's
serialization is the service's, and they pointed to Azure support and Microsoft Q&A. The question
is on [Microsoft Q&A](https://learn.microsoft.com/en-us/answers/questions/6107958/is-event-hubs-capture-expected-to-replace-some-app).
The replaced and wrapped values are reported to Microsoft. No fix is recorded. Capture can change
what it stores without changing the schema, and a blob does not say which behaviour wrote it. Not
known:

- what Capture stores for a creation or expiry time before year 1;
- how events sent through the Kafka endpoint, or over HTTPS, behave beyond the eleven measured, ten and one, in [one run](../../spikes/results/kafka-run.md) on one Standard namespace;
- whether other values of the kinds probed behave in the same way. The probes cover selected values of each kind.

**Evidence.** [Spike A, what Capture stores](../../spikes/results/spike-a.md#what-capture-stores);
[Fidelity run](../../spikes/results/fidelity-run.md);
[Spike D, raw-section mode](../../spikes/results/spike-d.md#raw-section-mode);
[decision 0019](../decisions/0019-event-fidelity-across-capture-and-the-hub.md), its Context table,
points 5 to 9, and "Outcome of the acceptance gate"; [Platform facts, observed in the spikes](platform-facts.md#observed-in-the-spikes).

## A start at an expired position

**What triggers it.** A receiver asked to start, inclusively, at a sequence number, an offset or
an enqueued time older than the oldest event the hub retains. Measured with the Python SDK
(`azure-eventhub` 5.15.1), in one run, on one hub with 1-hour retention.

**What happens, and what does not.**

- In each case, the receiver began at the oldest event the hub kept, and reported nothing: no
  error.
- At the oldest kept position, inclusive starts by sequence number, offset and enqueued time
  returned that event, and an exclusive start by sequence number returned the next one.
- The AMQP filter the client sent, and the hub's exact answer, were not inspected.

**What Spruit does.** It is designed to detect this and report it. When the reader switches from
the blobs to the live hub, it opens the receiver at the last delivered sequence number,
inclusive. If the first event returned has a later sequence number, the reader has not found its place in
the hub ([invariant 4](invariants.md)). Usually the event has aged out. If its checks cannot establish continuity where it goes on, the
consumer receives a gap item with the known bounds and the reason. In a merged stream that item can
wait behind an earlier event ([invariant 7](invariants.md)).
What the hub returned for such a start in two later runs is in [the reader design](reader.md#what-the-hub-does-at-a-start).

A start at a sequence number can also end with an error although nothing is wrong. That can happen in a read of the files and the hub, if the files lack the wanted event and hold a later one, and the hub's oldest event has a lower number than that one. The first event can then be in the hub. If the hub brings nothing within the answer time, the reader can't tell which event is the first, and the read ends ([decision 0164](../decisions/0164-a-start-at-a-number-in-the-files-and-the-hub.md)). The hub may only be slow, or it may have removed everything in the meantime.

Such a read doesn't compare the files and the hub event by event. While reading a file, it can pass over an event that the hub holds. If the reader remembers that event, a gap item normally says so, and the read goes on ([decision 0191](../decisions/0191-more-events-are-remembered.md)). A jump in the numbers inside a file alone gives no gap item.

**Status.** Not reported to Microsoft. No fix is recorded. Not known: the
filter the client sent and the hub's exact answer in that run. For a start at a removed sequence number, other clients, both .NET AMQP libraries among them, were tried later and got the oldest event left too
([hub run](../../spikes/results/hub-run.md#when-the-hub-has-removed-events)).

**Evidence.** [Spike C, a start at a position the hub no longer keeps](../../spikes/results/spike-c.md#a-start-at-a-position-the-hub-no-longer-keeps);
[Platform facts, observed in the spikes](platform-facts.md#observed-in-the-spikes).

## Old Capture files in the archive tier

**What triggers it.** A rule of the storage account that moves files to the archive tier when they are old, and a partition that has been
quiet for longer than that. Its last event is then in a file that nobody can read. [Microsoft's
example](https://learn.microsoft.com/azure/storage/blobs/lifecycle-management-policy-access-tiers) of such a rule waits for 90 days. A damaged file has the same effect.

**What happens, and what does not.**

- Bringing a file back [can take up to 15 hours](https://learn.microsoft.com/azure/storage/blobs/archive-rehydrate-overview) at standard priority.
- By default, Capture writes [an empty file for each quiet window](https://learn.microsoft.com/azure/event-hubs/event-hubs-capture-overview). So many files can follow the one with the last event, and their names do not tell
  which one that is. The list of files gives each one's size, also in the archive tier. In our runs, all files without events had the same size ([508 bytes in spike A](../../spikes/results/spike-a.md)), and every
  file with an event was larger. That can help a person to choose which file to bring back. It is no guarantee.

**What Spruit does.** It is designed so that a program that starts again *after* an event goes on without the file if the next event has exactly the next number (and, in a read of files only, is also the first in its file), or if
the hub confirms that nothing has come since the program's last event. Otherwise the read ends with an error that names the file, unless the program has chosen to go
past such files. If the files seem to hold another history of the partition, a read of files only ends in any case ([below](#two-histories-in-the-files-our-rule-not-tested)). If the program has chosen to go past the file, a gap item says that events may be missing, and sound events in those files can be lost ([decision 0076](../decisions/0076-a-resume-when-the-checkpoints-file-cannot-be-read.md)). A read of files only that starts at the newest event
begins with a gap item ([decision 0075](../decisions/0075-a-start-at-the-newest-event-when-the-last-file-cannot-be-read.md)). Any other read that needs the file ends with the error ([decision 0070](../decisions/0070-a-file-that-cannot-be-read-ends-the-read.md)). Only a live read that looks into the files for its lost place normally stays in the hub then ([decision 0186](../decisions/0186-the-look-into-the-files-at-a-lost-place.md)).

**What you can do.** Keep Capture's files out of such a rule for as long as a program may have to read them. Microsoft's page says the same: "If a data set needs to be readable,
do not set a policy to move blobs to the archive tier." The cool and cold tiers can be read.

**Status.** Documented by Microsoft. Not a fault.

**Evidence.** The pages of Microsoft's that are linked above, read on 24 December 2026. In the [Data Lake run](../../spikes/results/data-lake-run.md#how-bringing-a-file-back-from-the-archive-tier-ends), reads of two such files were refused, and both could
be read 50 minutes after they had been asked back with high priority.

## A compacted hub (not tested)

**What triggers it.** Reading a hub whose cleanup policy is *compact*. From time to time, such a hub removes older events
if a later one has the same key ([Microsoft's description](https://learn.microsoft.com/azure/event-hubs/log-compaction)).
This entry does not come from an experiment: we have never read such a hub.

**What happens, and what does not.** Microsoft says that the order of the events stays, and that an event keeps its
sequence number and offset. So the numbers that are left have holes, and those can be large. Microsoft doesn't say
whether Capture writes its files before or after events are removed.

**What Spruit does.** Nothing specific. By its rules, it can report a possible gap where compaction has removed
events and nothing else is missing:

- **From one Capture file to the next,** if the files lack the removed events. A step of more than one, from the last number in one file to the first in the next one with events, gives a gap item,
  unless another one covers it already ([decision 0071](../decisions/0071-a-step-between-two-files-is-a-possible-gap.md)). If the files have all events, compaction causes none.
- **When a read has to change from the files to the hub,** because Capture has stopped, and the hub has removed the last event that the program got. The reader looks for that
  event there to show that nothing is missing, and finds a later one ([Stream items](../../spec/stream-items.md#gap-items), ITEM-18).
- **When a live read has to open the hub again,** and neither the hub nor the files hold the event that it goes on from (ITEM-18 too). After a lost connection, that is normally the last event that the program got;
  after a restart, the one that its checkpoint names. If only the files hold that event, the read normally goes on there without a gap item. If the read goes on there although the offset differs, there is one ([decision 0186](../decisions/0186-the-look-into-the-files-at-a-lost-place.md), point 2).

Inside one file, a hole in the numbers alone gives no gap item. In a live read, the reader is normally to ask the hub once for each delivery with a hole ([decision 0163](../decisions/0163-events-that-the-hub-removes-under-a-live-read.md)). That makes the read slower, and a gap item can come if the hub has since removed the event before the hole, or gives no useful answer.

**Status.** Not tested. Not known: what Capture's files hold for such a hub, and how often gap items would come.

**Evidence.** None of our own. Microsoft's page, as read on 25 December 2026.

## Two histories in the files (our rule not tested)

**What triggers it.** A hub that is deleted and made again under the same name, while Capture writes to the same place as before. We did that in [one run](../../spikes/results/hub-made-again-run.md). In [another](../../spikes/results/geo-replication-run.md), a forced promotion in geo-replication left two histories in Capture's files too.

**What happens, and what does not.** Microsoft says that deleting a hub [also removes all associated state](https://learn.microsoft.com/rest/api/eventhub/delete-event-hub), and in our run the numbers of the new hub began at 0 again. On each partition, the first 40 new events had the same offsets as the 40 old ones, number by number. All bodies had one length.
The old files and the new ones lay in the same folders. So two different events can have the same number, and even the same offset. While the new hub had 10 events on each partition, it refused the starts at saved numbers and offsets that we tried. With 50, it gave its own events there, without an error.

**What Spruit does.** It is designed so that a read of files only ends with an error where the numbers don't rise from one file to the next, or when it does not find its checkpoint's event and sees by the times that the files hold another history ([decision 0097](../decisions/0097-capture-files-can-hold-two-histories.md)). A live read that has lost its place can look into the files too ([decision 0186](../decisions/0186-the-look-into-the-files-at-a-lost-place.md)). In .NET, a live read that finds another history there normally stops, and the program chooses where to start again. In Rust, the read normally stays in the hub behind a gap item, even when the files show another history. There are limits:

- **It can miss a new beginning,** for example if the times of the two histories differ by ten seconds or less, or if the files that show it are gone. Then a read can go from one history to the other and say nothing.
- **It can report one that did not happen.** At a restart, that takes a clock of the hub that went back by more than ten seconds, and a checkpoint whose event the reader cannot find: Capture has not written it yet, or its file was deleted, is damaged or is in the archive tier.
- **At a start at a sequence number,** if the reader finds on its way back a file of the new history whose first event has that number or a lower one, it goes no further back. Then it gives no warning of the old history. If it cannot learn that first number on its way back, for example because a request fails or the file is in the archive tier, the search can reach the old history instead ([decision 0134](../decisions/0134-asking-again-before-spruit-says-that-an-event-is-missing.md)).
- **At a start at a time, a read of the files and the hub checks whether events can be missing in front of its first one.** Of the events the reader passes over in the files while looking for the start, only the last one can count for that check ([decision 0193](../decisions/0193-which-event-before-a-start-at-a-time-counts.md)). *For example,* the files end with 9 and then 3, both from before that time, and the first event of a new hub from that time on is 4. The reader can take it for the next one, and says nothing of another history. If the numbers in the files begin again right at their first event from that time on, none of their earlier events counts. Then a gap item can come although nothing is missing. It comes again at each new start at the same time, as long as the files and the hub stay as they are.
- **A live read that looks into the files can let an event go as too old.** That takes a clock of the hub that went back by more than ten seconds, and a hub that has removed this event, as by compaction, but still holds an earlier one. Then no gap item names the event ([decision 0186](../decisions/0186-the-look-into-the-files-at-a-lost-place.md)). With such a clock, the hub's next event can also look like one of another hub. If the files hold the last event of a live read that has lost its place, the read then normally goes on there. In Rust, that takes the same epoch on the last event and the next one, both as the hub gave them. A gap item tells of the hub's next event when the read passes it without giving it. And if the clock went back just behind the read's last event, in .NET, a read that loses its place twice can end with an error although nothing is wrong ([decision 0194](../decisions/0194-the-hubs-next-event-can-come-before-the-one-in-the-files.md)).
- **A read that also uses the hub** compares the number, the offset and the time when it goes on from a checkpoint. So it is designed to report another event that has the checkpoint's number, but another time ([decision 0062](../decisions/0062-another-event-under-the-same-number.md)). If only the offset differs, it takes the two events for probably the same, and a gap item says so ([decision 0098](../decisions/0098-when-only-the-offset-differs.md)). If all three are the same, it takes them for one. As long as the new hub has no event with that number, this check can't find one, and what the read does then is not settled in full.
- **A read of the files and the hub also compares the first event of each that fits the start,** at the earliest event, at a number or at a time, if it has both. At an offset, it compares the event that the files hold there with another one that the hub gives in its place. It compares at a resume too that looks in the files first, if neither holds the checkpoint's event and every file that could hold it can be read. Older checks go first. They can end the read too, and the error then names the events that they compare. If the times and offsets of both can be used, and the hub's has a lower number and a time more than ten seconds later, the read is to end with an error, behind a gap item ([decision 0162](../decisions/0162-another-history-at-a-start-or-a-resume.md)). The first limit above holds here too: if the read misses a new beginning, it can begin in the new hub and pass over the old events of the files. The reader remembers the first of them, so a gap item can tell of that one later. Mostly, nothing tells of the others. And a clock of the hub that went back by more than ten seconds can cause the error, although there is only one history.
- **A start at a sequence number or an offset has no time of its own to compare.** At a number, a read of the files and the hub is to end with an error if the hub's newest number stays below the one that the files have to compare, unless they hold the wanted number itself ([decision 0164](../decisions/0164-a-start-at-a-number-in-the-files-and-the-hub.md)). Where neither this check nor the one above finds a difference, such a start can begin with an event of the new hub, and doesn't say so ([decision 0055](../decisions/0055-where-a-read-can-start.md)). If the number lies ahead of the hub's newest event, and at a start at the newest event, the reader is to compare the time of that event each time it opens the hub. It can still miss a new hub that is made before the first event has come, if the new event has the same millisecond, or if the new hub has left out that number or has already removed its event ([decision 0161](../decisions/0161-a-second-question-to-the-hub-at-a-start-at-a-number.md)). A start at an offset can also carry the event's sequence number, and then an event with that offset and another number doesn't count. But in a hub made again, a different event can have both the old number and the old offset ([decision 0119](../decisions/0119-a-start-at-an-offset-can-carry-the-number.md)).
- **After a break or a silence, a new hub can look like the old one.** If the hub no longer gives the read's last event, and first gives a later one, a gap item can say that events may be missing. But it can't say whether they have gone by age, or whether the hub was made again and has already come past that number.

**What you can do.** If you make a hub again, give Capture a new place for its files, and start without the old checkpoints. Don't start at an old sequence number or offset either, not even with both. If a read ends with this error, and you are sure that both events in it belong to the same history, start it at a sequence number or a time of your own choice.

**Status.** The rule is not tested with files of a real hub.

**Evidence.** Microsoft's page, as read on 25 December 2026; the [run with a hub made again](../../spikes/results/hub-made-again-run.md#a-hub-that-is-deleted-and-made-again); and the [geo-replication run](../../spikes/results/geo-replication-run.md) for two histories in the files.

## Retention is not an exact age

**What triggers it.** A hub's retention setting.

**What happens, and what does not.**

- From 17 to 18 December 2026, on one hub with 1-hour retention, read every 10 minutes, events
  were removed in steps about an hour apart. Each step came about an hour after the newest event
  it removed, as closely as the readings show. The oldest retained event was up to about
  1 hour 55 minutes old.
- On 20 December 2026, on another hub set to one hour, an event stayed in the hub more than two
  hours after it was sent.
- A model fits the readings of 17 to 18 December: the hub keeps events in segments of about an
  hour, and removes a segment once its newest event is older than the retention. It is a model;
  segments were not observed.

**What Spruit does.** Nothing specific. Decision 0019 notes that the reader cannot tell
from the retention setting how long the hub holds an event. A position the hub no longer holds is
handled as in [A start at an expired position](#a-start-at-an-expired-position).
If a live read falls further behind than the hub keeps its events, the reader is normally to say so when the next event comes
([decision 0163](../decisions/0163-events-that-the-hub-removes-under-a-live-read.md)). If no event comes after those, the reader is to ask the hub after its silence time ([decision 0166](../decisions/0166-when-a-live-read-hears-nothing.md)). In two cases the read still looks like one of a quiet partition, and says nothing: before the first event of a start at the earliest one; and while no later event comes and the hub gives no useful answer, or an old one that still names the last event. At a start at a time, events that had gone before the reader looked can stay unnoticed if neither source still holds one from before that time. To decide which events to remember for later, the reader considers the highest-numbered event from before that time that it has seen, in each source separately. It remembers that one if its number is higher than that of the read's first event, and if it is at most ten seconds older. No other one of that source takes its place, so the read can later pass over another one without a sign ([decision 0193](../decisions/0193-which-event-before-a-start-at-a-time-counts.md)). And if the hub's clock went back around that time, the read can begin too late ([decision 0165](../decisions/0165-events-that-are-gone-at-a-start-at-a-time.md)). To pass over no event at the start because of its time, a program starts at a number, at a checkpoint that names an event, or at the earliest event.

The files can still hold what the hub has removed. In .NET, a read of files and hub can go back to them then ([decision 0186](../decisions/0186-the-look-into-the-files-at-a-lost-place.md)). In Rust, it can do so only after a break or a silence, and not at a jump in the numbers yet. Both are built and not yet exposed. A read of the hub alone never does so. If such a loss is noticed and the read goes on in the hub, a gap item normally says that events may be missing. If a look into the files finds the read's last event, but their next one has a higher number than the hub's next one, the read normally stays in the hub. It then remembers that next event of the files, and doesn't look for those behind it. If the hub removes one of those that the reader doesn't know of, but keeps an earlier event, as by compaction, or still names an earlier one as its oldest, nothing tells of that ([decision 0194](../decisions/0194-the-hubs-next-event-can-come-before-the-one-in-the-files.md)).

**Status.** Not reported to Microsoft. No fix is recorded. The readings do
not show whether retention is a strict minimum: whether an event can go a little before the
hour. Nor do they show whether segments have a fixed length, or one that depends on traffic or
scales with retention.

**Evidence.** [Spike C, retention](../../spikes/results/spike-c.md#retention);
[decision 0019](../decisions/0019-event-fidelity-across-capture-and-the-hub.md), Context, "What
ended a stall", for the run of 20 December; [Platform facts, observed in the spikes](platform-facts.md#observed-in-the-spikes).

## A blob's name gave its window's start

**What triggers it.** Reading a blob's window from its name. Microsoft's Capture overview says
that a blob's name reflects when its window closed.

**What happens, and what does not.** On spike A's set-up, with 300-second Capture windows at low
load, in the first 106 blobs (about 6,800 events over about 85 minutes):

- A blob's name was the start of its window, truncated to the whole second, not its close. No
  event was enqueued before its blob's name.
- A partition's consecutive names were 300 seconds apart, and each blob was created 300 to 302
  seconds after its name.
- The windows did not end on a whole second: 18 events enqueued after the time in the next
  blob's name were in the earlier blob. The largest difference seen was 0.681 seconds.
- In 97 pairs of consecutive non-empty blobs, none overlapped and none left a gap in sequence
  numbers.

A [later run](../../spikes/results/capture-files-run.md), on a Premium namespace with windows of
10,485,760 bytes or 60 seconds, adds:

- **The largest difference is now 0.999 seconds,** counting blobs that share a second in their
  names. No bound is known.
- **At high load, blobs came late.** Those closed by size were first listed up to 369 seconds after
  their last event, with a median of 176.
- **Several blobs of a partition can have the same second in their names.** The further ones then ended
  in `_1`, `_2` and so on before `.avro`, which the name format doesn't mention.
- **Within each partition, no sequence numbers overlapped and none was missing,** across 1,001 blobs
  in all.

**What Spruit does.** Blobs with such an ending right before `.avro` are the partition's like all others, in every name format ([decision 0089](../decisions/0089-further-files-of-one-second-count-in-every-name-format.md)).
They are read in the order of the time in their names, and then of that number, also from `_10` on ([decision 0081](../decisions/0081-several-capture-files-of-one-second.md)).
A name that almost fits is passed over with a warning. A name format is refused if, by it, one name can belong to a partition of the hub and to another partition or hub of the namespace.
That looks at one format and one namespace. Spruit does not notice two more cases in which files can have the same names. For several namespaces
in one container, put `{Namespace}` alone in the first part of the path. For files written by different formats, also by an old and a new one of the same
hub, use containers or folders of their own.
In one format that does not end with the second, but with the partition, the ending also stood right before `.avro` ([Data Lake run](../../spikes/results/data-lake-run.md#several-files-with-the-same-second-in-another-format)). For all other such formats, that is an assumption. If the ending stands behind the second in one of them, Spruit passes over such a file, in many formats with a warning. If another number comes right behind the second and a `_`, it could take the file for one of another partition or of another time, or pass it over without a word. It does not take it for one of another hub of the namespace, since it refuses the formats by which that could happen.

The reader design does not rely on the documented statement
([Seeking](reader.md#seeking)). When blob names sort by time, as the default format's do, the
reader can list blobs by name prefix, but a blob named before the target can hold events at or
after it. How far back the listing must reach, and which blob to start reading from, are open:
the rule needs a bound on how far a window runs past the next blob's name, or must be safe
without one. When names do not sort by time, a prefix listing cannot be used, and how the reader
seeks is also open.

**Status.** Not reported to Microsoft. No fix is recorded. Not known: a
bound on how far a window runs past the next name, or on how late a blob can come. Two custom name formats were
observed, one of them at low load only.

**Evidence.** [Spike A, blob names and windows](../../spikes/results/spike-a.md#blob-names-and-windows);
[Capture files run](../../spikes/results/capture-files-run.md);
[Data Lake run](../../spikes/results/data-lake-run.md);
[Platform facts](platform-facts.md), the blob timing row.
