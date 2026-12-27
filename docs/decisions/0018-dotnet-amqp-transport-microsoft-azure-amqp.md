# 0018. .NET AMQP transport: Microsoft.Azure.Amqp behind a narrow interface

> *The .NET live reader, which does not exist yet, is to be built on `Microsoft.Azure.Amqp`, behind a
> narrow internal interface. Four checks against a real hub are still open, in whole or in part. They
> no longer hold up this decision, but no release contains the live reader until all four are
> cleared. A blocker found late can mean writing part of the transport again.*

- **Status:** Superseded in part by [0059](0059-a-hubs-settings-are-plain-data.md) and [0101](0101-how-spruit-connects.md)
- **Date:** 2026-12-23
- **Deciders:** Peter Shrosbree
- **Supersedes:** the .NET library choice of [0010](0010-amqp-transport.md). The rest of 0010 stands:
  its Rust part, the narrow internal interfaces, and one connection per namespace.
- **Issue:** [#13](https://github.com/pcshrosbree/spruit/issues/13)

## Context

[Decision 0010](0010-amqp-transport.md) chose AMQP Lite for the .NET live reader and left open
whether `Microsoft.Azure.Amqp` would serve better. The live reader needs the controls 0010
lists: an inclusive sequence-number filter for the seam check, the receiver epoch, explicit
link credit, CBS token authentication (Entra ID and SAS), last-enqueued-event tracking and the
management link for partition properties.

A comparison of the candidates, from NuGet, GitHub and the libraries' source on 2026-12-16,
found:

- **Activity does not separate them.** AMQP Lite and `Microsoft.Azure.Amqp` have the same main
  maintainer, and both shipped several releases in 2026.
- **Ownership and use.** `Microsoft.Azure.Amqp` is owned on NuGet by Microsoft's Azure SDK
  accounts, and the Azure Service Bus and Event Hubs SDKs depend on it. AMQP Lite's only NuGet
  owner is a personal account, and no Azure SDK depends on it.
- **Licence.** `Microsoft.Azure.Amqp` is MIT. AMQP Lite is Apache-2.0, which is compatible as a
  dependency but could not be copied into `dotnet/` under MIT.
- **Features.** `Microsoft.Azure.Amqp` provides CBS, request/response links (for the management
  link) and WebSockets natively. With AMQP Lite, Spruit would write and own CBS, token renewal
  and the management link itself.
- **Frameworks and trimming.** `Microsoft.Azure.Amqp` ships a `net8.0` asset with the trim
  analyser on; its reflection-based serializer is annotated as not trim- or AOT-safe. AMQP Lite
  ships only `netstandard` assets, with no trim or AOT annotations.
- **Body access.** Both hand a received body out as a slice of the frame buffer, copied only
  when it spans several transfer frames. `Microsoft.Azure.Amqp` decodes message sections on
  demand; AMQP Lite decodes them all eagerly.
- **Weaknesses.** `Microsoft.Azure.Amqp` has no usage documentation. Its releases come from a
  `hotfix` branch while `master` is an unreleased 3.0 preview, and a fix for frame buffers not
  being returned to the pool is on `master` only. Whether the 2.7.x releases return receive
  buffers to the pool is unverified.

The Event Hubs SDK's own `PartitionReceiver` was also considered (see below).

## Decision

- **.NET:** use `Microsoft.Azure.Amqp` 2.7.x, from NuGet, behind the narrow internal transport
  interface of decision 0010. Pin the minor version, and review the `hotfix` and `master`
  question at each upgrade.
- Event Hubs link settings (selector filter, epoch, runtime metric, geo-replication capability,
  CBS and management requests) follow the MIT-licensed `Azure.Messaging.EventHubs`
  implementation. Where its code is ported, the port is credited in comments and keeps the
  upstream copyright and permission notice, as the MIT licence requires
  ([decision 0003](0003-licensing.md)).
- Credit is explicit (`AutoSendFlow` off).
- The live reader takes a message's bytes as received, from `AmqpMessage.ToStream()` in the
  link's message listener, and splits them into sections itself. It never uses `GetPayload()`,
  which does not return the message as received (see "Where the checks stand").
- **Rust:** unchanged from decision 0010.
- One connection per namespace, with links multiplexed over it. The transport interfaces stay
  internal, with in-memory fakes for tests.

**Before a release.** No release contains the .NET live reader, a preview included, until a spike,
with one console app and a real hub, has cleared the four checks below for `Microsoft.Azure.Amqp`.
The spike runs them with AMQP Lite too, but a release does not wait for AMQP Lite's results. Any one
of these results is a blocker:

1. **Native AOT.** A receive loop, published with `PublishAot=true` on `net10.0`, gives an AOT or
   trim warning from code on the receive path (connection, CBS, links, message decoding) that Spruit
   can neither avoid nor justify with a narrow suppression. Warnings confined to code Spruit never
   calls, such as the reflection serializer, are not blockers.
2. **Allocation and pooling.** Receiving 1 million events at each of two body sizes, 1 KB and
   64 KB, shows managed and native memory still growing at the end of the run, after a full garbage
   collection: evidence of a leak, to be investigated before it is called one.
   Steady-state allocation per event larger than the body is not a blocker, but is raised
   upstream.
3. **Protocol behaviour.** Granting N credits delivers more than N events, or credit cannot be
   withheld to stop delivery. Or a takeover by a higher epoch is not surfaced as a detach error
   that Spruit can tell apart from a network failure.
4. **CBS renewal.** Renewing a short-lived SAS token or an Entra ID token requires closing the
   connection or its links.

Check 1 has to be read on Linux, on Windows and on macOS. It is cleared when none of the three gives a
blocker by the rule above. The spike's local publish for `linux-x64` gave no AOT or trim warning.

Each library is judged on all four checks. A check that is not measured, or that gives no verdict, is
not cleared. To release the live reader without one of its checks takes a new decision record that
names the check and says why.

**Accepted with checks open.** This record was proposed on the condition that all four checks were
cleared first. It is accepted without that, because of who stands behind the library: the Azure SDKs
for Event Hubs and Service Bus depend on it, and AMQP Lite has one personal owner. An open check
would change the choice only if it found a blocker that stays, and AMQP Lite cleared all four. For
each open check:

- **Check 1, on Windows and macOS.** The spike's publish for `linux-x64` gave no AOT or trim warning
  for either library. The check needs no hub, only a Native AOT publish on each of the other two
  platforms.
- **Check 2, allocation and pooling.** It is not measured, and it has a known doubt: whether 2.7.x
  gives its receive buffers back to the pool. The narrow interface hides how buffers are handled from
  the rest of the reader.
- **Check 3, credit and takeover.** Neither is measured. The Event Hubs SDK 5.12.2 uses the library
  for both. By its source, it turns automatic credit off [when it prefetches
  nothing](https://github.com/Azure/azure-sdk-for-net/blob/Azure.Messaging.EventHubs_5.12.2/sdk/eventhub/Azure.Messaging.EventHubs/src/Amqp/AmqpConnectionScope.cs#L688),
  and reports the hub's "stolen" error [as a failure of its own
  kind](https://github.com/Azure/azure-sdk-for-net/blob/Azure.Messaging.EventHubs_5.12.2/sdk/eventhub/Azure.Messaging.EventHubs/src/Amqp/AmqpError.cs#L214-L216).
- **Check 4, token renewal.** The runs gave no verdict. By the same source, the SDK [asks for a new
  authorisation from a
  timer](https://github.com/Azure/azure-sdk-for-net/blob/Azure.Messaging.EventHubs_5.12.2/sdk/eventhub/Azure.Messaging.EventHubs/src/Amqp/AmqpConnectionScope.cs#L1025-L1125),
  on the connection that is open, and does not close the link for it.

This shows how Microsoft uses the library. It clears no check.

**A blocker in `Microsoft.Azure.Amqp`** is reported upstream, whatever AMQP Lite's results are. Spruit
offers a fix where it can write one, and looks for a workaround behind the transport interface.
The blocker is removed when the failed check passes with the workaround, or with a released fix in
a version Spruit can adopt. Spruit also reports faults in the library that are not blockers, and
seeks fixes for them.

The results decide the release as follows. The first row that applies is the one that counts:

| `Microsoft.Azure.Amqp` | AMQP Lite | Outcome |
| --- | --- | --- |
| All four checks cleared | Any result | The live reader can be released |
| No blocker, but a check still open | Any result | No release. The open checks are finished, and the table is applied again |
| A blocker | A blocker, the same or another | No release. Spruit investigates both libraries' blockers, and reports each upstream, before choosing how to go on |
| A blocker | No blocker, but a check still open | No release, while the blocker is taken upstream and AMQP Lite's checks are finished |
| A blocker | All four checks cleared | No release, while the blocker is taken upstream. The maintainers may choose AMQP Lite, as below |

While a blocker in `Microsoft.Azure.Amqp` remains, Spruit's maintainers look at it again on either
of two occasions: a maintainer of the library says that the fault will not be fixed, or the .NET
live reader is otherwise ready to release. From then on, if the blocker still remains and AMQP
Lite has cleared all four checks, they either wait longer, with a date to look again, or change to
AMQP Lite. In every other case the table's row applies. A change to AMQP Lite takes a new decision
record that supersedes this one. A choice to wait is recorded on
[issue #13](https://github.com/pcshrosbree/spruit/issues/13).

### Where the checks stand

This is the state on acceptance, and it is not updated here. Later results are on
[issue #13](https://github.com/pcshrosbree/spruit/issues/13).
[Spike D](../../spikes/results/spike-d.md) ran against a real hub on 21 and 22 December 2026:

| Check | State |
| --- | --- |
| 1. Native AOT | Read locally, from the spike's tool published for `net10.0` on `linux-x64`: no AOT or trim warning, so no blocker for either library there. Windows and macOS are not read |
| 2. Allocation and pooling | Not measured |
| 3. Protocol behaviour | Not measured |
| 4. CBS renewal | Measured, with no verdict for either library |

The spike also asked whether each library gives a message's bytes as received, which the native
view of [decision 0019](0019-event-fidelity-across-capture-and-the-hub.md) needs. It is not one
of the four blockers.

- **Both did, for all 115 messages received.** `Microsoft.Azure.Amqp` gives them through its public
  `ToStream()`. The spike reached AMQP Lite's through members that are not public, so a new
  version could break that. AMQP Lite also decodes a message before the spike can copy its bytes,
  so a message it cannot decode may never be seen.
- **`GetPayload()` in `Microsoft.Azure.Amqp` does not.** Called on the messages of a real hub, it
  never returned a whole message, and it threw on 3 of 115.

## Consequences

- **The four checks no longer hold up work on the .NET live reader.** The order of the
  [roadmap](../../ROADMAP.md) stays: the specification and its golden data come first.
- **A blocker found late can make finished work useless.** If it stays, AMQP Lite clears all four
  checks and the maintainers change to it, part of the transport is written again, and Spruit also
  writes CBS, token renewal and the management link itself. The narrow interface keeps that inside
  the transport.
- **A release can wait on the checks,** or on a fix that is not in Spruit's hands.
- The library supplies the protocol parts: the CBS exchange, request/response links and
  WebSockets. Spruit still owns what sits on top of them: getting credentials, scheduling token
  renewal, the Event Hubs management requests, and the link settings it ports from the SDK. The
  spike checks token renewal (blocker 4).
- The library has no usage documentation, so the SDK's source is the reference.
- A 3.0 release could bring breaking changes. The narrow interface keeps a change of library
  contained.
- How the service answers an inclusive start below the retained range is an open question for
  the seam check ([The per-partition reader](../design/reader.md)). Spike D did not measure it,
  and it does not choose between the libraries.

## Alternatives considered

### AMQP Lite

The .NET choice of decision 0010. It is the fallback the maintainers may choose if a blocker in
`Microsoft.Azure.Amqp` remains and AMQP Lite has cleared all four checks.
Apache-2.0, with a personal NuGet owner; CBS, token renewal and the management link would be
hand-written.

### A Spruit-owned fork of either library

Between about 15,000 and 34,000 lines of protocol code (framing, flow control, SASL, TLS,
WebSockets) owned indefinitely, including the security fixes both upstreams ship. A fork of AMQP
Lite would also stay Apache-2.0. Both upstreams accept outside contributions, so a fork is
worth it only if upstream refuses a fix Spruit cannot work around.

### The Event Hubs SDK's `PartitionReceiver`

The least code, but it copies each body into a new array and wraps each event in further
objects, offers no explicit credit (only a prefetch count), and hides reconnects from the seam
logic. It is kept as a differential oracle in tests: read the same range through Spruit's
transport and through `PartitionReceiver`, then compare.

## Open

- Check 1 on Windows and macOS.
- Checks 2 and 3: allocation per event, buffer pooling in 2.7.x, credit and takeover.
- Check 4: how to get a verdict on token renewal with SAS and Entra ID, or whether a
  new record should change what is asked of it.
- Whether and when `Microsoft.Azure.Amqp` 3.0 ships; to be asked of its maintainer.
