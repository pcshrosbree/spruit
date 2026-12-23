# Spruit.EventHubs

Spruit.EventHubs is the [Spruit](https://github.com/pcshrosbree/spruit) package that reads from
Azure Event Hubs. It is designed to read each partition as one continuous stream: old events from
the Capture archive in Azure Storage, recent ones from the hub over AMQP. It switches between the
two sources as often as it needs to. Each switch is called a seam. At each seam, it checks for
continuity; if it cannot prove continuity there, it reports a gap.

**Status: early development.** The only public types are those of
the error for a Capture file that is refused. No public call gives it yet.

Spruit's .NET packages are licensed under the [MIT licence](https://github.com/pcshrosbree/spruit/blob/main/dotnet/LICENSE).
