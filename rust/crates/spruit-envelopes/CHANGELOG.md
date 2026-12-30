# Changelog

Notable changes to the `spruit-envelopes` crate. The format is based on
[Keep a Changelog 1.1.0](https://keepachangelog.com/en/1.1.0/), and the crate's versions follow
[Semantic Versioning 2.0.0](https://semver.org/spec/v2.0.0.html), as Cargo reads it.

The crate is versioned independently of the other crates and of the NuGet packages. Breaking
changes come first in each section.

## [Unreleased]

### Added

- `EventNumbering`, which counts the events that a program sends to one partition. `begin_batch` gives a `NumberedBatch`. Its `add` makes the
  fields of an event as a `WrittenEnvelope`, or refuses the event with an `EnvelopeRefusal`. It answers with `Added`,
  which says whether there was room. Its `send` calls the program's own function, and learns
  from it whether the hub has confirmed the batch. `end_run` sends a closing event in the same way.
- `NotKnown`, `EndRunError` and `RunNameError`, the other errors of these calls.
- The feature `numbering`, on by default, which has all of this and brings the dependency `getrandom`. A crate that only reads can leave it out.
- `read`, which reads the identifier, the run and the number that a sender gave an event, and checks them against the event's
  check value. It asks the program for the event's properties by name, and returns an `Envelope`.
- `Envelope`, with its four results: a `NumberedEvent`, the `CloudEventFields` of a CloudEvent without Spruit's fields, an
  `EnvelopeFailure`, or an ordinary event.
- `Property`, what the program says of one property, and `RunName`, the name of a run.
