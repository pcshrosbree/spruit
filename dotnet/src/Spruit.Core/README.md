# Spruit.Core

The broker-independent core of [Spruit](https://github.com/pcshrosbree/spruit), a client library
that reads each Azure Event Hubs partition as one continuous stream: old events from the Capture
archive in Azure Storage, recent ones from the hub over AMQP.

This package will hold the event type, the stream items a reader yields, partition groups and
their deterministic merge, and the interfaces for coordination and checkpoint storage. It knows
nothing about any particular broker; the Event Hubs reader is in `Spruit.EventHubs`.

**Status: early development.** The package has no public API yet.

Spruit's .NET packages are licensed under the MIT licence.
