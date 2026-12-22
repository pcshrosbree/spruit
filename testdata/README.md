# Test data

Golden inputs and expected outputs shared by the .NET and Rust test suites. Given the same
inputs, both implementations must produce the same stream items in the same order, wherever
the specification fixes that order. Where it leaves a freedom, as the merge cases do for some
mode changes and gap items, the case's format says what may differ.

Planned contents:

- Small, real Capture blobs (Avro object container files), including one for a Capture window in
  which no events arrived.
- Recorded AMQP messages covering the same range of the partition's events as the blobs.
- The expected item stream for each scenario.

## Contents

| Folder | What it holds | Made how |
| --- | --- | --- |
| [`merge/`](merge/) | Golden merge cases: each source's item stream as input, and the merged stream expected from them ([the merge rules](../spec/merge.md#golden-merge-cases)) | Written by hand from the rules each case's `case.json` names. No Azure was used, and the events are invented |

Expected item streams use the canonical form in [Stream items](../spec/stream-items.md#canonical-form).
In a merged stream, each event, mode change, gap item and `end` line also carries its source
([the merge rules](../spec/merge.md#canonical-form)).

## Rules

Nothing here may contain secrets, connection strings or customer data. Keep each file small;
the whole directory should stay well under a few megabytes.
