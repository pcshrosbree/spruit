# The recorders for checks 2 and 3 of decision 0018

> *One program that receives with either .NET AMQP library and writes what it saw: how much memory it holds, what a grant of credit brings, and how a takeover ends. It decides nothing. The rules, and the records that a log holds, are in [RULES.md](../judge/RULES.md); `judge.py` beside them reads the logs.*

| Command | What it does |
| --- | --- |
| `memory` | Check 2's run: `--body 1024` or `65536`, `--partitions N`. `--leak "KIND SHAPE BYTES"` plants a leak: `managed` or `native`; `steady`, `steps` or `late`; bytes for each event |
| `list` | The credit run's list, read with the library that isn't under test: the first `--count` events of one `--partition`, 1,000 unless told otherwise |
| `credit` | Check 3's credit run on one `--partition` |
| `takeover` | Check 3's takeover run over `--partitions N` |
| `window` | A question beside the checks: does Microsoft.Azure.Amqp go on past 5,000 events on one link, with `--dispose-delivery yes` and with `no`? It asks for `--count` events, 6,000 unless told otherwise, and writes one line |
| `may-send` | Whether the identity may open a sending link to `--hub`. It sends nothing. Exit code 0 only if the hub refuses the link as unauthorized, 1 if it opens, 3 if neither is known |
| `peer` | A fake hub on loopback. It prints its port, and ends when its input does. With `--ca FILE` it uses TLS and writes the certificate to trust to that file; a run against it then needs `--tls yes`, and `SSL_CERT_FILE` set to that file |

`--library` is `azure` or `lite`, the library under test. The program runs on Linux with glibc, since the native reading is glibc's
`mallinfo2`.

**The hub:** `--port` names the fake one. Without it the program reads a real hub, over TLS on port 5671. `--hub` and `--group` name
the hub and a consumer group of its own, not `$Default`, because the runs put other readers off their partitions. The rest comes from the
environment and is never printed: `SPRUIT_FQNS`, the namespace's host name, and the sign-in. That is either `SPRUIT_IDENTITY`, the client
id of a user-assigned managed identity of the machine or `system` for the machine's own, or `SPRUIT_TENANT`, `SPRUIT_CLIENT` and `SPRUIT_CERT` of a service principal, and
never both. It needs the right to receive and no other. No other sign-in is taken.

**What it doesn't do well,** and what didn't matter in the run it was made for:

- It renews a token at most once a minute, counted from when the links are open, so a token that lasts only a minute or two can end
  before it is renewed.
- It measures a silence of the hub from the moment the library has an event back. With AMQP Lite that is a little after the event came,
  and two links that report at the same moment can make a silence look longer than it was.
- In a takeover run's closed case, if the relay's read from the hub has already failed with a socket error, it can report a timeout
  instead of that error.

## Trying it without Azure

A credit run takes about a minute and a half. From the repository's root, build the program and start the fake hub. It prints its port and
ends with Ctrl-D:

```sh
dotnet build spikes/amqp/memory -c Release
dotnet spikes/amqp/memory/bin/Release/net10.0/spike-memory.dll peer --count 1500
```

In a second shell, with that port in place of `PORT`:

```sh
dotnet spikes/amqp/memory/bin/Release/net10.0/spike-memory.dll list --library azure --port PORT > list.json
dotnet spikes/amqp/memory/bin/Release/net10.0/spike-memory.dll credit --library azure --port PORT > credit.jsonl
python3 spikes/amqp/judge/judge.py credit --list list.json credit.jsonl
```

The judge should answer `"outcome": "clear"`. Against the fake hub that says only that the programs work together.

`just spikes-recorders-test` runs the recorders' tests, also against the fake hub. They need Linux with glibc and take about three
minutes, because they wait for real timeouts. CI runs them in its spikes job.
