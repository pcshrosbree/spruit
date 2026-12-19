# Spruit.Core

Spruit.Core is the broker-independent core of [Spruit](https://github.com/pcshrosbree/spruit).
Spruit is a client library that reads each Azure Event Hubs partition as one continuous stream:
old events from the Capture archive in Azure Storage, recent ones from the hub over AMQP.

This package will define the event type and the stream items a reader yields. It will also define
partition groups. A partition group is a set of partitions, and Spruit.Core will merge each
group's streams into one stream deterministically. It will define the interfaces for coordination
and for checkpoint storage. The Event Hubs reader will be in `Spruit.EventHubs`.

**Status: early development.** The package has no public API yet.

Spruit's .NET packages are licensed under the [MIT licence](https://github.com/pcshrosbree/spruit/blob/main/dotnet/LICENSE).
