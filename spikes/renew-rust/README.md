# Spike D's renewal run in Rust

> *`spike-renew receive` opens one receiver link with [`fe2o3-amqp`](https://crates.io/crates/fe2o3-amqp), puts a new token on the open connection at an interval, or only the first one as the control, and records what happens. It made the Rust rows of [the renewal run of 24 December 2026](../results/renewal-run.md). It draws no conclusion.*

The question is from [decision 0010](../../docs/decisions/0010-amqp-transport.md): how mature is the CBS support of `fe2o3-amqp`? CBS is the exchange that puts a token on a connection. Its support is in a crate of its own, `fe2o3-amqp-cbs`, which calls itself experimental.

Since that run, only comments and tests have changed, and a mode for tests was taken out. The run was not repeated.

## Running it

| Option | Default | What it sets |
| --- | --- | --- |
| `--auth sas` or `--auth entra` | Required | The sign-in |
| `--namespace` | `SPRUIT_FQNS` | The namespace's host name |
| `--hub` | Required | The event hub |
| `--partition`, `--group` | `0`, `$Default` | What to read |
| `--epoch` | None | The link's epoch. Event Hubs then ends the group's links to this partition that have no epoch or a lower one |
| `--from N` or `--latest` | The oldest event | Where to start: at sequence number N, or after the last event |
| `--duration` | `75m` | How long to watch |
| `--renew-every`, or `--no-renew` for the control | `5m` | When a new token is put |
| `--sas-lifetime` | `60m` | How long each shared access signature is valid. Its expiry is cut to whole seconds, so two that are made within a second can be the same |
| `--expiry-grace` | `10m` | How long after its token's expiry a control has to be watched |
| `--timeout` | `1m` | The limit for opening the connection, for opening the link, and for each token |
| `--evidence-limit-mb` | `256` | The log's limit |

A duration is a whole number above zero with `ms`, `s`, `m` or `h`, and at most 7 days. `--library fe2o3-amqp` and `--mode renew` may be given, and are the only values. The sign-in comes from variables:

- **Shared access signature (SAS):** `SPRUIT_SAS_KEY_NAME`, and one of `SPRUIT_SAS_KEY` and `SPRUIT_SAS_KEY_FILE`.
- **Entra ID:** `SPRUIT_TENANT`, `SPRUIT_CLIENT` and `SPRUIT_CERT`, a PEM file with the certificate and its RSA key in PKCS #8 form. Signing in with the Azure CLI's account is not supported. A token is asked for anew each time and not kept, so each renewal puts another one.

The exit code is 0 when the evidence was recorded, 3 when the run is inconclusive, and 2 for a usage error.

**When a run counts as recorded:** the link or its connection had ended by the last look, or the watch ended after the first token's expiry; for a control, after that expiry and the `--expiry-grace`. The time that counts is that of `window-end`. A run is inconclusive in any case if it couldn't open the link, if its log was full, if one of its tasks failed or didn't finish in time, or if something below says so.

## Its records

Each line on standard output is a JSON object. The first, `start`, has the settings, with the namespace and the sign-in as digests only. The last, `run`, has the result and, if it is inconclusive, `why`. Those between are `evidence`, each with its `event`, the system clock's time in `utc`, and in `mono` the microseconds since the start:

| Event | What it says |
| --- | --- |
| `credential-wait`, `credential` | A token was ready; or none was, and `condition` says why |
| `cbs-request`, `cbs-reply` | A token is about to be put, with its expiry; and what became of it: `accepted`, `refused` with the hub's `statusCode`, `timeout`, `transport` or `unknown` |
| `link-open`, `window-start`, `window-end` | The link is open; the watch began and ended |
| `grant`, `grant-failed` | Credit was given; or the grant just recorded was not sent, as the link had ended |
| `delivery` | An event arrived. With `decodeFailed`, it could not be decoded; it still counts |
| `receive-error` | The receive call failed, and the link is still open or its state isn't known. Such a run is inconclusive |
| `link-close`, `connection-close` | It ended. `condition` is the hub's, and for a link that ended with its connection the connection's. `exception` is the name of the Rust error's variant. `afterObservation` is true after the last look |
| `connection-state` | The last look, 2 seconds after `window-end` |
| `evidence-limit` | The log is full. Later records are only counted |

- **No text from the hub is written,** because it could echo a token. A condition that isn't on the program's list is `other`. A description becomes one of five kinds, in `reason`, and the words of a fixed list that it holds, in `reasonWords`.
- **An arrival or an ending is stamped once the waiting receive call has returned and no other record is being written.** The library has no callback for either. So a stamp can be a little late. To compare records, take `mono`: a line can stand after one with a later time.
- **"Evidence recorded" is no verdict.** With a long interval or a short watch, a run can end so without a renewal. Whether tokens were renewed is for the reader of the `cbs-reply` records to say.
- **The program closes nothing before its last look,** so an ending recorded before it is a real one. After it, any ending but the program's own closing makes the run inconclusive: it may have come just before.
- **A renewal starts only if its whole `--timeout` fits before the end of the watch,** give or take 0.1 seconds.
- **When the connection ends before the link is open, the run is inconclusive,** and there may be no `connection-close`.

**What the records can't tell apart:**

- A reply counts as the answer to the token just put. The run has one request open at a time, and puts no other after one that failed.
- A reply to a token that arrives just as the connection is lost can be recorded as `transport`, without its status.
- If the hub closes the connection or ends the session without an error at the moment when the program closes, that can pass for the program's own closing.

## Where its settings are documented

| Setting | Documented in |
| --- | --- |
| Port 5671 with TLS, SASL `ANONYMOUS`, the `$cbs` node, the `put-token` request, the token types and the reply's status code | [AMQP protocol guide](https://learn.microsoft.com/azure/service-bus-messaging/service-bus-amqp-protocol-guide) |
| How a SAS token is made | [Authenticate with shared access signatures](https://learn.microsoft.com/azure/event-hubs/authenticate-shared-access-signature) |
| The partition's path and the filter's text | [AMQP with IoT Hub](https://learn.microsoft.com/azure/iot-hub/iot-hub-amqp-support), on its built-in event hub |
| `-1` and `@latest` for the beginning and the end of a partition | [`EventHubConsumerClient`](https://learn.microsoft.com/python/api/azure-eventhub/azure.eventhub.eventhubconsumerclient), `starting_position` |
| The filter's name and code | [Apache's AMQP filters](https://svn.apache.org/repos/asf/qpid/trunk/qpid/specs/apache-filters.xml) |
| `com.microsoft:epoch`, and the scope of an Entra ID token | [`@azure/core-amqp`](https://learn.microsoft.com/javascript/api/@azure/core-amqp/), `Constants` |

**One differs from its document:** the token's audience is `amqp://NAMESPACE/HUB`. Microsoft's pages give `sb://` or `http://` for the resource of a SAS token. The hub accepted every token that the program put with this form in the renewal run.

## The library's commands

The program [`library-commands`](src/library_commands.rs) writes the commands of AMQP that Spruit's own Rust code sends, with this spike's library. Spruit's tests compare theirs with [them](../../testdata/amqp/README.md). It connects to nothing.

## Tests

`just spikes-renew-rust-test` runs the unit tests, then the program against [the fake hub](../amqp/peer/), which shares no code with `fe2o3-amqp`. For that it builds the program with the feature `test-harness`, which lets it connect to a port on this machine, without TLS or with a certificate of the test's own. The build for a real hub does not have the feature.

**Not tested here:** a sign-in to Entra ID, which only the renewal run has shown, and an error of the receive call that is no ending.

The [`Dockerfile`](Dockerfile) builds the image that such a run uses.
