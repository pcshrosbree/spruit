# The load generator

> *Sends a chosen number of events, made from a seed, to one partition of an Event Hubs hub, and writes a manifest of what it sent. The same seed, indexes and body size always give the same events. **It sends real events to a real hub, and they cost money.***

It sent the events of [spike B](../results/spike-b.md) and of [the run with large and small events](../results/large-bodies.md). Those runs used a
larger tool that this was taken from: its `loadgen` command is this tool, with the same options and the same events.

## What you need

- The .NET SDK that [`global.json`](../../global.json) names.
- An Event Hubs namespace of your own, with a hub. [Setting it up](../README.md#setting-it-up) makes one.
- The role Azure Event Hubs Data Sender on the namespace or the hub. The tool also asks for the partition's last sequence number, before and after it
  sends. Whether Data Sender alone always allows that [is not settled](../results/roles-and-token-run.md#what-stays-open). If it is refused, the events are sent all the same, but
  the manifest says `unverifiable`. Data Receiver as well, or Data Owner instead, covers both.

## Running it

Sign in with `az login`. Then, from the repository root, this sends 1,000 events of 1,024 bytes to partition 0. Replace `NAME` and `HUB` with your
own:

```sh
dotnet run --project spikes/load-generator/LoadGenerator -c Release -- --namespace NAME.servicebus.windows.net --hub HUB --partition 0 --identity cli --seed 1 --count 1000 --manifest ../load-1.json
```

**What it costs** depends on the tier, the number of events and their size, and on Capture if the hub has it: see
[Event Hubs pricing](https://azure.microsoft.com/pricing/details/event-hubs/). Nothing asks before sending. The events stay in the hub until its retention removes them.

| Option | Meaning |
| --- | --- |
| `--namespace`, `--hub`, `--partition` | Where to send. Always needed; nothing is taken from the environment |
| `--identity` | How to sign in: `cli` for the Azure CLI's active account, `managed` for the machine's system-assigned managed identity, or `service-principal`, which needs `SPRUIT_TENANT`, `SPRUIT_CLIENT` and `SPRUIT_CERT` ([what they hold](../README.md#running-the-tools)). The other two refuse to start if any of the three is set |
| `--seed` | A whole number that decides, with each event's index and the body size, what the events hold |
| `--count` | How many events to send |
| `--manifest` | The file to write: a new one in a folder that exists, outside any git checkout, because it names your namespace |
| `--start-index` | The index of the first event, 0 if not given |
| `--batch-events` | The most events in a batch. If not given, only the size of a batch limits it |
| `--body-bytes` | The size of every event's body: a multiple of 8 from 8 to 1,000,000; 1,024 if not given. The largest need a hub that takes events of 1 MB |

**To go on after a run that stopped,** read its manifest. A batch in doubt may be in the hub already, so look there for its indexes first. Then run the tool
again with the same seed and body size, the next missing index as `--start-index`, the number of events that are left as `--count`, and a new `--manifest`.

**`SPRUIT_EXPIRES`** is an environment variable that you may set to the time when your set-up is due to be deleted, such as `2027-01-05T00:00:00Z`; it needs a
UTC offset. From then on the tool starts no batch, and it cancels a send that is still waiting. A send that the service has already begun may still arrive.
Without it, the tool sends until it has finished.

The exit code is 0 if the manifest says `sent`, 1 if it says anything else or could not be written, and 2 if an option or a setting was refused, in which
case nothing was sent. If the manifest could not be written, the tool prints what was accepted and what is in doubt.

## The events

Each event has a body of random-looking bytes and ten application properties of types that both the .NET SDK and Capture can carry. The properties `spruit-seed` and
`spruit-index` say which event it is. Everything in an event follows from the seed, its index and the body size, by the rule in
[`EventGenerator.cs`](LoadGenerator/EventGenerator.cs), so anyone can make the same events again. The tests hold fixed hashes for the rule.

## The manifest

A JSON file, written at the end of the run, also after a failure. It holds:

- the seed, the version of the rule, the body size, and the numbers of events asked for and accepted;
- the indexes of the first and last accepted event, and those of a batch in doubt: one whose send began and did not finish, so that the hub may or may not
  have it;
- the namespace's name, the hub and the partition;
- the partition's last sequence number before and after the run, and what follows from them, in `verification`:

  | Value | Meaning |
  | --- | --- |
  | `sent` | Every event was accepted, and the partition grew by at least that many. `expectedFirstSequence` and `expectedLastSequence` say where they are |
  | `incomplete` | Fewer events were accepted than asked for |
  | `mismatch` | The partition grew by fewer events than were accepted |
  | `unverifiable` | A sequence number could not be read, or a batch is in doubt |

- why the run stopped early, if it did, the expiry, and when it started and finished;
- the command line, and the versions of the tool and of the two Azure packages.

Other senders' events can lie between a load's own, and an event can be there twice: the SDK sends a batch again if it gets no answer in time. To be sure of a load, read the range and
check each event's seed and index.
