# Spruit.EventHubs

The Azure Event Hubs reader of [Spruit](https://github.com/pcshrosbree/spruit). It reads each
partition as one continuous stream: old events from the Capture archive in Azure Storage, recent
ones from the hub over AMQP. It moves between the two as often as it needs to, proves continuity
at each seam, and reports any gap it cannot prove away.

**Status: early development.** The package has no public API yet.

Spruit's .NET packages are licensed under the MIT licence.
