# 0081. Several Capture files of one second, and which names belong to a partition

> *When Capture closed several files of a partition within one second, it put `_1`, `_2` and so on behind the name. Spruit takes such files for the partition's, and orders them by that number. A name that almost fits is passed over with a warning. A format is refused if a file of another hub or partition could have the same name by it.*

- **Status:** Superseded in part by [0089](0089-further-files-of-one-second-count-in-every-name-format.md)
- **Date:** 2026-12-25
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0059](0059-a-hubs-settings-are-plain-data.md) (point 4, which name formats are accepted), [0070](0070-a-file-that-cannot-be-read-ends-the-read.md) (points 11 and 12, when a name matches and which file comes before another) and [0079](0079-which-files-stay-settled-at-a-restart.md) (point 3, which file comes before another)
- **Issue:** [#28](https://github.com/pcshrosbree/spruit/issues/28)

## Context

Capture names a file after its namespace, hub and partition and a date and time down to the second. The owner of the hub can change the format, and the program then gives it to Spruit. Until now, the rules took it for granted that a partition has no two files of one second.

In [a run under full load](../../spikes/results/capture-files-run.md#several-files-with-the-same-second), with Capture's smallest limit on a file's size, up to seven files of one partition fell into one second. They were called `25.avro`, `25_1.avro`, `25_2.avro` and so on. The first always had the plain name, no number was left out, and the sequence numbers rose with the endings. Microsoft's pages do not mention this. So this decision rests on what we saw:

- **Seen:** the ending with the default format, up to `_6`.
- **Assumed:** that it goes on in the same way from `_7` on, and in every other format that ends with the second.
- **Not known:** where the ending goes in a format that does not end with the second. It can stand right before `.avro` there too, or behind the second.

A reader that knows only the plain name would leave most files of such a second out. One that sorts names by their characters would put `25_10.avro` before `25_2.avro`.

## Decision

1. **A file belongs to a partition if its whole name consists of three things:** the format, filled in; then nothing, or `_` and a whole number from 1 on without a leading zero; then `.avro`. The ending and `.avro` are no part of the format that a program gives. The format is filled in with this namespace, hub and partition, and with the digits 0 to 9 for the date and time: four for the year, and two for each other field. A partition's number has no leading zero. The reader does not check whether a date exists.

   **The ending counts only in a format that ends with `{Second}`.** In every other one, only the plain names are files for now, and one with an ending is a name that almost fits (point 5). A guess could give a file to the wrong partition, and nothing would tell. In `…/{Second}_{PartitionId}`, `14_1_2.avro` is the third file of partition 1 if the ending stands before `.avro`, and the second file of partition 2 if it stands behind the second. Once the place has been seen, a new decision can let the ending count there.
2. **The files of a partition are ordered by the date and time in the name, from the year down to the second, and within a second by the ending:** first the plain name, then by the number, as a number and not by its characters. That holds for every format, also for one whose names do not sort by time. The order in which a listing gives the names does not count.
3. **A number that is left out, or an ending without the plain name, is no fault.** The order is clear. Whether events are possibly missing is shown by the step in the sequence numbers, as between any two files ([decision 0071](0071-a-step-between-two-files-is-a-possible-gap.md)). If the order of the endings were ever another one, a read that goes from one of the files to the next would end with an error at the number that does not rise. A search for a start could miss it (ITEM-19, "Open").
4. **"Before" means before in this order,** also where a rule speaks of names that sort: for a late file (decision 0070, point 12) and at a start at the newest event ([decision 0079](0079-which-files-stay-settled-at-a-restart.md), point 3). So a new `25_10.avro` comes after `25_9.avro`. A second is never known to be complete: a reader that lists again looks once more at the second of the last file from which it has given an event.
5. **A name that almost fits is passed over, with a warning that gives the name.** A name that is no file by point 1 almost fits in two cases:
   - The name begins with the format, filled in whole for this partition, and then ends, or goes on in another way than point 1 says. Examples are `25_01.avro`, `25 (1).avro` and `25.avro.bak`. If the format ends in the partition or the namespace, a character with which that could go on does not count, whatever then follows: `10.avro` is no warning for partition 1. (Behind partition 0 every character counts, since no number begins with 0 and goes on.) Neither does a name that fits another partition, or another hub of the namespace, also with an ending before `.avro`. Otherwise a reader would warn about sound files of others: in `…/{PartitionId}0`, the file `100.avro` of partition 10 begins with `10`, the name for partition 1.
   - The name would fit if a `_` and one or more digits right behind the second were taken out. For this test, an ending before `.avro` is allowed in every format. So the reader also notices a file that has its ending there. Here it warns also if the name fits another hub: in `…/{Second}_{EventHub}/{PartitionId}`, `14_1_orders/0.avro` can be a file of `orders`, or the plain file of a hub `1_orders`.

   The warning comes once for each name in a read, and not at each listing. The reader remembers only a limited number of such names. If there are more, it says so once, and warns about no further name in that read.
6. **Every other name is passed over without a word,** such as those of other hubs and partitions. The reader sees only the name. So it also warns about a file that has nothing to do with Capture, if its name almost fits: `25.txt` beside `25.avro`. An entry that storage lists as a folder is no file, whatever its name. If no name in a listing fits, decision 0070, point 11, holds as before.
7. **Spruit refuses a format by which a file of this hub's partition and a file of another partition, or of another hub in the same namespace, can have the same name.** The reader could not tell them apart, and a program could get events of another hub. Spruit finds that out when the program sets the format, together with the namespace and the hub, and without a request:
   - It reads the format twice side by side, one character at a time. In one reading the hub has its own name, in the other any name made of the characters that Event Hubs allows. How long a name and how great a partition's number can be is left out of account. The partition can be any, and so can the digits of the date and time. The ending is allowed right before `.avro` in every format, also where point 1 does not let it count yet. Otherwise a format could be accepted now and have to be refused once the ending counts there.
   - If both readings can get to the end together after a hub's name or a partition's number has ended at different places, one name fits two sources. The format is refused, and the error says why.
   - If the format does not end with the second, there is one more test: a plain name of this hub must not be one of another source with an ending behind the second. By `…/{Second}_{EventHub}/{PartitionId}`, `14_1_orders/0.avro` is the plain file of a hub `1_orders`, and perhaps the second file of `orders`. So the hub `1_orders` cannot use this format, and `orders` can. This concerns only names in which a number and a `_` can stand behind the second.
   - Each of the nine fields stands in the format once. One with a field twice is refused as well. We know of nobody who uses one, and the test would need more than this. Outside the fields, a format has no `{` or `}`. What decision 0059 says about the other characters stays.

   | Refused, with the hub `orders` | One name for two sources |
   | --- | --- |
   | `…/{Second}/{EventHub}` | `orders_1`: the second file of `orders`, if the ending counts there, or the first of `orders_1` |
   | `…/{Second}/{EventHub}_{PartitionId}` | `orders_0_1`: partition 0 of `orders`, or partition 1 of `orders_0` |
   | `{EventHub}{PartitionId}/…` | `orders10`: partition 10 of `orders`, or partition 0 of `orders1` |

   Clear, and accepted, are for example the default, `{EventHub}_{PartitionId}_{Year}_…_{Second}`, and `{EventHub}{Day}/…`.

## Consequences

- **The rules on late files now hold for every format.** So far, they held only for formats whose names sort by time.
- **Point 7 looks at one format and one namespace.** Two cases stay open, and [Known limitations](../design/known-limitations.md#a-blobs-name-gave-its-windows-start) names both:
  - *Two namespaces that write into one container.* With `{Namespace}-{EventHub}/…`, hub `c` of namespace `contoso-b` and hub `b-c` of `contoso` have the same names. Such a container is safe if `{Namespace}` stands alone in the first part of the path.
  - *Files in one container that were written by different formats,* by two hubs, or by one hub whose format has been changed. Each format can be clear, and both can still give one name. Such files belong in containers or folders of their own.
- **In a format that does not end with the second, the further files of a second are left out for now,** with a warning for each up to the limit of point 5. At a low load that hardly matters. Under a high one it can be most of the events. The place of the ending is to be looked at in Azure. Before a decision lets the ending count in such formats, it has to look at one more thing: two *numbered* names can still be the same. If the ending stands behind the second, then by `…/{Second}{PartitionId}`, `14_112.avro` is a file of partition 2 or of partition 12.
- **Whoever already has files in a refused format cannot read them with Spruit,** also if there is no second hub. Spruit cannot see whether there is one. That can be allowed later without breaking a program.
- **Sometimes only the warning tells of a file that was passed over.** A gap item comes only from a check that has something to compare: the events before and after the file, or a checkpoint's event, or what the hub says. If there is nothing, as when the file is the last one, no gap item comes.
- **No file has to be opened to find the order.**
- **The specification gets a rule for names and their order,** ITEM-23, and shared cases with names alone, which both languages can run without storage.

**Not settled here:** what a listing of an account with folders gives ([#28](https://github.com/pcshrosbree/spruit/issues/28)); what stands in the place of `{Namespace}` if the program uses an alias, and whether Capture writes the names in the upper and lower case that the program gives, which is what point 1 expects ([#34](https://github.com/pcshrosbree/spruit/issues/34)); and how the reader finds a time in formats whose names do not sort by time ([#10](https://github.com/pcshrosbree/spruit/issues/10)).

## Alternatives considered

- **For point 5: end the read with an error.** No file with such a name could be overlooked. But one stray copy in the folder would stop every read that comes to it.
- **For point 5: say nothing.** A gap item can still come, but nobody would learn why, and without one the loss would be silent.
- **For point 7: accept every format, and warn in the documentation.** Whoever overlooks that can get events of another hub, and often nothing would show it.
- **For point 7: refuse by a simple rule,** such as every format in which the hub's name is not followed by `/`. It is easier to explain. But it refuses formats that are clear, such as `{EventHub}_{PartitionId}_{Year}_…`.
- **For point 7: count other namespaces too.** Then `{Namespace}-{EventHub}/…` would be refused whenever the two names together can also be split at another hyphen, even if only one namespace writes into the container.
- **Order the files of one second by their first sequence number.** It needs no assumption about the endings. But the reader would have to open every such file before it could give the first event of that second.
