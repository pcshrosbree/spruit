# Changelog

Notable changes to Spruit's NuGet packages, `Spruit.Core`, `Spruit.EventHubs` and
`Spruit.Envelopes`. The format is based on [Keep a Changelog 1.1.0](https://keepachangelog.com/en/1.1.0/), and each package's
versions follow [Semantic Versioning 2.0.0](https://semver.org/spec/v2.0.0.html).

The packages are versioned independently of each other and of the Rust crates, so a release's
heading names the package and its version, such as `## [Spruit.Core 0.1.0] - YYYY-MM-DD`. In
`[Unreleased]`, each entry starts with the package it changes. Breaking changes come first in
each section. The Rust crates keep their own changelogs, beside each crate.

## [Unreleased]

### Added

- `Spruit.Envelopes`: `EventNumbering`, which numbers the events that a program sends to one partition with a
  client of its own. `NumberedBatch` gives each event its number and the properties to set, and calls the
  program's function that sends. `EndRunAsync` ends a run with a closing event.
- `Spruit.Envelopes`: `SendOutcome` and `SendOutcomeUnknownException`, which say what became of a send, and
  `EnvelopeRefusedException`, for an event that can't get a number.
- `Spruit.Envelopes`: `Envelope.Read`, which reads the identifier and the number that a sender gave an event,
  and says if they are damaged.
- `Spruit.EventHubs`: `CaptureFile.ReadEventsFromFile`, which gives the events of a Capture file on a local
  disk. It decodes one block at a time, so the file can be larger than the memory. A fault of the
  disk or the path is one of .NET's own exceptions, such as `IOException`.
- `Spruit.EventHubs`: `CaptureFile.ReadEvents`, which gives the events of a Capture file from its bytes, as
  `EventHubsEvent`, one after the other. If the file has a fault, the good events before it come first.
- `Spruit.EventHubs`: `CaptureFormatException`, the error for a Capture file whose contents cannot be
  read, or not to their end, with `CaptureError` for its kind and `CaptureLimitName` for the name of a limit.
- `Spruit.EventHubs`: `CaptureFile.ReadEventsFromFileAsync`, which gives the events of a Capture
  file on a local disk and leaves the thread free while it waits for the disk. Each step of the disk
  may take five minutes, or as long as the program says.
- `Spruit.EventHubs`: `TooManyPendingReadsException`, for an asynchronous read that is refused
  because too many earlier ones still wait for the disk.
- `Spruit.EventHubs` depends on `Azure.Storage.Blobs`, for reading Capture's files from Azure
  Storage, which is still planned. With it come 20 packages in all on .NET 10, and 12 on .NET 11.
- `Spruit.EventHubs` depends on `Microsoft.Azure.Amqp`, for reading live events from a hub, which is still
  planned. It brings no other package.
