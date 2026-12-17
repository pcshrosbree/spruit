# Test data

Golden inputs and expected outputs shared by the .NET and Rust test suites. Given the same
inputs, both implementations must produce the same stream items in the same order.

Planned contents:

- Small, real Capture blobs (Avro object container files), including one for a Capture window in
  which no events arrived.
- Recorded AMQP messages covering the same range of the partition's events as the blobs.
- The expected item stream for each scenario.

Nothing here may contain secrets, connection strings or customer data. Keep each file small;
the whole directory should stay well under a few megabytes.
