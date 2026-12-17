# Test data

Golden inputs and expected outputs shared by the .NET and Rust test suites. Both
implementations must produce identical item streams from the same inputs.

Planned contents:

- Small, real Capture blobs (Avro object container files), including an empty window.
- Recorded AMQP messages covering the same range as the blobs.
- The expected item stream for each scenario.

Nothing here may contain secrets, connection strings or customer data. Keep each file small;
the whole directory should stay well under a few megabytes.
