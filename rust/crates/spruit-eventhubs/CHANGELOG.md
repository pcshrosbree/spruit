# Changelog

Notable changes to the `spruit-eventhubs` crate. The format is based on
[Keep a Changelog 1.1.0](https://keepachangelog.com/en/1.1.0/), and the crate's versions follow
[Semantic Versioning 2.0.0](https://semver.org/spec/v2.0.0.html), as Cargo reads it.

The crate is versioned independently of the other crates and of the NuGet packages. Breaking
changes come first in each section.

## [Unreleased]

### Added

- The Cargo feature `storage`, on by default. It is there for reading Capture's files from Azure Storage, which no
  program can do yet. It brings Microsoft's storage library, an HTTP client and `tokio`, more than 120 crates in all. On Linux
  and macOS, building them needs a C compiler. A program that reads files from a disk or from memory can turn the
  feature off, and then needs neither.
- `LocalCaptureFile`, which reads a Capture file on a local disk. It decodes one block at a time, so the file
  can be larger than the memory. A fault of the disk or the path is a `ReadError::Io`.
- `CaptureFile`, which reads a Capture file from its bytes. `CaptureFile::blocks` gives its events in blocks,
  and an event is an `EventHubsEvent`. If the file has a fault, the good events before it come first.
- `Timestamp`, a moment in UTC in whole milliseconds. It prints as a date and time, such as
  `2026-12-17T22:21:14.123Z`.
- `ReadError`, why a read gives no more events.
- `CaptureFormatError`, the error for a Capture file whose contents cannot be read, or not to their end, with
  `CaptureErrorKind` for its kind and `CaptureLimitName` for the name of a limit.
