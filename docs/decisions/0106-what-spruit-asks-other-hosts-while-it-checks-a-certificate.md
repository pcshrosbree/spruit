# 0106. What Spruit asks other hosts while it checks a certificate

> *Nothing. If a server leaves out a certificate that is needed to check it, and the machine does not have it, the connection is refused. Spruit does not fetch it from the address that the server's certificate names. The error says what may be missing, if the system tells Spruit so. Spruit also does not ask whether a certificate has been withdrawn, so a withdrawn one that has not expired can still be accepted.*

- **Status:** Superseded in part by [0114](0114-certificates-in-rust-on-windows.md) and [0115](0115-certificates-on-macos.md)
- **Date:** 2026-12-26
- **Deciders:** Peter Shrosbree
- **Adds to:** [0101](0101-how-spruit-connects.md), point 13
- **Issue:** none

## Context

Spruit accepts a server's certificate only if it is for the name that Spruit expects, and if the machine can follow it back, over the certificates in between, to one that it trusts. The server should send those in between. If it leaves one out, a client can look for it at an address that stands in the server's own certificate. A certificate can also name addresses where a client can ask whether it has been withdrawn.

Decision 0101 says that Spruit trusts what the machine trusts, and that no setting turns the check off. It does not say whether Spruit may ask other hosts for it.

**What Microsoft documents for .NET:**

- A client [fetches a missing certificate](https://learn.microsoft.com/dotnet/api/system.security.cryptography.x509certificates.x509chainpolicy.disablecertificatedownloads) by default. That happens during the check, before the client knows whom it talks to.
- For servers that check their clients, .NET 11 [has switched this off](https://learn.microsoft.com/dotnet/core/compatibility/networking/11/sslstream-aia-downloads-disabled): a slow host can hold up the connection, and somebody else chooses which address is asked.
- A client [does not ask](https://learn.microsoft.com/dotnet/api/system.net.security.sslclientauthenticationoptions.certificaterevocationcheckmode) by default whether a certificate has been withdrawn.

Spruit reads nothing from Azure yet. We read documentation and source code for this record, and ran nothing.

## Decision

These rules hold in both languages, for every connection that Spruit makes to storage, to a hub and to another host in a hub's place.

1. **Spruit fetches no missing certificate.** If the server leaves one out and the machine does not have it, the connection is refused. A certificate that the machine has counts, however it came there.
2. **The error says as much as the system tells Spruit by a value,** and in Spruit's own words:
   - If a certificate may be missing, it says so, and that it can be installed on the machine.
   - If Spruit knows only that the certificate was refused, it says that.
   - Otherwise it names the step that failed, as far as Spruit knows it (0101, point 15). Spruit never reads the cause out of a library's text.
3. **Spruit does not ask whether a certificate has been withdrawn,** neither in a list nor from a service. The [security page](../design/security-model.md#answers-from-the-network) says so, and what it costs.
4. **In .NET, three settings are made together,** in [`CertificateChainPolicy`](https://learn.microsoft.com/dotnet/api/system.net.security.sslclientauthenticationoptions.certificatechainpolicy): `DisableCertificateDownloads = true`, `RevocationMode = NoCheck` and `TrustMode = System`. The second is needed because that group of settings [asks online](https://learn.microsoft.com/dotnet/api/system.security.cryptography.x509certificates.x509chainpolicy.revocationmode) for withdrawn certificates unless told otherwise. The third keeps to the certificates that the machine trusts.
5. **A test holds points 1 and 3 in place,** against servers in the test itself, whose certificates name addresses in the test. Each of two cases first runs with Spruit's settings, and no such address gets a request. Then one setting alone changes, to show that the test can see a request:
   - *A certificate is missing, on the server and on the machine.* With downloads allowed, the address for that certificate gets a request.
   - *Nothing is missing, and the machine trusts the certificate.* With `RevocationMode = Online`, the address for withdrawn certificates gets one.

   It runs on each .NET version and each system that Spruit's tests run on.

## Consequences

- **Whoever answers in the place of storage or a hub cannot choose a host that Spruit then asks,** by way of a certificate.
- **Some servers and proxies do not work at first.** Among them can be a company's proxy that looks into encrypted traffic and leaves out a certificate. Somebody has to install that certificate on the machine.
- **For storage, the error can come late.** A refused certificate is a failure to connect ([decision 0093](0093-more-exact-rules-for-waiting-and-trying-again.md), point 4). The retry strategy may allow another try, and a request has five minutes by default. For a question to the hub, Spruit tries the other way, once both ways are built and tested, if any of the answer time is left ([decision 0077](0077-how-the-reader-asks-the-hub.md), points 2, 4 and 5). What follows for a live read is still open, as in 0101.
- **A certificate that was withdrawn but has not expired is accepted,** if it passes the other checks. Whoever has its key can pass as the server until then, if they can also take its place on the network.
- **This does not mean that a machine connects to nothing but storage and the hub.** The system can have traffic of its own, for example to keep its list of trusted certificates up to date. The program's credential makes its own requests too, by its own rules.

**Not known:** whether Azure always sends every certificate that is needed. We found no page that says so for storage, and have not looked for Event Hubs.

**Not settled here:** how Rust keeps these rules on Windows and macOS. On Linux, the check that we looked at fetches nothing. The first code for storage in Rust settles it. If a system does not allow it, that is a new decision.

## Alternatives considered

- **To fetch a missing certificate, as .NET does.** Some servers and proxies would work at once. But whoever answers in the server's place chooses the address, a slow host can hold up the connection, and on Linux .NET [keeps what it fetched](https://learn.microsoft.com/dotnet/standard/security/cross-platform-cryptography#x509-certificates) in the user's own store.
- **To ask whether a certificate has been withdrawn.** Spruit could refuse one that its issuer reports as withdrawn. But each new connection could then ask further hosts that the certificate names, and where a firewall blocks them, connecting is slow or fails.
- **A setting for either.** Nobody has asked for one yet, and it can be added later.
