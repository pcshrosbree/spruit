# Spike C results: retention and the seam

> *First look, 17 and 18 December 2026. A hub with 1-hour retention removed events
> in steps about an hour apart, and kept some for nearly two hours. A receiver started at a
> position the hub no longer kept began at the oldest event it did keep, with no error. A
> receiver took about a second from opening to its first event. In events stored between 18 and 23
> December, enqueued times never went backwards and no sequence number was skipped. The questions
> still open are in [#12](https://github.com/pcshrosbree/spruit/issues/12).*

These are observations from one set-up over a few hours, at low load. They are not bounds.
Set-up, producer and machine are as on [spike A's results](spike-a.md#set-up-and-machine). The
retention and expired-start results are from one hub, `seam`: 2 partitions, 1-hour retention,
an event every 5 seconds. The receiver timings are from `seam` and `spikes`.
[The last section](#enqueued-times-and-sequence-numbers) is a later count over stored events, from
several days and from a run with more load.

## Runs

Commands run from the repository root. `FOLDER` is the Capture fetch of 18 December 00:40 UTC,
made with `python spikes/capture/fetch_capture.py OUT`
([spike A's runs](spike-a.md#runs)).

| When (UTC) | What | Command |
| --- | --- | --- |
| 17 Dec 22:39 to 18 Dec 00:40 | Each partition's oldest and newest retained sequence numbers, every 10 minutes | `python spikes/live/seam_props.py` |
| 18 Dec 00:40 | Look up the enqueued times of those sequence numbers in Capture | `python spikes/capture/seq_time.py FOLDER seam PARTITION SEQ...` |
| 18 Dec 00:42 | Take the positions (sequence number, offset, enqueued time) to start from out of Capture | `python spikes/live/seam_positions.py FOLDER POSITIONS.json` |
| 18 Dec 00:44 | Start a receiver at positions the hub no longer keeps | `python spikes/live/probe_expired.py POSITIONS.json` |
| 18 Dec 03:45 | Time from opening a receiver to its first event, 5 runs per hub | `python spikes/live/probe_open.py` |

All reads were read-only, with the Python SDK (`azure-eventhub` 5.15.1), consumer group
`$Default`.

## Retention

The oldest retained event of each partition, read every 10 minutes. The table shows when it
changed and the enqueued time of the new oldest event:

| Changed | Partition 0 | Partition 1 |
| --- | --- | --- |
| before 22:39, the first reading | 21:14:30.532 (sequence 34) | 21:14:10.206 (sequence 38) |
| between 23:09:55 and 23:19:58 | 22:14:27.174 (sequence 316) | 22:13:57.111 (sequence 459) |
| between 00:10:11 and 00:20:13 | 23:14:44.334 (sequence 598) | 23:13:58.221 (sequence 880) |

- Events were removed in steps about an hour apart; each step fell between two readings, as the
  table shows. The new oldest events after each step were enqueued near 14 minutes past the
  hour on both partitions, so the steps cut the stream at about the same point each hour.
- At the last reading before the first step, 23:09:55, partition 0's oldest retained event had
  been enqueued at 21:14:30, about 1 hour 55 minutes earlier.
- Each step came about an hour after the newest event it removed, as closely as 10-minute
  readings can show. Some events were kept much longer than the hour, so retention is not an
  exact age; whether an event can go a little before the hour, these readings cannot tell.

One model fits these readings: the hub keeps events in segments of about an hour, and removes a
segment once its newest event is older than the retention. It is a model, not a fact. Whether
the segment length is fixed, depends on traffic or scales with retention is not known.

## A start at a position the hub no longer keeps

Partition 0, when its oldest retained event was sequence number 598 and its newest 1019:

| Start requested | First event delivered |
| --- | --- |
| sequence number 588 (no longer kept), inclusive | 598, no error |
| sequence number 0, inclusive | 598, no error |
| the offset of 588, inclusive | 598, no error |
| the enqueued time of 588, inclusive | 598, no error |
| the sequence number, offset or enqueued time of 598, inclusive | 598 |
| sequence number 598, exclusive | 599 |

Whichever way an expired position was named, the receiver began at the oldest event the hub
kept, and reported nothing. The last two rows are controls at a kept position. This is what one client returned in one run; the AMQP filter it sent and the
hub's exact answer were not inspected.

On 24 December, two .NET AMQP libraries gave the same answer for a removed sequence number,
inclusive ([renewal run](renewal-run.md#a-start-at-a-removed-event)).

Don't take the row on the enqueued time of 598 for a rule. In a later run, an inclusive start at exactly an
event's time left the event out in two cases of three, each asked five times
([hub run](hub-run.md#a-start-at-an-events-time)).

Event 598 as delivered live had the same offset and the same millisecond enqueued time as its
Capture record.

## Opening a receiver

From opening a fresh client, starting inclusively at the partition's oldest event, to the first
event delivered: on `seam` partition 0 a median of 1.08 seconds (1.06 to 1.25), on `spikes`
partition 0 a median of 1.00 seconds (0.95 to 1.22), 5 runs each. The timer starts just before a
new client starts receiving and stops at the first event, so it covers the connection, the
authorisation exchange and opening the link. All runs shared one credential, which an untimed
request for the partition's properties had already used; whether any run also fetched a new
Entra ID token was not measured.

## Enqueued times and sequence numbers

*Counted on 23 December 2026, in Capture files.* Two questions of
[#12](https://github.com/pcshrosbree/spruit/issues/12) can be asked of events that are already
stored: can enqueued time go backwards within a partition, and do sequence numbers skip? For each
partition, every sequence number was taken once and the numbers were put in order. Then each event was
compared with the one before it, by its number and by the milliseconds in `x-opt-enqueued-time`. No
number was stored with two different times.

| Events from | Partitions | Events | Time went backwards | Same millisecond as the event before | Numbers skipped |
| --- | --- | --- | --- | --- | --- |
| `seam`, 18 to 22 December | 2 | 67,696 | 0 | 0 | 0 |
| `spikes`, 18 to 22 December | 4 | 399,408 | 0 | 60,930 | 0 |
| One file from each of the four hubs of the [large-bodies run](large-bodies.md), 23 December | 4 | 158,458 | 0 | 158,034 | 0 |

- **Neither was seen in 625,552 comparisons.** That doesn't show that they can't happen. Skipped
  numbers have been seen in production
  ([Platform facts](../../docs/design/platform-facts.md#observed-behaviour-not-in-the-documentation)),
  and Spruit's design allows for both
  ([decision 0026](../../docs/decisions/0026-merge-time-is-a-running-maximum.md),
  [invariant 3](../../docs/design/invariants.md)).
- **Many events in a row can share one millisecond,** so enqueued time alone doesn't put a
  partition's events in order. In the busiest second, one partition took 16,820 events.
- **What this doesn't cover:** other tiers, a partition that moves to another machine, and a hub
  after a failover. The script that counted is not in the repository.

### From one Capture file to the next

On 24 December we counted again, over all the Capture files that we had kept of `seam` and `spikes`,
and over those of four short runs that aren't in the table above. A pair is two files of one
partition that follow each other and hold events; empty files between them are left out.

| Files from | Partitions | Files | Files with events | Events | Pairs | Steps other than 1 |
| --- | --- | --- | --- | --- | --- | --- |
| `seam` and `spikes`, 17 to 24 December | 6 | 12,095 | 12,095 | 814,971 | 12,089 | 0 |
| Four short runs, 23 and 24 December | 101 | 1,770 | 212 | 1,378 | 115 | 0 |

- **In all 12,204 pairs, the later file began with the number after the earlier file's last one.**
  No number was skipped inside a file either. Almost all of this rests on `seam` and `spikes`: of the
  short runs' partitions, only 17 gave a pair.
- **What this doesn't show:** that the hub never skips. The hubs were small, and only our own
  programs sent to them. A partition whose Capture stops gives no pair after that, so this count
  can't see what is missing there.
- **To count again:** take each Capture file once, decode a partition's files in the order of their
  names, leave out the empty ones, and compare each `SequenceNumber` with the one before it, across
  the files' borders too. The count noticed when we left out one file, and when we left out one
  event.
