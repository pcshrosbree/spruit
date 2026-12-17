# 0007. Keep the connector interface internal until a second connector exists

- **Status:** Accepted
- **Date:** 2026-12-16
- **Deciders:** Peter Shrosbree

## Context

Spruit's [architecture](../design/architecture.md) has a broker-agnostic core and, below it,
connectors that know about one broker each. Event Hubs is the only connector planned for now;
Kafka is the most likely second one ([Other brokers](../design/other-brokers.md)).

An interface designed from one implementation tends to encode that implementation's quirks.
For Event Hubs, those are an integer position, a blob archive and the AMQP seams where the reader
moves between the archive and the hub. Other brokers differ in those places: their positions
are strings or compound ids, and their cold storage is often hidden behind the broker. They
differ elsewhere too: a Kafka record's timestamp can go backwards within a partition. Once
published, an interface is hard to change.

## Decision

- The connector interface is not designed up front. The Event Hubs reader is built as a concrete
  implementation, and the boundary between it and the core stays internal.
- The interface is extracted and published only when a second connector is written, so that it
  reflects two real implementations.
- Until then, the internal boundary must not rule out what
  [mixed-broker groups](../design/other-brokers.md#mixed-broker-groups) need from every
  connector:
  - a monotone merge time, one that never goes backwards;
  - a common event envelope;
  - positions tagged with their connector;
  - watermarks with the same meaning in every connector.

## Consequences

- The Event Hubs reader can be shaped by what the spikes (early experiments against the real
  service) find, without a public contract in the way.
- Until the second connector exists, there is no public interface that anyone outside the
  project can write a connector against.
- Extracting the interface later requires a refactor of the Event Hubs connector.
