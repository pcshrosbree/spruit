# Spikes

> *Spikes are short experiments against the real Event Hubs service that answer the
> questions in the [roadmap](../ROADMAP.md#1-spikes), before the code that depends on the answers is built. Their code
> lives here, held to lighter checks than the library, and each spike's results page gives the
> command, the machine and the date of every result. One more page has a trial of storage libraries against a server
> of our own, whose programs are not here.*

Spike code answers questions; it is not part of Spruit. It sits outside the Rust workspace and
the .NET solution and is in none of its packages.

## What is here

| Path | What it is |
| --- | --- |
| [`setup/spruit-spikes.json`](setup/spruit-spikes.json) | The Azure Resource Manager template that sets up the spikes' Azure resources in your own subscription (see [The test set-up](#the-test-set-up)), and its offline checks in [`setup/checks/`](setup/checks/) |
| [`producer/`](producer/) | The slow producer that feeds the test hubs a varied stream, and its container image |
| [`capture/`](capture/) | Spike A: fetch Capture blobs, decode them, check the decoding against a standard Avro library, and report what the files contain |
| [`live/`](live/) | Spikes A and C: read the hubs live and compare with what was sent and what Capture stored |
| [`dotnet-probe/`](dotnet-probe/) | The same probes in .NET, for a second client's view of the exact AMQP types |
| [`aot-receive/`](aot-receive/) | Spike D, check 1: a receive loop for each .NET AMQP library, and [`check_aot.py`](aot-receive/check_aot.py), which publishes them with native AOT and reads the warnings ([issue #13](https://github.com/pcshrosbree/spruit/issues/13)) |
| [`amqp/judge/`](amqp/judge/) | Spike D, checks 2 and 3: [the rules](amqp/judge/RULES.md) for memory, credit and takeover, and `judge.py`, which applies them to a run's records, as was done for [the run of 24 and 25 December](results/memory-credit-takeover-run.md) ([issue #13](https://github.com/pcshrosbree/spruit/issues/13)) |
| [`amqp/memory/`](amqp/memory/README.md) | Spike D, checks 2 and 3: the program that receives with either .NET AMQP library and writes those records. [`amqp/client/`](amqp/client/) holds what it uses to connect and sign in, and [`amqp/peer/`](amqp/peer/) a fake hub to try it on. [`setup/checks-2-and-3.json`](setup/checks-2-and-3.json) is the template that set up its run, which costs much more than the spikes' own: [see below](#the-set-up-for-checks-2-and-3) |
| [`renew-rust/`](renew-rust/README.md) | Spike D: the program in Rust that renews a token on an open link and records what happens. It made the Rust rows of [the renewal run](results/renewal-run.md) |
| [`load-generator/`](load-generator/) | Sends a seeded run of events to one partition, for a speed test, and records what it sent. It sent the events of [spike B](results/spike-b.md), of [the run with large and small events](results/large-bodies.md) and of [the run of 24 and 25 December](results/memory-credit-takeover-run.md) for spike D |
| [`avro-decoder-rust/`](avro-decoder-rust/) | A prototype Avro container decoder in Rust, specialised to the Capture schema, tested against files that `apache-avro` writes ([issue #20](https://github.com/pcshrosbree/spruit/issues/20)) |
| [`capture-cases/`](capture-cases/) | The scripts that make the shared Capture file cases in [`testdata/capture/`](../testdata/capture/README.md) and the Capture files of the cases in [`testdata/stream/`](../testdata/stream/README.md) and [`testdata/partition/`](../testdata/partition/README.md), and check that they are up to date. Another makes the messages and the Capture files of [`testdata/live/`](../testdata/live/README.md), three the small lists in [`testdata/partition-lists/`](../testdata/partition-lists/README.md), and one each those in [`testdata/envelopes/counting.jsonl`](../testdata/envelopes/counting.md) and [`testdata/envelopes/check.jsonl`](../testdata/envelopes/check.md) |
| [`allocations/`](allocations/) | Counts what reading Capture files allocates, in .NET and in Rust, on files made for it ([results](results/allocations.md)). It needs no Azure |
| [`results/`](results/) | One page per spike: the command, machine, date and result of each run. The page on [the storage libraries](results/storage-libraries.md) is the exception that the summary above names |
| [`requirements.txt`](requirements.txt) | The Python packages, each pinned to one exact version |

## The lighter checks

Spike code must be formatted, build and lint clean, and pass the repository checks:
`just lint-python` (ruff, with [`ruff.toml`](ruff.toml)) and `just spikes-check` (the C#
format check and build, the Rust prototype's format check, Clippy and tests, the check that the
shared Capture file cases are up to date, the tests of spike D's judge, recorders and Rust renewal run, the load generator's tests, and the set-up templates' offline checks). CI runs both on Linux. For the templates' checks alone, run
`just spikes-setup-check`; for the Rust prototype alone, `just spikes-rust-check`; for the
shared Capture file cases alone, `just spikes-cases-check`; for the judge alone, `just spikes-judge-test`; for the load generator alone, `just spikes-load-generator-check`.

`just spikes-recorders-test` tests spike D's recorders against the fake hub. It waits for real timeouts and
takes about three minutes. It needs Linux with glibc; on Windows and macOS, `just spikes-check` says that it
leaves them out and runs the rest. `just spikes-renew-rust-test` checks the renewal run in Rust alone.

`just spikes-aot-check` publishes the receive loops in [`aot-receive/`](aot-receive/) with native AOT
on the system it runs on. It needs that system's C++ build tools
([prerequisites](https://learn.microsoft.com/dotnet/core/deploying/native-aot/#prerequisites)), so it is not
part of `just spikes-check`; [a workflow of its own](../.github/workflows/native-aot.yml) runs it on
Linux, Windows and macOS. The check contacts no Azure service: it reads the compiler's
warnings, and has the published program decode one message. The program can also receive from a hub,
with a shared access key, but nothing here does that.

Spike code is exempt from the library's rules: doc comments on public items, the rule that a change
lands in both implementations, coverage, the hot-path rules, public-API tracking, and the
Windows and macOS CI legs, apart from the native AOT check.

## Languages

Spike code may be Python, unlike Spruit's own tooling, which keeps the rule in
[Scripts and tools](../docs/contributing/git-workflow.md#scripts-and-tools). The producer and the
Capture and live tools are Python. A spike whose result depends on the exact AMQP type or
section of a value is better written in C# or Rust, where a message can be set and read whole:
[`dotnet-probe/`](dotnet-probe/) is the first.

The Python packages are pinned to exact versions in [`requirements.txt`](requirements.txt), and
the producer's image pins its base image by digest. The producer and the probes import the
Event Hubs SDK's private `_pyamqp` module to send typed values, and any release may move it.
The crates of each Rust package here are locked in its own `Cargo.lock`. Like the Python packages and
the .NET spikes', they are updated by hand: Dependabot does not watch them, and `cargo deny`
checks only the `rust/` workspace.

## The test set-up

[`setup/spruit-spikes.json`](setup/spruit-spikes.json) is the Azure Resource Manager template of
the spike environment, and the record of what it holds.

A user has set it up once, on 21 December 2026, following [Setting it up](#setting-it-up) in a
new group: both deployments succeeded on their first run, the Capture check passed, and the delete
removed the group. Before that, read-only previews ran against the live group, as the spike
service principal. With roles off the preview succeeded, with the differences listed in
[How this differs from the live set-up](#how-this-differs-from-the-live-set-up). With roles on
Azure refused it with `InvalidTemplateDeployment`, with inner errors "Authorization failed … does
not have permission to perform action 'Microsoft.Authorization/roleAssignments/write'". A read of
the storage role's definition confirmed both write permissions that Capture needs. Still
untested: the rerun after "Linked access check failed", which that set-up did not need, and a
preview run while signed in as a user. The spikes against
Azure ran on the set-up recorded in
[`phase1.json` at that time](https://github.com/pcshrosbree/spruit/blob/3b51ee2f8062d888e7c6a3a1f353f9b9eb1a4465/spikes/setup/phase1.json),
whose identity and roles a set-up script created beforehand.

### Setting it up

In a new resource group, in the group's region, the template creates ten resources:

- a user-assigned managed identity, which Capture writes with;
- a storage account with shared-key access off, and its container `capture`;
- a Standard Event Hubs namespace with one throughput unit and local (SAS) authentication off;
- three hubs, `spikes`, `seam` and `quiet`, each captured as Avro to the container every 300
  seconds or 100 MiB, whichever comes first; `quiet` keeps empty Capture windows, and the other
  two skip them;
- three role assignments, each on one resource: Storage Blob Data Contributor on the storage
  account to the Capture identity and to whoever runs the deployment, and Azure Event Hubs Data
  Owner on the namespace to whoever runs the deployment.

You need the Azure CLI, signed in as a user with `az login`; signing in as a service principal is
not covered. You need the right to create a resource group and to write role assignments: Owner,
or Contributor with Role Based Access Control Administrator or User Access Administrator
([Privileged administrator roles](https://learn.microsoft.com/azure/role-based-access-control/role-assignments-steps#privileged-administrator-roles);
[Assign Azure roles using templates](https://learn.microsoft.com/azure/role-based-access-control/role-assignments-template#prerequisites)).
The resource providers `Microsoft.EventHub`, `Microsoft.Storage` and `Microsoft.ManagedIdentity`
must be registered in the subscription
([Resource provider registration](https://learn.microsoft.com/azure/azure-resource-manager/troubleshooting/error-register-resource-provider#solution)).
It has been deployed and previewed in public Azure only.

The facts that are not obvious:

- The data roles go to whoever runs the deployment, on the set-up's own storage account and
  namespace only. The output `contributorPrincipalId` gives the object id that received them,
  and `contributorUserPrincipalName` its user principal name when Azure supplies one. For a
  personal Microsoft account that can be `live.com#` followed by the sign-in address.
- The set-up uses Microsoft Entra ID and needs no keys or connection strings.
- The hubs come in a second deployment. Azure requires two storage permissions on the storage
  account of whoever creates or updates a hub with Capture
  ([Capture to a storage account](https://learn.microsoft.com/azure/event-hubs/event-hubs-capture-overview#azure-storage-account-as-a-destination)).
  Storage Blob Data Contributor, which the first deployment gives you, is one role that has
  them, and a new role assignment can take up to 10 minutes to take effect
  ([Troubleshoot Azure RBAC](https://learn.microsoft.com/azure/role-based-access-control/troubleshooting#azure-role-assignments)).
  If the second deployment is refused with "Linked access check failed", wait and run it again.
- The template goes into a new, empty group. Updating a set-up in place is not covered.
- `EXPIRES` becomes the `expires` tag of the group, the identity, the storage account and the
  namespace. It is a reminder only; nothing is deleted automatically.

These commands deploy and delete; they do not check the result for you. Run them from the
repository root; each runs the same in Bash and PowerShell 7. `GROUP` is the name of a group that
does not exist yet, since `az group create` updates a group that does rather than refusing
([Resource Groups - Create Or Update](https://learn.microsoft.com/rest/api/resources/resource-groups/create-or-update)),
and the delete removes everything in the group. `EXPIRES` is a date about a week ahead, such as
`2027-01-05`. First check with `az account show` that the subscription is the one you mean, and
keep it selected until the delete, which names only the group. Create the group, deploy all but
the hubs, then the hubs, and show the outputs:

```text
az group create --name "GROUP" --location westus2 --tags project=spruit purpose=spikes expires=EXPIRES
```

```text
az deployment group create --resource-group "GROUP" --name spruit-spikes-base --template-file spikes/setup/spruit-spikes.json --parameters expires=EXPIRES deployHubs=false
```

```text
az deployment group create --resource-group "GROUP" --name spruit-spikes-hubs --template-file spikes/setup/spruit-spikes.json --parameters expires=EXPIRES deployHubs=true
```

```text
az deployment group show --resource-group "GROUP" --name spruit-spikes-hubs --query properties.outputs -o json
```

When you have finished with the set-up, this deletes the group and everything in it, the hubs'
events and the Capture blobs included. It asks first, and cannot be undone. In the one set-up so
far, it also removed the two role assignments made to the deployer, on the storage account and
the namespace.

```text
az group delete --name "GROUP"
```

The tools take `SPRUIT_FQNS` from the output `fullyQualifiedNamespace`, `SPRUIT_STORAGE` from
`blobEndpoint` without its trailing `/`, and `SPRUIT_CONTAINER` from `container`; put those
values in place of `FQNS`, `ENDPOINT` and `CONTAINER`. With the service-principal settings
cleared, the tools use your own sign-in. In Bash, then in PowerShell:

```sh
export SPRUIT_FQNS='FQNS' SPRUIT_STORAGE='ENDPOINT' SPRUIT_CONTAINER='CONTAINER'
unset SPRUIT_TENANT SPRUIT_CLIENT SPRUIT_CERT
```

```powershell
$env:SPRUIT_FQNS = 'FQNS'; $env:SPRUIT_STORAGE = 'ENDPOINT'; $env:SPRUIT_CONTAINER = 'CONTAINER'
Remove-Item Env:SPRUIT_TENANT, Env:SPRUIT_CLIENT, Env:SPRUIT_CERT -ErrorAction Ignore
```

While it exists the set-up costs about $0.13 an hour, $3.12 a day, or $95 a month of 30.4 days
(Event Hubs Standard, 1 throughput unit, with Capture, westus2; Azure Retail Prices API, read 18
December 2026). Events and storage cost extra, depending on event volume and data stored.
Deleting the group ends the cost.

Microsoft Learn covers what this page leaves out:
[previewing a deployment](https://learn.microsoft.com/azure/azure-resource-manager/templates/deploy-what-if#tool-versions),
whose diagnostics need Azure CLI 2.75.0 or later;
[listing role assignments](https://learn.microsoft.com/azure/role-based-access-control/role-assignments-list-cli);
[deleting a resource group](https://learn.microsoft.com/azure/azure-resource-manager/management/delete-resource-group);
and [budgets](https://learn.microsoft.com/azure/cost-management-billing/costs/tutorial-acm-create-budgets),
which warn as spending grows and stop nothing.

### How this differs from the live set-up

A roles-off preview against the live group on 20 December showed, besides values the service
fills in itself: the `phase` tag gone from the namespace and the storage account; `purpose` added
to the Capture identity, now part of the template; and, with `expires` left empty, the namespace's
and storage account's `expires` tags as deletions. The live group's budget and second managed
identity are outside the template. The commands here leave `deploymentId` empty, so the template
sets no `spruit-deployment` tag, which the live group, Capture identity, namespace and storage
account carry. The template gives
each role on one resource, where the live set-up's roles were given at the group.

### Running the tools

The tools that contact Azure are the producer, `capture/fetch_capture.py`, the probes in
`live/` (apart from `compare_live.py` and `seam_positions.py`), the .NET probe, the load generator, and spike D's programs in
`aot-receive/`, `amqp/memory/` and `renew-rust/`; the others
read local files. The load generator takes its namespace and sign-in from flags, as
[its own page](load-generator/README.md) says, and spike D's programs have pages of their own too; the rest of this
section is about the other tools. Those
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
covers both. Data Receiver alone, given
on the resource group, was also enough to list a hub's partitions
([roles and token run](results/roles-and-token-run.md)). A new role can take several minutes to
work for every call. `capture/fetch_capture.py` needs Storage Blob Data Reader on the container.

```sh
python3 -m pip install -r spikes/requirements.txt
```

On Windows, use `py -3 -m pip` or `python -m pip` in place of `python3 -m pip`.

The producer runs until it is stopped. On the host it follows the same rule as the other tools:
with the three service-principal variables unset it sends as the Azure CLI's active account, and
with all three set, as the service principal. The Azure CLI's account is read again whenever a
token is renewed, so keep the same account active while it runs. Stop it with Ctrl-C, which
prints a `KeyboardInterrupt` traceback; that is expected:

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

### Checking Capture

Nothing else checks Capture. With the set-up deployed, the packages above installed, signed in
with `az login`, and the settings set as [Setting it up](#setting-it-up) shows:

1. Note the time in UTC, then run `python3 spikes/producer/producer.py` for about two minutes
   and stop it with Ctrl-C. The `KeyboardInterrupt` traceback it prints is expected.
2. Wait about five minutes: the template's Capture window, `intervalInSeconds`, is 300 seconds.
3. Run `python3 spikes/capture/fetch_capture.py "PARENT"`, where `PARENT` is a folder outside the
   checkout. It downloads the blobs into a new folder under `PARENT` and prints a line of the form
   `FOLDER: N blobs listed, …`.
4. Run `python3 -I spikes/capture/avro_dump.py "FOLDER"`, replacing `FOLDER` with the entire path
   that `fetch_capture.py` printed before the blob counts, including any drive letter.

On Windows, run each with `python`, or `py -3` if `python` is not on `PATH`, in place of
`python3`.

Expect at least one `spikes` or `seam` row with `recs` above 0 whose `enq min` and `enq max`
fall within your producer run: those hubs skip empty windows, so their files hold events. A
set-up used before can hold files from earlier runs, which do not count. Rows for `quiet` may
show 0, because `quiet` keeps empty windows on purpose.

### The set-up for checks 2 and 3

[`setup/checks-2-and-3.json`](setup/checks-2-and-3.json) set up [the run of 24 and 25 December](results/memory-credit-takeover-run.md)
of spike D's checks 2 and 3. It is here as the record of that run, and there is no guide to repeating it. The
[load generator](load-generator/README.md) filled its hubs; the script that started everything is not published.

- **What it creates:** a Standard namespace with 40 throughput units and three hubs without Capture, and a Linux
  virtual machine with its network. Each unit and the machine are billed by the hour, so it costs far more than the set-up
  above. The `expires` tag deletes nothing.
- **Who may do what:** the machine's own identity may only send, and a second identity may only receive. The recorders sign in
  as the second. Whoever deploys gets no data role.
- **What `just spikes-setup-check` looks at:** the hubs and their partitions, that Capture and keys are off, those two roles, and
  that the template's one rule for incoming traffic lets in SSH from the addresses you give. Azure's own default rules stay
  beside it. It doesn't ask Azure.

[The recorders' page](amqp/memory/README.md) says how the program takes its hub and its sign-in, which is not the way of the tools above: it never
uses the Azure CLI's account.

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
