# Changelog

Notable changes to the `spruit-eventhubs` crate. The format is based on
[Keep a Changelog 1.1.0](https://keepachangelog.com/en/1.1.0/), and the crate's versions follow
[Semantic Versioning 2.0.0](https://semver.org/spec/v2.0.0.html), as Cargo reads it.

The crate is versioned independently of the other crates and of the NuGet packages. Breaking
changes come first in each section.

## [Unreleased]

### Added

- `CaptureFile`, which reads a Capture file from its bytes. `CaptureFile::blocks` gives its events in blocks,
  and an event is an `EventHubsEvent`. If the file has a fault, the good events before it come first.
- `Timestamp`, a moment in UTC in whole milliseconds. It prints as a date and time, such as
  `2026-12-17T22:21:14.123Z`.
- `ReadError`, why a read gives no more events.
- `CaptureFormatError`, the error for a Capture file that cannot be read, or not to its end, with
  `CaptureErrorKind` for its kind and `CaptureLimitName` for the name of a limit.
