# Receive loops for the native AOT check

> *Two small receive loops, one for each .NET AMQP library, and `check_aot.py`, which publishes them for `net10.0` with native AOT and reads the compiler's warnings. `just spikes-aot-check` runs it; the [spikes README](../README.md) says what that needs. This page says where the settings that the loops send to a hub are documented.*

The rule for a warning is in [spike D's results](../results/spike-d.md), "Check 1".

| Setting | Documented in |
| --- | --- |
| Port 5671 with TLS, SASL `ANONYMOUS`, the `$cbs` node, the `put-token` request, the token type and the reply's status code | [AMQP protocol guide](https://learn.microsoft.com/azure/service-bus-messaging/service-bus-amqp-protocol-guide) |
| How the token is made, and the form of its audience, `sb://NAMESPACE/HUB` | [Authenticate with shared access signatures](https://learn.microsoft.com/azure/event-hubs/authenticate-shared-access-signature) |
| The partition's path and the filter's text | [AMQP with IoT Hub](https://learn.microsoft.com/azure/iot-hub/iot-hub-amqp-support), on its built-in event hub |
| The offset `-1` for the beginning of a partition | [`EventHubConsumerClient`](https://learn.microsoft.com/python/api/azure-eventhub/azure.eventhub.eventhubconsumerclient), `starting_position` |
| The filter's name and code | [Apache's AMQP filters](https://svn.apache.org/repos/asf/qpid/trunk/qpid/specs/apache-filters.xml) |
| `com.microsoft:epoch` and `com.microsoft:enable-receiver-runtime-metric` | [`@azure/core-amqp`](https://learn.microsoft.com/javascript/api/@azure/core-amqp/), `Constants` |

The loops have not run against a hub, so nothing here shows that it accepts these settings.
