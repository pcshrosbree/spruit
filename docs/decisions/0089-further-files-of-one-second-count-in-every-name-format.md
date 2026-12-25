# 0089. Further files of one second count in every name format

> *When several files of a partition had the same second in their names, Capture put `_1`, `_2` and so on right before `.avro` of the further ones. We have seen that in the default format and now in one that ends with the partition. Decision 0081 let such files count only if the name format ends with the second. Now the number counts in every format. In case that is wrong for some format, and the number stands behind the second there, Spruit refuses a few more formats, so that a program does not get the events of another hub of the namespace.*

- **Status:** Accepted
- **Date:** 2026-12-25
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0081](0081-several-capture-files-of-one-second.md) (point 1, in which formats the ending counts; point 5, the second case of a name that almost fits; and point 7, which formats are refused)
- **Issue:** [#28](https://github.com/pcshrosbree/spruit/issues/28)

## Context

[Decision 0081](0081-several-capture-files-of-one-second.md) lets the number, which it calls the ending, count only in a format that ends with `{Second}`. For any other, it could stand right before `.avro` or right behind the second, and a guess could give a file to the wrong partition. So the rule passes such files over, with a warning. Under a high load that can be most of the events. The record says that a new decision can let the ending count once its place has been seen.

**It has been seen in one more format,** `…/{Second}_{PartitionId}`, in the [Data Lake run](../../spikes/results/data-lake-run.md#several-files-with-the-same-second-in-another-format). 173 of 262 files with events fit only an ending right before `.avro`. 60 had the plain name, and 29 fit both places. The endings went up to `_5`, and the sequence numbers rose with them.

**Decision 0081 asked for one more thing:** whether two names with an ending can still be the same. If both endings stand before `.avro`, they cannot, for a hub and a format that Spruit accepts: the test in point 7 allows an ending there for both sources, and refuses the format if they can share a name.

## Decision

1. **The ending counts in every format that Spruit accepts,** right before `.avro`. So by `…/{Second}_{PartitionId}`, `14_1_2.avro` is the third file of partition 1. What an ending is, and the order of the files, stay as decision 0081 says.
2. **A name that is a file of another partition of this hub is passed over without a word,** also if it would fit this partition with a number behind the second. Otherwise the reader of partition 2 would warn about `14_1_2.avro`, a sound file of partition 1.
3. **The reader still warns about a name that would fit this partition if a `_` and one or more digits right behind the second were taken out,** and that fits no partition of this hub as it stands. By `…/{Second}/{PartitionId}`, that is `14_1/0.avro`. It warns also if the name fits another hub.
4. **Spruit refuses a few more formats,** so that a program does not get the events of another hub if the ending stands behind the second after all. Like point 7 of decision 0081, this looks at one format and one namespace. Until now, a plain name of this hub could not be one of another source with the ending behind the second. Now no name of this hub, with an ending before `.avro` or without, may be one of *another hub* with the ending behind the second. This holds for formats that do not end with the second. An example is `{Namespace}/{Year}/{Month}/{Day}/{Hour}/{EventHub}{Second}1_{Minute}_{PartitionId}`: `orders141_11_12_1.avro` would be a file of the hub `orders`, or of a hub `orders1`. A format that ends with the second is not touched, and neither is one in which the hub's name stands between two `/`. Spruit refuses such a format also if the other hub does not exist, since it cannot see that. All formats that decision 0081 gives as examples of clear ones stay clear. The program sees the refusal as before: when it sets the format, before any request, with the reason.

## Consequences

- **The names that we have seen fit the rule:** with endings in the default format and in the one that ends with the partition, both on ordinary storage accounts. The run on Data Lake Storage Gen2 had the default format and a low load.
- **For all other formats, the place of the ending is an assumption.** If it stood behind the second in one of them, this would follow:
  - *In many formats,* the name fits no partition of this hub, and the reader leaves the file out with the warning of point 3. In `{Second}{PartitionId}`, two partitions could then even have a file of the same name.
  - *If another number comes right behind the second and a `_`,* as in `{Second}_{Minute}`, the file could go to the wrong place in the order. If that number is the partition's, it could go to another partition of the same hub. If there is no such partition, no reader would take it. Often nobody would warn. A gap item, or an error at a number that does not rise, comes only if a later check has something to compare. And if a file stands too late in the order, a start or a restart can pass over an earlier file that holds the event that it looks for, without a word.
- **No rule rests on the order of a listing.** With folders, storage lists names in another order. The reader orders them itself, as before.
- **The shared cases on names change:** three get another answer, and three are new. No library runs them yet.

**Not settled here:** where the ending goes in other formats, such as one with the hub behind the second. Nobody has seen that.

## Alternatives considered

- **To let it count only in formats that end with `{Second}` or with `{Second}_{PartitionId}`.** It assumes less: only that the fields before these make no difference. But in all other formats a reader would leave out the numbered files, which can be most of them under a high load, until somebody has looked at that format.
- **To leave it as it is.** In the format of the run, the reader would leave out 202 of the 262 files with events, although we know whose they are.
- **To keep the test of formats as it was.** It is one condition less. But if the assumption were wrong, a program could get events of another hub, and often nothing would show it.
- **To drop the test for the place behind the second.** By `…/{Second}_{EventHub}/{PartitionId}`, a hub `1_orders` could then be read. But nobody has seen the number in such a format. It can be allowed later without breaking a program.
