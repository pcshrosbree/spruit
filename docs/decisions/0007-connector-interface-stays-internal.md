# 0007. Keep the connector interface internal until a second connector exists

- **Status:** Accepted
- **Date:** 2026-12-16
- **Deciders:** Peter Shrosbree

## Context

Spruit's [architecture](../design/architecture.md) has a broker-agnostic core and, below it,
connectors that know about one broker each. Event Hubs is the only connector planned for now;
Kafka is the most likely second one ([Other brokers](../design/other-brokers.md)).

An interface designed from one implementation tends to encode that implementation's quirks:
here, an integer position, a blob archive and AMQP seams. Other brokers differ in exactly those
places. Their positions are strings or compound ids, their cold storage is often hidden behind
the broker, and their timestamps can go backwards. Once published, an interface is hard to
change.

## Decision

- The connector interface is not designed up front. The Event Hubs reader is built concretely,
  and the boundary between it and the core stays internal.
- The interface is extracted and published only when a second connector is written, so that it
  reflects two real implementations.
- Until then, the internal boundary must not rule out what
  [mixed-broker groups](../design/other-brokers.md#mixed-broker-groups) need from every
  connector: a monotone merge time, a common envelope, tagged positions and watermarks with the
  same meaning.

## Consequences

- The Event Hubs reader can be shaped by what the spikes find, without a public contract in
  the way.
- Nobody outside the project can write a connector until the second one exists.
- Extracting the interface later costs a refactor of the Event Hubs connector.
