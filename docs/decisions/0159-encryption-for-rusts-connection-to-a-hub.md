# 0159. Encryption for Rust's connection to a hub

> *The same as for storage. On Windows, Spruit uses what Windows brings. On Linux and macOS, it uses `rustls`, with the encryption library that the program has set for its process, or else `aws-lc`. Certificates are checked as for storage. Five libraries that Spruit's HTTP client brings already become direct dependencies.*

- **Status:** Accepted
- **Date:** 2026-12-30
- **Deciders:** Peter Shrosbree, by delegation
- **Adds to:** [0099](0099-storage-dependencies-logs-and-two-rules-for-retries.md) (point 3) and [0116](0116-which-encryption-library-rust-uses.md), which settle this for storage and left it open for a hub
- **Issue:** [#34](https://github.com/pcshrosbree/spruit/issues/34)

## Context

Spruit's Rust code opens its connection to a hub itself ([0101](0101-how-spruit-connects.md), point 17). For storage, an HTTP client does that. Which encryption it uses there is decided: what Windows brings on Windows ([0099](0099-storage-dependencies-logs-and-two-rules-for-retries.md)), and `rustls` on Linux and macOS ([0116](0116-which-encryption-library-rust-uses.md)).

**One read uses both connections.** It begins in the files and goes on in the hub. If the two trusted different certificates, a company's own root could work for the files and fail at the change to the hub.

## Decision

1. **On Windows, the connection to a hub uses what Windows brings,** through the crates `native-tls` and `tokio-native-tls`. What a program sets in `rustls` has no effect there.
2. **On Linux and macOS, it uses `rustls`,** through `tokio-rustls`, with the encryption library that is set for the process, or `aws-lc` if none is set. So a program's own `CryptoProvider` holds for storage and for the hub, by the rules of [0116](0116-which-encryption-library-rust-uses.md): it is set before Spruit is used, and with the version of `rustls` that Spruit uses.
3. **Certificates are checked as for storage.** The machine's own rules decide, through the crate `rustls-platform-verifier` on Linux and macOS. What [0106](0106-what-spruit-asks-other-hosts-while-it-checks-a-certificate.md), [0114](0114-certificates-in-rust-on-windows.md) and [0115](0115-certificates-on-macos.md) say of storage in Rust holds for the hub too.
4. **TLS 1.2 is the oldest version.** Spruit sends no data before the handshake is over, shows no certificate of its own, and doesn't write a connection's keys to a file.
5. **The five crates become direct dependencies,** behind the feature `storage`, like everything that needs a network. They are licensed under MIT or Apache-2.0, but for `tokio-native-tls`, which has MIT alone, and `rustls`, which offers ISC too. All of them came with the HTTP client before.

## Consequences

- **A root that somebody installs counts for both connections,** and so does a rule of Windows.
- **Spruit's version of `rustls` has to match that of the HTTP client,** or a program's choice of a library would reach only one of the two connections. A new version of either is looked at together with the other.
- **A new connection to a hub looks at the machine's certificates anew.** The HTTP client keeps its own for as long as it lives. So a root that is installed while a program runs can count for the hub first.
- **Windows can hold up a thread while it checks a certificate** (0114, point 4). Neither connection has threads of its own for that yet. Until then, the time limit for opening a receiver can't cut such a check off.
- **Building Spruit still needs a C compiler on Linux and macOS, and none on Windows.** Spruit's own tests need one on Windows as well: their server uses `aws-lc`.
- **The error doesn't say yet that a certificate was refused.** It says that TLS failed, whatever the cause was. [0106](0106-what-spruit-asks-other-hosts-while-it-checks-a-certificate.md) (point 2) asks for more, and .NET says more already.

## Alternatives considered

- **`rustls` everywhere.** One piece of code. But then a hub and storage would check certificates in two ways on Windows, and building there would need a C compiler, which 0099 avoids.
- **What each system brings, on Linux and macOS too.** On Linux, that is OpenSSL, which the program's machine has to have in the right version.
