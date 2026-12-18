# Spike C results: retention and the seam

> **TL;DR:** First look, 17 and 18 December 2026. A hub with 1-hour retention removed events
> in steps about an hour apart, and kept some for nearly two hours. A receiver started at a
> position the hub no longer kept began at the oldest event it did keep, with no error. A
> receiver took about a second from opening to its first event. The questions still open are
> in [#12](https://github.com/pcshrosbree/spruit/issues/12).

These are observations from one set-up over a few hours, at low load. They are not bounds.
Set-up, producer and machine are as on [spike A's results](spike-a.md#set-up-and-machine). The
retention and expired-start results are from one hub, `seam`: 2 partitions, 1-hour retention,
an event every 5 seconds. The receiver timings are from `seam` and `spikes`.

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
