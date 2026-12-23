# Changelog

Notable changes to the `spruit-eventhubs` crate. The format is based on
[Keep a Changelog 1.1.0](https://keepachangelog.com/en/1.1.0/), and the crate's versions follow
[Semantic Versioning 2.0.0](https://semver.org/spec/v2.0.0.html), as Cargo reads it.

The crate is versioned independently of the other crates and of the NuGet packages. Breaking
changes come first in each section.

## [Unreleased]

### Added

- `CaptureFormatError`, the error for a Capture file that is refused, with `CaptureErrorKind` for its
  kind and `CaptureLimitName` for the name of a limit. No public call returns it yet.
