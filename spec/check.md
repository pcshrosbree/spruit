# The check: what a reader learns from the numbers of events

> *A sender can number its events. This page says what a reader makes of the numbers: which are missing, which came before, and what nobody can know. It covers one partition, read from one place on. Nothing here takes an event away from the program or brings one back.*

> **Status:** specified as a first step. It is built in .NET and in Rust, as an internal part of `Spruit.Envelopes` and `spruit-envelopes` that no program can use yet. The shared lists of events are in [`testdata/envelopes/check.jsonl`](../testdata/envelopes/check.md). The rules rest on [decision 0125](../docs/decisions/0125-spruit-can-send-events-and-number-them.md), points 14 to 17 and 19, [decision 0136](../docs/decisions/0136-only-the-same-event-is-left-out-as-a-repeat.md), point 4, and [decision 0140](../docs/decisions/0140-envelopes-counts-the-events-that-it-writes.md), point 4. "Later" at the end lists what these records have and this step doesn't. How a number stands in an event is on [the page on the format](envelopes.md), and how a sender counts is on [the page on counting](counting.md).

## Terms

- **Check:** the object that follows these rules, for one partition.
- **Run, number:** as on [the page on counting](counting.md#terms). A sender numbers the events of a run from 1.
- **Confirmed number:** the event's `spruitconfirmed`. The hub had confirmed every number of the run up to this one when the event's batch was first sent.
- **Statement:** what the first event of a new run says about earlier runs (`spruitended`, [ENV-4](envelopes.md#what-a-reader-makes-of-an-event)). For each, it gives the confirmed number, the last number that was used, and the numbers whose fate the sender doesn't know, here called **uncertain**.
- **To hold a run:** the check has it in its memory.
- **Arrived:** the check has been given an event of ours with this run and number since it last took the run in.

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
  | *Came before* | One has. It can be a second copy, or another event with the same number: this step doesn't compare them |
  | *Can't tell if it came before* | The number lies below those that the check still judges (CHECK-6) |

  **The event is the program's in every case, and *came before* is no reason to leave it out.** Copies of a running process, or a false event that came first, can give one number to two different events. A program that left out the second would lose a real one.

  The check also counts: the events of each result of ENV-3, those of each of these three answers, and the runs that it has forgotten. If it has counted no event of ours, then its silence means nothing.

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

- **CHECK-7. There are four.** Each names a run and a range of numbers, but for the last row and for "there were more runs":

  | Finding | What it says | What it doesn't say |
  | --- | --- | --- |
  | *Missing* | The sender had learned that the hub has these events, and they haven't arrived | That they are lost for good: a late second copy can still arrive. It is then *new*, or *can't tell if it came before* if its hole was given up. "How far this holds" has the false alarms |
  | *Given up* | The sender never learned whether the hub has these events, and they haven't arrived | That they are lost, or that they were ever stored |
  | *Not checked* | Nothing is known about these numbers. Or a statement says that there were more runs than it names; the finding then names the run whose event says so | That anything is missing |
  | *Can't tell* | An event with a field of ours has failed, with its place in the partition and the reason of ENV-3 | Which event it was: its fields can't be trusted |

  From the first failed event on, each *missing* also says that it may be a failed event, which did arrive.
- **CHECK-8. Their order.** All findings of an event stand before it. What its statement says comes first: that there were more runs, and then each named run in the statement's order. Its own run comes next. Within a run, the lowest number comes first, and one finding covers as many numbers in a row as it can.
- **CHECK-9. A number is reported once,** for as long as the check holds its run. If it was *not checked*, it doesn't become *missing* later.

## How far this holds

- ***Missing* rests on two things:** what the sender said the hub had confirmed, and what the check was given. Nothing is called *missing* because it is late, or because a number was jumped over: until an event says that the hub had confirmed it, the check waits.
- **A loss that the sender knew to be confirmed is reported,** as *missing* or as *not checked*, as soon as an event arrives whose confirmed number or statement covers it. That holds as long as each run and number belongs to one event alone, and nobody sends what the table below names. *Up to where:*
  - **Numbers below the first event are *not checked*** when that event first brings the run into memory.
  - **Nothing is said about the end of a run until something later arrives:** a later event of the run, its closing event, or the first event of the sender's next run. If none ever arrives, for example since the sender crashed, nobody learns of the loss.
  - **If the only event that covers a loss is lost too,** the check can say nothing.
  - **Uncertain numbers of a run that ended with *not known* are never *missing*.** When the statement arrives, those still in unreported holes are *given up*. Those already *not checked* stay so, and if the run isn't held, all its numbers are *not checked*. The sender doesn't know more, and so the numbers can't show it.
- **A new check knows nothing of an earlier one.** After a restart of the program, each run is taken in anew at the first event that arrives, and everything below is *not checked*. So a loss that lies before the first number seen again is only *not checked*.
- ***Missing* can be a false alarm** in these cases:
  - The first event that the check sees of a run, or sees again after it forgot the run, is a second copy, or stands behind a higher number. What comes after it in number can then lie before the start of the read, or have been delivered already.
  - The event did arrive, but had lost its fields, or they were damaged, or its content type had become that of the structured mode.
  - The sender spread one run over several partitions, for example since it sent by key and not by the partition's id. Each partition then lacks what the others have.
  - The read after a restart isn't the same as the one before. *For example,* the program had 1 and 2 and starts again before 1. The file with 2 has been deleted since, so 1 comes again, and then 3, which says that 2 was confirmed. The program had 2, but the new check hasn't.
- ***Came before* isn't sure to come.** A second copy is *new* if the check began after the first one, or has forgotten the run in between. If its number is below the first one, the answer is *can't tell if it came before*.
- **Copies of a running process** share a run. Their different events have the same numbers, so some are answered with *came before*. If the event of one is lost, and the other's with the same number arrives before the loss would be reported, it can hide the loss.
- **It is a check against accidents, not against a sender who means harm.** Whoever may send to the hub can do the first and the last of the following. The others need the name of an honest run, and the names stand in the events. The check takes no event away in any of them.

  | What they send | What it does to honest runs |
  | --- | --- |
  | Events of many made-up runs, or statements that name them. One event can bring 9 runs, so 12 events between two honest ones are enough | Honest runs are forgotten. Each comes back as *not checked* up to the number before its next event, so losses there are no longer called *missing* |
  | An event of an honest run with a much higher number and confirmed number | A false *missing* up to that number. Real losses up to there bring no finding any more |
  | A statement about an honest run that the check holds, with a high last number | False *missing* or *given up* up to that number. Real losses up to there bring no finding any more |
  | An event with the number that the honest sender gives next | The false one is *new*, and the honest one *came before* |
  | An event with the number of one that was lost | That loss is never reported |
  | 17 events of an honest run, with scattered high numbers | There are more than 16 holes, and the lowest is given up. That is where the honest sender is. Its events are then answered with *can't tell if it came before*, and its losses there are *not checked* at most |
  | An event with number 1 of an honest run, before the honest one arrives | The honest event's statement is passed over |
  | Events that fail | One finding each, and from then on each *missing* has the remark of CHECK-7 |

- **Not for compacted hubs,** which remove events on purpose.
- **The hub's own numbers and Spruit's gap items stay as they are.** The check stands beside them, so one loss can bring a gap item and a finding.

## What an event may cost

- **CHECK-10.** The work for one event has a fixed bound: it reaches at most 9 runs, with 16 holes each. While it is dealt with, the check can hold 109 runs, and one hole more than the limit in a run. A hole stays a pair of numbers and is never spread out, since one can cover nine quintillion. The memory has a fixed bound too: by count about 40 KB for a partition with 100 runs of 16 holes, and never more than 50 KB. The answer has a bound as well: one event brings fewer than 500 findings. The list of findings comes on top of that memory, and keeps the room that the largest answer needed. A program that writes each finding to a log pays for that too. Strangers choose the names of runs, so finding a run by its name has to stay cheap whatever the names are: with a plain list of 100, or a table whose hash has a secret key. No event makes the check end with an error. No finding, error or log entry holds a text of the event.

## An example

Run A has three batches: 1 to 3, 4 and 5, and 6. Its fourth batch, 7 and 8, ends as *not known*, so run B begins.

| What arrives | Confirmed number | Answer | Findings before it |
| --- | --- | --- | --- |
| A 1, A 2, A 3 | 0 | *New* | |
| A 5 | 3 | *New* | None yet: nobody has said that the hub has 4 |
| A 6 | 5 | *New* | *Missing:* A 4 |
| A 5 | 3 | *Came before* | |
| B 1. It says: A was confirmed up to 6, its last number is 8, and 7 to 8 are uncertain | 0 | *New* | *Given up:* A 7 to 8 |
| A 7 | 6 | *New* | |
| B 1 again | 0 | *Came before* | None: its statement was taken in |
| *The program starts again behind this event, with a new check* | | | |
| B 4 | 3 | *New* | *Not checked:* B 1 to 3 |

The program had B 1 before the restart, but the new check can't know that. So B 1 is among the numbers that it calls *not checked*.

## Later

The records have these, and this step doesn't:

- **A list of the latest delivered events** (decision 0136). With it, the check tells a second copy from another event with the same number. It leaves the copy out, and reports the other as *two events with one number*. This step does what that record says for an event that isn't in the list: it delivers it.
- **The check's memory in the checkpoint** (decision 0125, point 18), so that a restart doesn't begin anew.
- **The check inside the stream** (decision 0125, point 16): a function of the program's for the findings that can stop the read, or findings as items.
- **A number of runs that the program chooses,** 9 at least (decision 0125, point 17).
