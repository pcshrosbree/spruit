# The check: what a reader learns from the numbers of events

> *A sender can number its events. This page says what a reader makes of the numbers: which are missing, which came before, and what nobody can know. It covers one partition, read from one place on. The check leaves an event out only if it has already delivered the very same one, and it never brings one back.*

> **Status:** specified in two steps. The first one, CHECK-1 to CHECK-10, is built in .NET and in Rust, as an internal part of `Spruit.Envelopes` and `spruit-envelopes` that no program can use yet. The second one is the list of delivered events: CHECK-11 to CHECK-15, and what CHECK-2, CHECK-7, CHECK-8 and CHECK-9 say of repeats and of two events with one number. It is built in Rust, where only tests call it, and not in .NET. The shared lists of events are in [`testdata/envelopes/check.jsonl`](../testdata/envelopes/check.md). The rules rest on [decision 0125](../docs/decisions/0125-spruit-can-send-events-and-number-them.md), points 14 to 17 and 19, [decision 0136](../docs/decisions/0136-only-the-same-event-is-left-out-as-a-repeat.md), [decision 0173](../docs/decisions/0173-how-a-program-uses-the-check-and-how-it-compares-events.md) and [decision 0140](../docs/decisions/0140-envelopes-counts-the-events-that-it-writes.md), point 4. "Later" at the end lists what these records have and this page doesn't. How a number stands in an event is on [the page on the format](envelopes.md), and how a sender counts is on [the page on counting](counting.md).

## Terms

- **Check:** the object that follows these rules, for one partition.
- **Run, number:** as on [the page on counting](counting.md#terms). A sender numbers the events of a run from 1.
- **Confirmed number:** the event's `spruitconfirmed`. The hub had confirmed every number of the run up to this one when the event's batch was first sent.
- **Statement:** what the first event of a new run says about earlier runs (`spruitended`, [ENV-4](envelopes.md#what-a-reader-makes-of-an-event)). For each, it gives the confirmed number, the last number that was used, and the numbers whose fate the sender doesn't know, here called **uncertain**.
- **To hold a run:** the check has it in its memory.
- **Arrived:** the check has been given an event of ours with this run and number since it last took the run in.
- **Delivered:** the check has let the event through to the program.

## What the check is given, and what it answers

- **CHECK-1. Every event, in the partition's order.** The check is given each event that the read brings, also those without a number, in the order in which the read brings them. It goes by the four results of [ENV-3](envelopes.md#what-a-reader-makes-of-an-event):

  | Result | What the check does |
  | --- | --- |
  | *Ordinary*, or *another CloudEvent* | Counts it, and nothing else |
  | *Failed* | Gives the finding *can't tell* (CHECK-7). Nothing that the event says counts |
  | *Ours* | CHECK-3 to CHECK-9 |

- **CHECK-2. The answer for each event** has the findings that it brings, in the order of CHECK-8, and for an event of ours one of these three:

  | Answer | Meaning |
  | --- | --- |
  | *New* | No event with this number has arrived in this run |
  | *Came before* | One has. It can be a second copy, or another event with the same number: CHECK-13 tells them apart, as far as it can |
  | *Can't tell if it came before* | The number lies below those that the check still judges (CHECK-6) |

  ***Came before* alone is no reason to leave an event out.** Copies of a running process, or a false event that came first, can give one number to two different events. Whoever left out the second would lose a real one. Only CHECK-13 leaves an event out.

  The check also counts: the events of each result of ENV-3, those of each of these three answers, the repeats that it left out, the events that it did *not compare* (CHECK-13), and the runs that it has forgotten. If it has counted no event of ours, then its silence means nothing.

## What the check remembers

- **CHECK-3. For each run that it holds:**

  | It remembers | When it takes the run in |
  | --- | --- |
  | The **first** number that it still judges | 1 |
  | The **highest** number that it knows of | CHECK-4, CHECK-5 |
  | The **holes:** the numbers from the first to the highest that haven't arrived, as ranges, 16 at most. As many missing numbers in a row as there are make one hole | CHECK-4, CHECK-5 |
  | **Reported up to:** each number of a hole up to here was in a finding, and none above it was. It is never above the highest number, since a confirmed number is lower than the event's own (ENV-1) | CHECK-4, CHECK-5 |
  | Whether an event with number 1 has arrived | No |
  | Whether the run is closed: an event with `spruitclosing` has arrived | No |

  Besides, it remembers the order in which the runs last had an event, and whether an event has *failed* since the check began. It keeps no text of an event: not its `source`, `id` or key. A run is known by its name alone.

## An event of ours

The check takes these steps in this order. *n* is the event's number.

- **CHECK-4. Its statement comes first,** if it has one and no event with number 1 has arrived in its run. In every other case, the statement is passed over, and nothing below holds for it. If it begins with `more`, that is a finding. Then comes each run that it names, in its order:
  - **If the check doesn't hold the run,** it takes it in. The highest number is the last one that was used, all numbers from 1 to it are one hole, and they are *not checked*. *Reported up to* is the last one too. The statement's other numbers aren't used.
  - **If it holds the run,** the highest number becomes the last one that was used, if that is higher, and every number above the old highest one, up to and with the last one, is part of a hole. Each number of a hole that is above *reported up to*, and not above the last one that was used, is *given up* if it is uncertain, and *missing* otherwise. Then *reported up to* becomes the last one that was used, if that is higher.

  To be named counts as an event of that run, just before the event itself counts as one of its own run. It doesn't close the run, and it doesn't open a closed one again.
- **CHECK-5. Then its own run.**
  1. If the check doesn't hold the run, it takes it in. The highest number and *reported up to* are then *n* - 1, so 0 if *n* is 1. If *n* is above 1, the numbers below it are a hole, and they are *not checked*.
  2. The first of these that fits gives the answer:
     - *n* is above the highest number: *new*. The numbers between the two are a hole, and *n* is the highest number.
     - *n* lies in a hole: *new*. The hole gets smaller, or becomes two.
     - *n* is below the first number: *can't tell if it came before*.
     - Otherwise: *came before*.
  3. Each number of a hole that is above *reported up to*, and not above the event's confirmed number, is *missing*. Then *reported up to* becomes the confirmed number, if that is higher. This holds whatever the answer was.
- **CHECK-6. Limits.** They hold after each event, the holes first and then the runs. A named run's holes are kept to the limit as soon as its part of the statement is taken in.
  - **16 holes for each run.** If a run has a 17th, also through a statement, the check gives up the lowest one: the numbers in it that are above *reported up to* are *not checked*, and the first number becomes the one after the hole.
  - **100 runs.** The check first takes in everything that the event says. While it then holds more than 100, it forgets one, and never the event's own: closed runs first, and among them, as among the others, the one whose last event lies furthest back. If one event names several runs, the one that ended first counts as the furthest back.
  - **A run that was forgotten and comes back** is taken in like one that was never there. If it was closed, the check no longer knows that. So it can cost another run its place.

## The findings

- **CHECK-7. There are five.** Each names a run and a range of numbers, but for the last two rows and for "there were more runs":

  | Finding | What it says | What it doesn't say |
  | --- | --- | --- |
  | *Missing* | The sender had learned that the hub has these events, and they haven't arrived | That they are lost for good: a late second copy can still arrive. It is then *new*, or *can't tell if it came before* if its hole was given up. "How far this holds" has the false alarms |
  | *Given up* | The sender never learned whether the hub has these events, and they haven't arrived | That they are lost, or that they were ever stored |
  | *Not checked* | Nothing is known about these numbers. Or a statement says that there were more runs than it names; the finding then names the run whose event says so | That anything is missing |
  | *Two events with one number* | The check has delivered another event with this run and number (CHECK-13). It names the run and the number | Which of the two is honest, or why they differ |
  | *Can't tell* | An event with a field of ours has failed, with its place in the partition and the reason of ENV-3 | Which event it was: its fields can't be trusted |

  From the first failed event on, each *missing* also says that it may be a failed event, which did arrive.
- **CHECK-8. Their order.** All findings of an event stand before it. What its statement says comes first: that there were more runs, and then each named run in the statement's order. *Two events with one number* comes next, and then what the event shows of its own run. Within a run, the lowest number comes first, and one finding covers as many numbers in a row as it can.
- **CHECK-9. A number is reported once,** for as long as the check holds its run. If it was *not checked*, it doesn't become *missing* later. *Two events with one number* is no such report: it comes with each event that CHECK-13 delivers so.

## The list of delivered events

By its number alone, the check can't tell a second copy from another event with the same number. With this list, it knows what it has delivered, and **leaves an event out if it has delivered the very same one**. It is the only place where the check takes something away from the program. So everything here leans one way: **if the check isn't sure, the event is delivered.**

These rules need the whole event, and not only what it says of its number. So they work at first for events that Spruit's own reader gives ([decision 0173](../docs/decisions/0173-how-a-program-uses-the-check-and-how-it-compares-events.md)).

- **CHECK-11. When two events are the same, and which can be compared.**
  - Two events are **the same** if they have the same run and the same number, and if they are equal by [EVENT-16](event-model.md#when-two-events-are-the-same) in everything but the hub's sequence number, enqueued time and offset.
  - An event **can be compared** if all of this holds: it is one of ours; whoever read it says that none of its values was dropped (EVENT-14); and each of its texts, the names of its properties and annotations too, can be written in UTF-8. If nobody says whether a value was dropped, it can't be compared. A text with half of a surrogate pair is never mended for this, since two different texts would then look the same.
- **CHECK-12. The list, and how long it lives.**
  - The check keeps the latest events that it delivered: for each the run, the number and a hash of 16 bytes (CHECK-14). There is room for 16,384, and a program can't change that yet. When it is full, the one that went in first goes out. When a run is forgotten, its events stay in the list.
  - **An event is in the list once the check has let it through,** and not once the program is done with it.
  - **So a check is for one read.** Whenever the program begins a read again, a new check begins with it. *For example,* the program gets A 5, fails on it, and begins the read again before A 5. With the old check, A 5 would now be left out, and the program would never deal with it.
  - **Each start of a read makes its own check,** also if a program goes twice through one object that it got for the read, as .NET allows. Where a second start isn't possible, nothing is needed. A test shows it: gone through twice, the object gives every event twice.
  - **It stays the same read, with the same check,** when the reader itself opens the hub again after a break, or goes on from the files to the hub.
- **CHECK-13. What becomes of an event of ours.** First the check does all that CHECK-4 to CHECK-6 say, and has one of the three answers on the number. Then the first of these that fits applies:

  | The case | The event | Said besides |
  | --- | --- | --- |
  | The event can't be compared | It is delivered, and doesn't go into the list | If its number isn't *new*, it is counted as *not compared* |
  | The list has the same event | **It is left out.** It is a *repeat* | It is counted as a repeat |
  | The list has only other events with this run and number | It is delivered, and goes into the list | The finding *two events with one number*, with the run and the number |
  | The list has none with this run and number | It is delivered, and goes into the list | If its number isn't *new*, it is counted as *not compared* |

  - **The event counts for the numbers in each case,** also if it is left out: for the order in which runs are forgotten, for its confirmed number, and for what it says of earlier runs.
  - **The findings of an event that is left out reach the program all the same.** *For example,* a run was forgotten, and then a copy of one of its events comes. The run is taken in anew, with *not checked*, and the event itself is left out.
  - **An event that is left out never moves the program's saved place.** A checkpoint always names an event that was delivered (decision 0125, point 18). *For example,* the program is still at work on A 5 when the second copy comes and is left out. If the place now moved behind the copy and the program stopped, A 5 would be lost. After a restart, if the read brings both copies again, the new check delivers the first and can leave out the second. If the checkpoint names the first copy and the second comes next, the new check delivers the second.
  - **An event that is left out changes nothing in the list.** It doesn't move the entry of the first copy to the end.
  - **The place of the new finding** is behind those on earlier runs, and before those on the event's own run.
  - An event that isn't ours, or that has failed, is always delivered, and never goes into the list.
- **CHECK-14. The hash.** It must not be feasible to make an event with the hash of another one: a match takes an event away.
  - **What it is taken over** is a form of the event as bytes, in which two events that differ never have the same bytes. It is the same in every language. It has these parts in this order. A *length*, a *count* and every other number has eight bytes, the highest first, and a number below zero is in two's complement. A *text* is its length in UTF-8 and then its bytes; `bytes` are the same without UTF-8.

    | Part | How it stands there |
    | --- | --- |
    | The run and the number | The run's 16 bytes, one for each two digits of `spruitrun` from left to right. Then the number |
    | The partition key of the common view | One byte: 0 if there is none, and nothing behind it. 1 if there is one, and then the text |
    | The fields of the properties section | The count of those that are there. Then for each its name as a text, and its value. The name is the hyphenated one, such as `message-id` ([EVENT-10](event-model.md#property-values)) |
    | The application properties | The count of all of them. Then for each its name as a text, exactly as the event has it, and its value |
    | The annotations | The count of all that the common view has. Then for each its name and its value, as with the application properties |
    | The body | One byte: 0 if there is none, and nothing behind it. 1 if there is one, and then the `bytes` |

    **Within each of the three groups, the names rise.** They are compared as their bytes in UTF-8, each byte as a number from 0 to 255, from the first one on. A name that is the beginning of another one comes before it.

    A *value* is one byte for its kind, and then what the table says. A user id is `bytes`, and a group sequence is a `long`.

    | Kind | Byte | Behind it |
    | --- | --- | --- |
    | `null` | 0 | Nothing |
    | `string` | 1 | The text |
    | `long` | 2 | The number |
    | `double` | 3 | Its 64 bits, as a number |
    | `bytes` | 4 | The `bytes` |
    | A time: only the creation time and the expiry time | 5 | The milliseconds since the beginning of 1970 in UTC, as a number. That is exact: a finer time is no value of these fields ([EVENT-10](event-model.md#property-values), step 4) |

  - **The hash** is the first 16 bytes of HMAC-SHA-256 over this form, with a secret key of 32 bytes. The check takes the key from the system's source of random bits when it is made.
  - **If the system gives no random bits, there is no check,** and the read through it fails before its first event. A check that quietly works without its list would promise what it doesn't do. With a key that somebody can guess, strangers could make the lookups slow, and that no honest event is left out would rest on the hash function alone.
  - **The key and the hashes never leave the check:** not into a finding, an error, a log, a debug view or a checkpoint.
- **CHECK-15. What it may cost.** The whole content of an event that can be compared is read once more, for the hash.
  - The entries take 40 bytes each, so 640 KiB with a full list. What it takes to find one comes on top. The list grows with the events, and starts small.
  - **Looking an event up has a fixed bound,** whatever strangers send. They can send thousands of different events with one run and number, so the check never goes through all of those. It looks for the hash, and separately for whether any entry has this run and number.
  - **A match means that run, number and hash are all equal,** though the hash covers the other two. The hashes are compared as plain bytes: nobody shows the check a hash as a proof, so the comparison need not take the same time for each.
  - **Every table keyed by what strangers choose,** the one for run and number too, uses a hash with a secret key.
  - Once its storage has grown, the list takes no memory from the heap for an event.

## How far this holds

- ***Missing* rests on two things:** what the sender said the hub had confirmed, and what the check was given. Nothing is called *missing* because it is late, or because a number was jumped over: until an event says that the hub had confirmed it, the check waits.
- **A loss that the sender knew to be confirmed is reported,** as *missing* or as *not checked*, as soon as an event arrives whose confirmed number or statement covers it. That holds as long as each run and number belongs to one event alone, and nobody sends what the table below names. *Up to where:*
  - **Numbers below the first event are *not checked*** when that event first brings the run into memory.
  - **Nothing is said about the end of a run until something later arrives:** a later event of the run, its closing event, or the first event of the sender's next run. If none ever arrives, for example since the sender crashed, nobody learns of the loss.
  - **If the only event that covers a loss is lost too,** the check can say nothing.
  - **Uncertain numbers of a run that ended with *not known* are never *missing*.** When the statement arrives, those still in unreported holes are *given up*. Those already *not checked* stay so, and if the run isn't held, all its numbers are *not checked*. The sender doesn't know more, and so the numbers can't show it.
- **A new check knows nothing of an earlier one.** After a restart of the program, each run is taken in anew at the first event that arrives, and everything below is *not checked*. So a loss that lies before the first number seen again is only *not checked*. The new check delivers the first copy it sees of an event that the earlier check delivered. It can leave out the next.
- ***Missing* can be a false alarm** in these cases:
  - The first event that the check sees of a run, or sees again after it forgot the run, is a second copy, or stands behind a higher number. What comes after it in number can then lie before the start of the read, or have been delivered already.
  - The event did arrive, but had lost its fields, or they were damaged, or its content type had become that of the structured mode.
  - The sender spread one run over several partitions, for example since it sent by key and not by the partition's id. Each partition then lacks what the others have.
  - The read after a restart isn't the same as the one before. *For example,* the program had 1 and 2 and starts again before 1. The file with 2 has been deleted since, so 1 comes again, and then 3, which says that 2 was confirmed. The program had 2, but the new check hasn't.
- ***Came before* isn't sure to come.** A second copy is *new* if the check began after the first one, or has forgotten the run in between. If its number is below the first one, the answer is *can't tell if it came before*.
- **Copies of a running process** share a run. Their different events have the same numbers, so some are answered with *came before*. Where they differ by CHECK-11, all are delivered. If the event of one is lost, and the other's with the same number arrives before the loss would be reported, it can hide the loss.
- **It is a check against accidents, not against a sender who means harm.** Whoever may send to the hub can do the first and the last two of the following. The others need the name of an honest run, and the names stand in the events. In none of them does the check leave out an event that it hasn't delivered.

  | What they send | What it does to honest runs |
  | --- | --- |
  | Events of many made-up runs, or statements that name them. One event can bring 9 runs, so 12 events between two honest ones are enough | Honest runs are forgotten. Each comes back as *not checked* up to the number before its next event, so losses there are no longer called *missing* |
  | An event of an honest run with a much higher number and confirmed number | A false *missing* up to that number. Real losses up to there bring no finding any more |
  | A statement about an honest run that the check holds, with a high last number | False *missing* or *given up* up to that number. Real losses up to there bring no finding any more |
  | An event with the number that the honest sender gives next | The false one is *new*, and the honest one *came before*. If they differ by CHECK-11, both are delivered, and *two events with one number* comes with the honest one, unless one of them can't be compared or the false one has left the list |
  | An event with the number of one that was lost | That loss is never reported |
  | 17 events of an honest run, with scattered high numbers | There are more than 16 holes, and the lowest is given up. That is where the honest sender is. Its events are then answered with *can't tell if it came before*, and its losses there are *not checked* at most |
  | An event with number 1 of an honest run, before the honest one arrives | The honest event's statement is passed over |
  | Different events of ours that can be compared, until 16,384 of them are delivered. They need no honest run's name | The list has no others any more, so repeats of honest events are delivered |
  | Events that fail | One finding each, and from then on each *missing* has the remark of CHECK-7 |

- **What the list of delivered events can and can't do:**
  - **No event is left out unless this check has let the same one through before.** That holds whoever may send to the hub, as long as nobody can make two events with one hash.
  - **A repeat can still be delivered:**
    - 16,384 other events that can be compared were delivered since the first copy;
    - the check is a new one, for example after a restart;
    - it can't be compared. *For example,* a whole number from 2^63 on in a property is dropped live, and not in a file ([EVENT-13](event-model.md#what-cannot-be-kept)). So an event with one is only compared if both copies come from files;
    - its fields are damaged, so that it has failed.
  - ***Two events with one number* is always true, and doesn't always come.** Two different events had this number. It doesn't say which of them is honest. It needs the first one in the list, and a second one that can be compared.
  - **A stranger can fill the list,** so that repeats are delivered again. They can't make the check leave an honest event out.
  - **Two events can differ in what was sent and still count as the same,** where the common view shows no difference. The program would have got the same content from both. *For example:*
    - a number sent with 32 bits and with 64, a `boolean` true and the number 1, or a `uuid` and the same `string` (EVENT-9);
    - a message id sent as a number, and as its digits (EVENT-11);
    - an annotation whose value is null, and none (EVENT-12);
    - an annotation that has the name of a field that the event has too. The reader leaves such an annotation out without a sign (EVENT-10, step 1).
  - **Not shown yet:** that the hub adds nothing of its own to a stored event that differs between two copies. If it does, an honest repeat brings a false *two events with one number*, and no event is lost. A run on Azure has to show it before the first release.
- **Not for compacted hubs,** which remove events on purpose.
- **The hub's own numbers and Spruit's gap items stay as they are.** The check stands beside them, so one loss can bring a gap item and a finding.

## What an event may cost

- **CHECK-10.** CHECK-15 has what the list of delivered events costs. Without it, the work for one event has a fixed bound: it reaches at most 9 runs, with 16 holes each. While it is dealt with, the check can hold 109 runs, and one hole more than the limit in a run. A hole stays a pair of numbers and is never spread out, since one can cover nine quintillion. The memory has a fixed bound too: by count about 40 KB for a partition with 100 runs of 16 holes, and never more than 50 KB. The list of delivered events comes on top of that (CHECK-15). The answer has a bound as well: one event brings fewer than 500 findings. The list of findings comes on top of that memory, and keeps the room that the largest answer needed. A program that writes each finding to a log pays for that too. Strangers choose the names of runs, so finding a run by its name has to stay cheap whatever the names are: with a plain list of 100, or a table whose hash has a secret key. No event makes the check end with an error. No finding, error or log entry holds a text of the event.

## An example

Run A has three batches: 1 to 3, 4 and 5, and 6. Its fourth batch, 7 and 8, ends as *not known*, so run B begins.

| What arrives | Confirmed number | Answer | Findings before it |
| --- | --- | --- | --- |
| A 1, A 2, A 3 | 0 | *New* | |
| A 5 | 3 | *New* | None yet: nobody has said that the hub has 4 |
| A 6 | 5 | *New* | *Missing:* A 4 |
| A 5 | 3 | *Came before* | None. It is a repeat |
| B 1. It says: A was confirmed up to 6, its last number is 8, and 7 to 8 are uncertain | 0 | *New* | *Given up:* A 7 to 8 |
| A 7 | 6 | *New* | |
| B 1 again | 0 | *Came before* | None: its statement was taken in |
| *The program starts again behind this event, with a new check* | | | |
| B 4 | 3 | *New* | *Not checked:* B 1 to 3 |

The program had B 1 before the restart, but the new check can't know that. So B 1 is among the numbers that it calls *not checked*.

The second A 5 and the second B 1 are the same events as the first ones, so they are left out. A second example shows what else can happen:

| What arrives | Answer on the number | What becomes of it |
| --- | --- | --- |
| A 1, A 2 | *New* | Delivered |
| A 2 again, the same | *Came before* | **Left out:** a repeat |
| A 3, made up by a stranger | *New* | Delivered |
| A 3, the honest one | *Came before* | Delivered, with *two events with one number:* A 3 |
| A 3, the honest one again | *Came before* | **Left out:** the list has both |
| A 2 once more, and one of its values was dropped | *Came before* | Delivered, and counted as *not compared* |
| A 1 again, after 16,384 others | *Came before* | Delivered, and counted as *not compared* |

## Later

The records have these, and this page doesn't:

- **A list as long as the program says** (decision 0136, point 2). For now, it has room for 16,384 events.
- **Events from another client than Spruit's reader** (decision 0173, point 6). They would need the same parts, and a word on whether a value was dropped.
- **The check's memory in the checkpoint** (decision 0125, point 18), so that a restart doesn't begin anew. The list never goes along: the key and the hashes stay in the check (CHECK-14), and a list from before a restart would leave out events that the program hadn't finished.
- **The check inside the stream** (decision 0125, point 16): a function of the program's for the findings that can stop the read, or findings as items.
- **A number of runs that the program chooses,** 9 at least (decision 0125, point 17).
