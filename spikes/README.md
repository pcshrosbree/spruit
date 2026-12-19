# Spikes

> **TL;DR:** Spikes are short experiments against the real Event Hubs service that answer the
> questions in the [roadmap](../ROADMAP.md#1-spikes) before the library is built. Their code
> lives here, held to lighter checks than the library, and each spike's results page gives the
> command, the machine and the date of every result.

Spike code answers questions; it is not part of Spruit. It sits outside the Rust workspace and
the .NET solution and cannot be packed or published.

## What is here

| Path | What it is |
| --- | --- |
| [`setup/phase1.json`](setup/phase1.json) | The Azure Resource Manager template of the test set-up the spikes ran on (see [The test set-up](#the-test-set-up)) |
| [`producer/`](producer/) | The slow producer that feeds the test hubs a varied stream, and its container image |
| [`capture/`](capture/) | Spike A: fetch Capture blobs, decode them, check the decoding against a standard Avro library, and report what the files contain |
| [`live/`](live/) | Spikes A and C: read the hubs live and compare with what was sent and what Capture stored |
| [`dotnet-probe/`](dotnet-probe/) | The same probes in .NET, for a second client's view of the exact AMQP types |
| [`results/`](results/) | One page per spike: the command, machine, date and result of each run |
| [`requirements.txt`](requirements.txt) | The Python packages, each pinned to one exact version |

## The lighter checks

Spike code must be formatted, build and lint clean, and pass the repository checks:
`just lint-python` (ruff, with [`ruff.toml`](ruff.toml)) and `just spikes-check` (the C#
format check and build). CI runs both on Linux.

It is exempt from the library's rules: doc comments on public items, the rule that a change
lands in both implementations, coverage, the hot-path rules, public-API tracking, and the
Windows and macOS CI legs.

## Languages

Spike code may be Python, unlike Spruit's own tooling, which keeps the rule in
[Scripts and tools](../docs/contributing/git-workflow.md#scripts-and-tools). The producer and the
Capture and live tools are Python. A spike whose result depends on the exact AMQP type or
section of a value is better written in C# or Rust, where a message can be set and read whole:
[`dotnet-probe/`](dotnet-probe/) is the first.

The Python packages are pinned to exact versions in [`requirements.txt`](requirements.txt), and
the producer's image pins its base image by digest. The producer and the probes import the
Event Hubs SDK's private `_pyamqp` module to send typed values, and any release may move it.

## The test set-up

[`setup/phase1.json`](setup/phase1.json) records the set-up the spikes ran on: a Standard
namespace with one throughput unit and local (SAS) authentication off, three hubs with Capture
to a storage account with shared-key access off, through a user-assigned managed identity. It
creates the storage account, its container, the namespace and the hubs. The managed identity,
its role and the service principal's roles come first, from a set-up script that comes with the
contributor page for setting up Azure, [#14](https://github.com/pcshrosbree/spruit/issues/14).
The template has been tried once from scratch, on Linux: an owner ran that script in Docker,
signing in through the browser, to make a fresh resource group with the identities and roles;
the service principal then deployed the template into it; and Capture wrote the test events to
blobs. It is still a record of the live set-up, not yet a contributor's recipe.

The tools that contact Azure are the producer, `capture/fetch_capture.py`, the probes in
`live/` (apart from `compare_live.py` and `seam_positions.py`) and the .NET probe; the others
read local files. Those
that contact Azure sign in with Microsoft Entra ID, either as the Azure CLI's active account
(`az login`) or as a service principal with a certificate. Each takes its settings from the
environment:

| Variable | Meaning |
| --- | --- |
| `SPRUIT_FQNS` | For the tools that use Event Hubs: the namespace's host name, `NAME.servicebus.windows.net` |
| `SPRUIT_STORAGE` | For `capture/fetch_capture.py`: the storage account's blob endpoint, `https://NAME.blob.core.windows.net` |
| `SPRUIT_CONTAINER` | For `capture/fetch_capture.py`: the Capture container |
| `SPRUIT_TENANT` | For a service principal only: the Entra ID tenant |
| `SPRUIT_CLIENT` | For a service principal only: its application (client) id |
| `SPRUIT_CERT` | For a service principal only: path to a PEM file holding the certificate and its private key |

Set all three service-principal variables, or none; an empty value counts as unset. With none
set, the tools use the Azure CLI's active account, so the CLI must be installed where they run;
`az account show` tells you which account and tenant that is. With all three set, they sign in
as the service principal. A tool given only some of them refuses to start, so that a mistyped
name does not switch identity. The tools that send events (the producer, `live/probe_once.py`,
`live/probe_header.py` and the .NET probe's `send`) need Azure Event Hubs Data Sender on the
namespace; the ones that read events or partition properties need Data Receiver; Data Owner
covers both. `capture/fetch_capture.py` needs Storage Blob Data Reader on the container.

```sh
python3 -m pip install -r spikes/requirements.txt
```

The producer runs until it is stopped. On the host it follows the same rule as the other tools:
with the three service-principal variables unset it sends as the Azure CLI's active account, and
with all three set, as the service principal. The Azure CLI's account is read again whenever a
token is renewed, so keep the same account active while it runs. Stop it with Ctrl-C:

```sh
az login
az account show
export SPRUIT_FQNS=NAME.servicebus.windows.net
unset SPRUIT_TENANT SPRUIT_CLIENT SPRUIT_CERT
python3 spikes/producer/producer.py
```

It can also run in its container ([`producer/Dockerfile`](producer/Dockerfile)), as the service
principal only: the image has no Azure CLI, and a container cannot see a sign-in made on the
host. The container takes `SPRUIT_FQNS`, `SPRUIT_TENANT` and `SPRUIT_CLIENT` from the
environment, so export both ids again if you unset them for the host run; the image sets
`SPRUIT_CERT` to `/in/sp-cert.pem`, where the certificate is mounted. Mount the
folder that holds it read-only at `/in`, and run as your own user so that the container can read
the certificate. It runs until the container is stopped (`docker stop spruit-producer`):

```sh
docker build -t spruit-producer spikes/producer
docker run -d --name spruit-producer --restart unless-stopped --read-only \
  --tmpfs /tmp --memory 256m --user "$(id -u):$(id -g)" -e HOME=/tmp \
  -e SPRUIT_FQNS -e SPRUIT_TENANT -e SPRUIT_CLIENT \
  -v /absolute/path/to/cert-folder:/in:ro spruit-producer
```

Replace `/absolute/path/to/cert-folder` with the host folder that holds `sp-cert.pem`; a bare
name such as `CERT-FOLDER` would be taken as a Docker volume.

## Known limits

The tools are experiment code, written for the runs on the results pages. These gaps are known
and left open, because none affects a recorded result:

- `live/compare_live.py` takes the Capture side from the blobs in the folder, not from
  `list.json`, so a blob missing from the folder goes unnoticed. In the recorded comparison the
  window's Capture records ran without a break, sequence numbers 98 to 154.
- `dotnet-probe/probe.cs receive` can exit 0 once an event numbered `TO` or later arrives, even if
  that event lies beyond `TO` or the read began after `FROM`; `send` exits 0 even if some cases
  failed to send. In each recorded read that finished, the first event printed was `FROM` and the
  count matched the range asked for; the read that reached event 113 threw a
  `SerializationException`, and the Python-sent window was read in two ranges around it, as the
  results page says. Every recorded send reported no failed case.
- `live/compare_live.py` stops if a live event of a property-type probe lacks the `p-value`
  property, and shortens long decoded values in its report. The recorded property-type probes
  all carry `p-value` (the section probes have none and are not compared that way), and in the
  four value and sequence bodies compared by hand the report still showed every element.
- `capture/show_schema.py` decodes only each file's header, but reads a growing prefix of the
  file to find it, so it may read record blocks too. That does not change the schemas it counts.
- `capture/avro_dump.py` does not check the byte size given with a negative-count map or array
  block. The fetched Capture files hold no such blocks, and `fastavro` agreed with it on every
  record.

## Care with results

Capture blobs, probe output and the reports the tools generate name the namespace and the
storage account. Do not commit them. Results pages name a blob by its path with the namespace
removed.

Some probe events cannot be received by one SDK or the other. `azure-eventhub` 5.15.1 (Python)
stalled at two of them, a decimal128 application property it sent itself and an AMQP character
property the .NET SDK sent. A reader started before either reconnected again and again,
delivered the event just before it over and over and nothing after it, and passed no error to
its error callback. `Azure.Messaging.EventHubs` 5.12.2 (.NET) threw on
a map-valued application property the Python SDK sent. `live/probe_once.py` and the .NET probe
send such events on purpose, and they stay in the hub until its retention removes them, so
start a reader after them. [Spike A's results](results/spike-a.md#what-the-sdks-did) give the
events and the upstream reports.
