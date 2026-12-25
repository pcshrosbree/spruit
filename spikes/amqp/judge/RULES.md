# The rules for checks 2 and 3 of decision 0018

> *Decision 0018 has four checks on the .NET AMQP libraries. This page says how the records of one sitting are turned into a verdict on check 2 (memory) and check 3 (credit and takeover). The tool only records; `judge.py` beside this page applies the rules and gives the verdict. Each library is judged alone. No number here changes after a result has been seen.*

The blockers, in the decision's words:

- **2:** "Receiving 1 million events at each of two body sizes, 1 KB and 64 KB, shows managed and native memory still growing at the end of the run, after a full garbage collection: evidence of a leak, to be investigated before it is called one. Steady-state allocation per event larger than the body is not a blocker, but is raised upstream."
- **3:** "Granting N credits delivers more than N events, or credit cannot be withheld to stop delivery. Or a takeover by a higher epoch is not surfaced as a detach error that Spruit can tell apart from a network failure."

## Which logs count

A log is **whole** if it has one `start` line first and one `run` line last that says `evidence recorded`; if every `evidence` record carries the next number `n`, from 1 on, and a time `mono` that is never less than the one before; and if the records that a rule below asks for are there, each once. Its `start` gives the library and its version, the kind of run, the run's id, the body size, the links and partitions, the runtime's version, the garbage collector's settings, the C library's version and the TLS library's.

**What each kind of run must hold is under [The records](#the-records):** every record, its fields, and how often it comes. `judge.py` checks each log against that before it applies any rule below. Something that did not happen in its time has a record that says so, so a missing record is never read as "did not happen".

A log that isn't whole gives no verdict. There is one exception, for check 3's credit: if the records from the first up to an excess delivery are complete and in order, they show that delivery, whatever comes after.

**1 KB is a body of 1,024 bytes, and 64 KB one of 65,536.** Where a run is repeated, the repeat has the same settings as
the first, and is made after it.

## Check 2: memory

### What is run

One run for each library and body size. Each is one process that opens one connection with a link for each partition and
receives. For every message it copies the bytes as received into one buffer that is used again, counts them, and gives the
message back to the library: with `Microsoft.Azure.Amqp` by `DisposeDelivery` and `Dispose` in the message listener, with
AMQP Lite by taking it off the library's queue and calling `Dispose`. AMQP Lite's copy is made in its delivery hook.

**A reading** follows every 50,000 events, and one comes before the first. No credit is granted until every granted event has
arrived and been given back. Then two full, blocking, compacting collections are forced, with finalizers run between them, and
one `memory` record is written.

| Field | Meaning |
| --- | --- |
| `events`, `bodyBytes`, `wireBytes` | Received so far, over all links: events, the bytes of their data sections, and the bytes of the messages without the transfer frames around them |
| `smallestBody`, `largestBody` | The smallest and the largest body so far, measured in each message. A run with a body of another size than its own gives no verdict |
| `managedBytes` | **Judged.** `HeapSizeBytes` less `FragmentedBytes` of the second collection |
| `mallocBytes` | **Judged.** What the C library's allocator counts as in use: `uordblks` + `hblkhd` of glibc's `mallinfo2()` |
| `restBytes` | The process's anonymous resident memory less what the garbage collector has committed. It overlaps `mallocBytes`. Reported only |
| `allocatedBytes` | `GC.GetTotalAllocatedBytes(precise: true)` |
| `residentBytes`, `committedBytes`, `mallocFreeBytes`, `collection`, `threads` | Kept for an investigation |
| `leaked` | Bytes kept on purpose. 0 but in a run with a planted leak, which gives no verdict on a library |

**The events are shared out by running totals,** so that at the end every partition has given the same number. If no event
comes for a minute, the run ends without a verdict. A new token is put on the connection every 20 minutes, and in any case before
the last one ends, never during a reading; a record says when. **The allocator is `glibc` in the log only if a trial allocation shows in
glibc's own count.**

### How a run is read

The first 30 % of the run is the **warm-up**: buffers, pools and compiled code are still being made. **Growth** is

- the lower of the last two readings,
- less the lower of the two readings from the end of the warm-up on,
- divided by the events between the end of the warm-up and the second-last reading.

The lower of two is taken because a pool or the allocator can hold a little more at one reading and give it back by the next,
while a leak lifts every reading.

| Body | Events | Readings after the first | The two early readings | Limit for `managedBytes` | Limit for `mallocBytes` |
| --- | --- | --- | --- | --- | --- |
| 1 KB | 2,000,000 | 40 | 12 and 13 | 0.5 bytes for each event | 0.5 |
| 64 KB | 1,000,000 | 20 | 6 and 7 | 5 | 1 |

A series is **growing** if its growth is above its limit. The run is growing if one of the two is. A log that isn't whole, a
link or connection that ended during the run, or another allocator than glibc's gives **no verdict**.

**What a limit means:** N bytes for each event, at 1,000 events a second, are N times 86.4 MB in a day. So 0.5 is 43 MB, 1 is
86 MB, and 5 is 432 MB. The 64 KB limits are for a reader that takes 5.7 TB in that day.

### From runs to check 2

| First run | Repeat | Outcome for that body size |
| --- | --- | --- |
| Not growing | None | **No growth** |
| Growing | Growing, in one of the same series | **Evidence of a leak, to be investigated** |
| Growing | Anything else | **Open** |
| No verdict | Not growing | **No growth**, with the first run reported |
| No verdict | Anything else | **Open** |

A library **clears check 2** if both body sizes have "no growth". "Evidence of a leak" isn't yet a blocker: it is looked into
first, as the decision says. Until then, and for "open", check 2 stays open. All readings of all runs are published, and no
limit changes after a run against a hub.

**Reported beside it, and no blocker:** `allocatedBytes` for each event after the warm-up, beside the body's and the message's
size. If it is larger than the body, it is raised upstream. Whether receive buffers go back to the pool isn't read from it.

### Where the limits come from

They were chosen on the first runs of this program on one machine against the fake peer, over TLS, without a leak, and written
down before any run with a planted leak and before any run against a hub. They have stayed the same since, while more runs were
made. The tables hold all of them: what was seen in so many runs, not a bound.

**Without a leak,** growth by the rule above, in bytes for each event. A long run is read at every place where a whole run
fits into it. Each row holds six runs of an earlier version of the program that were made in turn with six of this one: in none
of the eight values did all runs of one version lie on the same side of all runs of the other.

| Body | Library | Runs, and events in the longest | Places read | `managedBytes`, seen | `mallocBytes`, seen |
| --- | --- | --- | --- | --- | --- |
| 1 KB | Microsoft.Azure.Amqp | 15, 8,000,000 | 135 | -0.02 to 0.03 | -1.98 to 0.26 |
| 1 KB | AMQP Lite | 15, 8,000,000 | 135 | -0.10 to 0.13 | -1.98 to 0.07 |
| 64 KB | Microsoft.Azure.Amqp | 17, 4,000,000 | 77 | -3.44 to 3.72 | -0.77 to 0.47 |
| 64 KB | AMQP Lite | 17, 3,000,000 | 57 | -0.31 to 0.19 | -0.30 to 0.06 |

At 64 KB with `Microsoft.Azure.Amqp`, the managed memory of the whole process, the tool's own buffers included, goes up and down over
the whole run. A look at the heap of one run showed arrays that a pool keeps. In the longest run it was between 6.9 and 10.1 million bytes after the first reading: 6.9 at that reading and 8.4 at the last. In other runs it was as
low as 5.4 million. That is why the limit there is higher.

**With a planted leak** that starts at the end of the warm-up, in 256-byte blocks: evenly, in ten steps, or all at once after
nine tenths. The bytes planted don't count the overhead of a block.

| Body | Planted in | Bytes for each event | Runs with each library | Growing in the right series, and in no other |
| --- | --- | --- | --- | --- |
| 1 KB | Managed memory | 0.65 | 3 | 6 of 6 |
| 1 KB | Native memory | 0.65 | 3 | **5 of 6** |
| 1 KB | Native memory | 1.2 | 3 | 6 of 6 |
| 64 KB | Managed memory | 9 | 3 | 6 of 6 |
| 64 KB | Native memory | 1.7 | 9 | **14 of 18** |
| 64 KB | Native memory | 2 | 6 | 12 of 12 |
| 64 KB | Native memory | 2.5 | 6 | 12 of 12 |
| 64 KB | Native memory | 3 | 6 | 12 of 12 |

All that were missed were with `Microsoft.Azure.Amqp`. At 1 KB it was an even leak, read as 0.46: the native memory rose by 27 % less than
what was planted. In the worst place of the long runs, where both early readings are at a peak of the allocator, a native leak
of 2.6 bytes for each event can pass at 1 KB. That is 225 MB in a day at 1,000 events a second.

At 64 KB three even leaks of 1.7 bytes and one in steps were read as 0.24 to 0.85: 5 of 9 were caught with
`Microsoft.Azure.Amqp`, and only 2 of the last 6, against 9 of 9 with AMQP Lite. In those runs the process's native memory, less
the leak, fell by about a megabyte between the readings that the rule compares, which hides as much of a leak. The most that was hidden is
1.5 bytes for each event. Added to the limit, that is 2.5: **a native leak of up to about 2.5 bytes for each event may pass at 64 KB.** That
is worked out and not seen: the smallest size that was caught every time is 2. 2.5 bytes are 216 MB in a day at 1,000 events a second.

### What it can't show

- **Growth below the limits.**
- **Growth that only the last reading shows,** since the lower of the last two counts, or that is over before the warm-up ends.
- **Another number of links** than one with 1 KB and 32 with 64 KB: the readings above are from those.
- **A fault on one link of 32,** unless it lifts the sum above the limit: growth is counted over all links together.
- **A slow rise that a pool's swing hides.** The table above shows which planted leaks were caught.
- What happens after the last event, or with links that open and close often, with errors, or with a consumer slower than
  the hub.
- Native memory that doesn't come from the C library's allocator. `restBytes` can raise a question about it, no more.

## Check 3: credit

### What is run

One credit run for each library, on a partition that holds at least 1,000 events, from its start. Their sequence numbers are in a list, made before the run by a reader that isn't under test, and kept with the log together with the partition's name. After the last quiet window the same reader reads the partition again from the run's last sequence number, and the log gets a record of the first event that it finds after it. Nothing is sent meanwhile, and automatic credit is off, which the `start` record shows. Records take their number `n` under one lock. **A grant is made only when everything granted before has arrived,** so nothing is left over, and both libraries are given the same number: AMQP Lite adds it to nothing, and `Microsoft.Azure.Amqp` sets it. There is a record before the call and one after it, with its success or its exception. A delivery takes its number in the log at the first point where the library hands it over, before anything of it is read; its ordinal and its sequence number are added to that record. The receiver is there before the link opens, so a delivery without any credit is seen too.

1. The link opens without credit. **Quiet window:** 10 seconds.
2. **Six rounds,** with N = 1, 10, 100, 1, 10 and 100: grant N, wait up to 30 seconds for N deliveries, then a quiet window of 10 seconds.
3. **The probe:** grant 1, wait up to 30 seconds for it, then a last quiet window.

If a round or the probe gets too few in its time, the run ends there. A complete run has 223 deliveries.

**The allowance** at a delivery is the sum of N over all grants whose first record has a smaller `n`. The program that reads the log adds it up; the tool doesn't. A delivery between a grant's two records is an **overlap**: nobody can tell whether the hub sent it for that grant or before.

### How it is read

**One run** has the first of these outcomes that applies:

1. **Excess:** a delivery whose ordinal is above its allowance. Every quiet window starts with the allowance used up, so a delivery in one is always an excess.
2. **No verdict:** the log isn't whole, a grant failed, the link ended, there is an overlap, a round or the probe got too few, the deliveries' sequence numbers aren't the first ones of the list, in its order, or the second reading didn't find the list's next event. The page says how many overlaps there were, and when.
3. **Clear:** everything else.

| First run | Second run | Outcome |
| --- | --- | --- |
| Clear | None | **Clear** |
| Excess | Excess | **A blocker** |
| Excess | Anything else | **Open** |
| No verdict | Clear | **Clear**, with the first run reported |
| No verdict | Anything else | **Open** |

If the link ended with `amqp:link:transfer-limit-exceeded`, that is reported on its own: the library says that it was sent too much.

**What it can't show:** more than 10 seconds of withholding, events that a library received and kept to itself, or a grant made while earlier credit was left over. The list and the second reading show that events were waiting in every quiet window: the run took the first 223, and the next one was still there after the last. The numbers are compared with the list and not with each other, because sequence numbers can have holes.

## Check 3: takeover

### What is run

One takeover run for each library, with three rounds. Each round has five receivers, each on its own connection. The cases of a round come one after the other, each on a partition that no other receiver of ours reads in that consumer group until the case is over, but for the displaced one's challenger:

| Case | What happens | Wait for the ending |
| --- | --- | --- |
| **Displaced** | A receiver with epoch E gets one event. Then a challenger with epoch E + 1, on the same partition and in the same consumer group, starts to open, opens within 60 seconds, and gets one event within 60 more | 60 seconds after the challenger's opening |
| **Reset** | A receiver behind a relay on the same machine gets one event. The relay resets the TCP connection (`SO_LINGER` of 0) | 60 seconds |
| **Closed** | The same, and the relay passes on what it holds, then ends its sending side, and closes when nothing unread is left. So the receiver sees an ordinary end and no reset | 60 seconds |
| **Silent** | The same, and the relay keeps the connection and passes nothing on, in either direction | 300 seconds |

For each receiver the tool records its connection and sign-in, the start and the end of its link's opening with the consumer group, the partition and the epoch, and its first delivery as it arrives. **The challenger is connected and signed in before the case begins,** so that the takeover starts with its link. Then the tool records whether the first receiver was still open, by its notices and by the library's own state. Of the relay it records what it did, with the socket's error if there was one, how many connections it had taken, and how many bytes it had passed on by then. And it records **every notice of an ending until the wait is over**, from the link and from the connection: its `condition` and its `exception`. For each of the two that gives none, a record says so when the wait is over. The tool closes nothing itself before that. If a case breaks off, its end says so, and the run goes on with the next.

**The sign that Spruit would use is fixed here, for both libraries:** a notice from the link itself, through the library's public interface, with the condition `amqp:link:stolen`. With `Microsoft.Azure.Amqp` it is in the link's `TerminalException`, with AMQP Lite in the error of the link's closed callback.

### How it is read

A case is **valid** if its log is whole, its receiver got its event and was still open, and what should happen to it did happen: the challenger opened and got its event, or the relay recorded its action without an error, and for the silent case also for how long it held back both directions, without ending the receiver's side when the hub hung up. The challenger's times are limits that belong to the case: one that opens or gets its event later makes it invalid. A notice before the case began makes it invalid. A displaced case begins with the challenger's opening, and the others with the record that the receiver was still open, since the relay's own record is written after its action. A reset or closed case is valid only with a notice of an ending within its wait; a later notice doesn't count in any case. The challenger has to be on the first receiver's group and partition, and the relay's one connection has to be the first receiver's. A silent case is valid without one too, and then has no sign.

All valid cases of the run, and of its repeat if there was one, are put together. **If any valid reset, closed or silent case has the sign, it isn't a sign:** every valid displaced case then counts as failed. Otherwise a valid displaced case is **good** if the sign came between the start of the challenger's opening and 60 seconds after its end, and **failed** if not.

The first row that applies counts:

| All valid cases together | Outcome |
| --- | --- |
| Two failed displacements or more, a valid case of each other kind, and no other sign | **A blocker** |
| Two failed displacements or more, a valid case of each other kind, and another sign | **Open**, and that sign is looked at |
| Three good displacements or more, no failed one, and at least one valid case of each other kind | **Distinguishable** |
| Anything else, after the first run | The run is repeated once |
| Anything else, after the repeat | **Open** |

**There is another sign** if every failed displaced case has, from the link's own notice and in the time given above, an AMQP condition that no valid reset, closed or silent case has. It needn't be the same one in each. Conditions are compared letter for letter; one that the tool doesn't know is in the log as a short digest of its text, which keeps two of them apart. An exception's type and the notices from the connection alone stay in the log and don't count; `judge.py` doesn't print them. An exception's text and ids are in no record.

A silent connection that gives no notice within 5 minutes is named on the page of results, as something that Spruit has to watch for itself. It isn't a blocker: the decision asks whether a takeover can be told apart, not how fast a network failure is noticed.

A library **clears check 3** if its credit is clear and its takeover distinguishable. A blocker in either is a blocker, whatever the other gave. Anything else leaves check 3 open.

## The records

Each log is JSON lines: one `start`, the records with `kind` `evidence`, and one `run`. Every record of the kind `evidence` has `event`, `n`, `utc` and `mono`, a time in microseconds that never goes back. `utc` is a text such as `2026-12-24T20:42:43.9602843+00:00`, always with seven decimals and that offset. The `run` line has `result`, `evidenceRecords`, the number of the `evidence` records, and `evidenceDropped`, which has to be 0. `judge.py` reads these fields, and gives no verdict on a log that lacks one of them.

| Run | `mode` in `start` | Further fields of `start` |
| --- | --- | --- |
| All | below | `run`, `sitting`, `library`, `version`, `bodyBytes`, `partitions`, `runtime`, `gc`, `allocator`, `allocatorVersion`, `tls`, `utc`. All but `run` and `utc` have to be the same in the logs that are judged together |
| Memory | `memory` | `leak`: `none`, or what was planted |
| Credit | `credit` | `autoCredit` (false), `partition` |
| Takeover | `takeover` | None |

`condition`, `exception` and `error` are null if there was none; the field is always there. A record has the types that
`records.json` beside this page gives; `judge.py` and the tool's tests both read that file.

| Run | `event` | How often | Fields |
| --- | --- | --- | --- |
| Credit | `link-attach` | Once, before the link begins to open | `link`, `partition` |
| Memory, credit | `link-open` | Once for each link | `link` from 0, `partition` |
| Memory, credit | `link-close`, `connection-close` | At each ending | `link` for a link; `afterObservation`: true for the tool's own closing at the end; `condition`, `exception` |
| Memory | `memory` | 41 with 1 KB, 21 with 64 KB | `reading` from 0, and the fields under "What is run" |
| Memory | `token-renewed` | At each renewal | `secondsLeft`: how long the new token lasts |
| Credit | `window-start`, `window-end` | Once for each quiet window | `window`: 0 before the first grant, then the number of the grant before it, from 1 to 7; the probe is grant 7 |
| Credit | `grant-start`, `grant-end` | Once for each grant | `grant`; at the start `credit`; at the end `ok`, `exception` |
| Credit | `delivery` | At each delivery | `ordinal` from 1, `sequence` |
| Credit | `next-event` | Once | `sequence` of the first event that the second reading found |
| Takeover | `connect` | For `receiver` `first` in every case, and `challenger` in the displaced ones | `case`: the kind, a space and the round's number, as in `displaced 1`. The order is `displaced`, `reset`, `closed`, `silent`, then the next round, up to 3; `via`: `relay` for the first receiver of a network case, else `hub`; `ok` |
| Takeover | `open-start`, `open-end`, `first-delivery` | The same | `case`; `group`, `partition` and `epoch` at the start, `ok` at the end, `came` for the delivery. A step that failed ends its case |
| Takeover | `still-open`, `case-end` | Once in each case | `case`; `open`; at the end `fault`: what broke the case off, or null |
| Takeover | `relay` | Once in each network case | `case`, `action`: the case's kind, `connections` and `passedBytes`: what the relay had taken and passed on until then, `error` |
| Takeover | `relay-end` | Once in each silent case, when the wait is over | `case`, `passedBytes`: what the relay let through since its action; `endedReceiver`: whether it ended the receiver's side |
| Takeover | `notice` | At each notice of an ending | `case`, `receiver`, `origin`: `link` or `connection`, `condition`, `exception` |
| Takeover | `no-notice` | When the wait is over, once for each origin of the first receiver that gave none | `case`, `receiver`, `origin` |

**What `judge.py` takes on trust.** It is made for the logs of our own recorders, and doesn't find every log that they couldn't have written:

- In a memory run, for each N from 0 to `partitions` - 1 there has to be one `link-open` with `link` N and `partition` N as a text, in any order. Links that are paired otherwise give no verdict, though that would do no harm.
- If the tool's own closing of a link is recorded too early, a credit run without an excess gets no verdict, but an excess after it still counts.
- If a takeover case's `case-end` has a `fault`, the fields of its records and their `case` are checked, but not its steps. The case doesn't count in any event.
- The form of `utc` is checked in the `start` line alone.
- Of a repeat it is checked that it began after the first run began, and not that it began after the first run had ended.

The credit run's list is a JSON object with `partition` and `sequences`, the sequence numbers in order.
