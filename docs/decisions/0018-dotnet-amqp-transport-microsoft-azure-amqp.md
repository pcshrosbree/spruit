# 0018. .NET AMQP transport: Microsoft.Azure.Amqp behind a narrow interface

- **Status:** Proposed
- **Date:** 2026-12-16
- **Deciders:** Peter Shrosbree
- **Supersedes:** [0010](0010-amqp-transport.md), once accepted. Until then, 0010 stands.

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
- **Rust:** unchanged from decision 0010.
- One connection per namespace, with links multiplexed over it. The transport interfaces stay
  internal, with in-memory fakes for tests.

This record is accepted only after a spike against a real hub, about one day per library, with
one console app, one hub and one consumer group. The spike runs each check below with both
libraries. Any one of these results is a blocker:

1. **Native AOT.** A receive loop of about 50 lines, published with `PublishAot=true` on
   `net10.0`, gives an AOT or trim warning from code on the receive path (connection, CBS,
   links, message decoding) that Spruit can neither avoid nor justify with a narrow
   suppression. Warnings confined to code Spruit never calls, such as the reflection
   serializer, are not blockers.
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

If the spike finds no blocker in `Microsoft.Azure.Amqp`, this record is accepted, and 0010
becomes "Superseded by 0018". If it finds a blocker in `Microsoft.Azure.Amqp` that AMQP Lite
does not share, this record is not accepted, and Spruit keeps AMQP Lite behind the same
interface, as 0010 decided. If both libraries share a blocker, neither result settles the
choice: the record stays proposed, and the blocker is investigated before any transport is
chosen.

## Consequences

- The library supplies the protocol parts: the CBS exchange, request/response links and
  WebSockets. Spruit still owns what sits on top of them: getting credentials, scheduling token
  renewal, the Event Hubs management requests, and the link settings it ports from the SDK. The
  spike checks token renewal (blocker 4).
- The library has no usage documentation, so the SDK's source is the reference.
- A 3.0 release could bring breaking changes. The narrow interface keeps a change of library
  contained.
- The spike also shows how the service answers an inclusive start below the retained range, an
  open question for the seam check ([The per-partition reader](../design/reader.md)); that
  answer is the same through either library and does not choose between them.

## Alternatives considered

### AMQP Lite

The choice of decision 0010, and the fallback if the spike rules `Microsoft.Azure.Amqp` out with
a blocker that AMQP Lite does not share.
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

- The spike's results: AOT warnings, allocation per event, and buffer pooling in 2.7.x.
- Whether and when `Microsoft.Azure.Amqp` 3.0 ships; to be asked of its maintainer.
