# Guide

> **Status:** three pages exist, on evaluating Spruit, on delivery and on the limits of reading a Capture file. The rest of the guide will be published with the reader of a partition.
> What exists so far is in the [API reference](../api/index.md).

The guide will show how to read a partition's history from the Capture files and then continue
with live events from the hub. It will also cover starting at a sequence number or a time,
handling gaps, merging the streams of a partition group (a set of partitions) into one stream,
and storing checkpoints. Every example will be shown in C#, F# and Rust, in tabs. CI will compile
every example, so an example cannot drift from the API it shows.

If you decide whether your company can use Spruit, begin with [Evaluate Spruit for your company](evaluate.md).
To learn which events can come twice or be missing, read [What Spruit promises about delivery](delivery.md).
If you read a Capture file today, see [Limits when you read a Capture file](limits.md).

Until the guide is published, the [concepts](../../../design/README.md) describe how Spruit is
meant to work, and the [decision records](../../../decisions/README.md) explain why it is
designed that way.

Contributors: the [documentation guide](../../../contributing/documentation.md) sets out how
guide pages and their examples are written.
