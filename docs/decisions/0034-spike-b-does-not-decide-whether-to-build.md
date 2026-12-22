# 0034. Spike B's result does not decide whether Spruit is built

> *Before measuring, the project said that spike B would decide whether to build Spruit: if reading Capture blobs was less than 2 times as fast as
> a tuned receiver, the work would stop. On Premium, which decided, the result was about 1.9 times. The maintainer withdrew the rule after seeing that result, and
> Spruit goes on, for reasons that don't depend on speed. Speed becomes something to measure and improve.*

- **Status:** Accepted
- **Date:** 2026-12-22
- **Deciders:** Peter Shrosbree
- **Issue:** [#11](https://github.com/pcshrosbree/spruit/issues/11)

## Context

The roadmap made spike B the gate for the whole library. Spruit was to exist because reading Capture blobs should be much faster than reading the hub.
The rule was published on the roadmap and on [#11](https://github.com/pcshrosbree/spruit/issues/11) before anything was measured. It took one
partition of a Premium hub, with decoding included, and compared three runs that read Capture blobs with three runs of a tuned receiver from the
official Event Hubs SDK. The ratio was the median events per second of the blob reads, divided by the receiver's median. It counted only if all three pairs of
runs passed the comparison checks, and they did.

| Ratio | Meaning |
| --- | --- |
| 5 or more | Go |
| At least 2, and below 5 | The maintainers decide |
| Below 2 | Stop |

The measured ratio is **1.895**: a median of 39,716 events per second from the blobs, against 20,954 through the receiver. One of the three pairs
of runs came out just above 2, at 2.029, but the rule used the medians. [Spike B's results](../../spikes/results/spike-b.md) give the runs behind the
ratio, and the set-up.

**By the rule, that means stop.**

On a Standard hub, blob reads were about 25 times as fast as the receiver. The rule said in advance that Standard was for comparison only, and the
cause of the difference was not investigated.

## Decision

1. **The rule is withdrawn.** Whether Spruit is built no longer depends on spike B's ratio. It would go on even if the two paths were equally fast.
2. **The result stands as measured.** The rule was withdrawn after the result was seen, not before. Spike B did not pass, and nothing in the
   documentation may say or suggest that it did.
3. **Spruit goes on for three reasons that don't depend on speed.** All three were in the [overview](../design/overview.md) before the measurement:
   - Capture keeps events for as long as the storage account keeps the blobs, long after the hub has removed them.
   - Blob reads don't count against the hub's limits on readers, and don't use its egress allowance. A consumer that accepts running about one Capture
     window behind the hub can read from the blobs alone.
   - A consumer that needs both sources gets one stream, and doesn't have to stitch two together by hand.
4. **Speed is something to improve and measure, not a condition.** [Performance](../design/performance.md) lists what to try, such as parallel ranged
   reads within a blob and fetching further ahead. A statement about Spruit's speed cites a measurement.

## Consequences

- The roadmap, the README and the design pages no longer say that blob reads are expected to be much faster, or that spike B decides.
  The README, the roadmap, the platform facts and the performance page give the measured figures for both tiers.
- **On Premium, speed alone may not be a reason to choose Spruit.** The measured gain on one partition is smaller than the project expected, and how much
  the planned techniques would add is not known. On Standard the gain was large, but one measurement whose cause is unknown is no promise.
- **No measurement stands ready to stop the project.** Whether the three reasons are worth the work is a judgement.
- **Withdrawing a rule after seeing its result has a cost.** A reader may give less weight to the next pass mark that this project fixes in advance.
- **Decision [0009](0009-rust-output-is-columnar.md) gives speed as the library's reason to exist.** This record withdraws that reason, and changes nothing
  that 0009 decides.

## Alternatives considered

### Stop, as the rule said

It would have kept the promise made before measuring. But the rule tested only speed, and the three reasons above hold at any ratio.

### Keep the rule, and measure again with a faster reader

The spike's reader was a simple one, and a better one might pass. But changing the reader until it passes would make the rule mean nothing. Faster readers will be measured
for their own sake.

### Set a lower pass mark

A mark chosen now would be chosen in the knowledge that the result meets it.

## References

- [Spike B's results](../../spikes/results/spike-b.md): the measurement
- [Performance](../design/performance.md): what the spike's reader did, and the techniques still to try
