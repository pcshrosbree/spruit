# 0115. Certificates on macOS: what is not confirmed

> *On macOS, we haven't been able to confirm that nothing is fetched while a certificate is checked, and the documentation doesn't promise it there. Spruit's settings stay the same as everywhere else. Which servers Spruit trusts doesn't change.*

- **Status:** Accepted
- **Date:** 2026-12-27
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0106](0106-what-spruit-asks-other-hosts-while-it-checks-a-certificate.md) (points 1, 3 and 5, for macOS alone)
- **Issue:** none

## Context

[Decision 0106](0106-what-spruit-asks-other-hosts-while-it-checks-a-certificate.md) says that Spruit asks no other host for anything while it checks a server's certificate. Its point 5 wants a test on each system. The test has to show two things: that no request comes with Spruit's settings, and that it would see one if a setting allowed it.

**On macOS, the test can't show the second.** We tried it in .NET on macOS 15 and 26. No request came in any case, even with everything allowed. So a silent test says nothing there about Spruit's settings.

## Decision

1. **Spruit makes the same settings on macOS as elsewhere** (0106, point 4). It allows no fetching and no question about withdrawn certificates.
2. **We don't promise what follows from them there.** Points 1 and 3 of 0106 say what Spruit aims at on macOS, not what has been shown.
3. **The documentation says so,** wherever it says that Spruit asks no other host.
4. **The test runs on macOS with Spruit's settings alone.** The cases that allow a request are left out there, and the test says why. On Linux and Windows, all cases stay.
5. **This holds for both languages** until a test shows more. For Rust, the code for macOS is not written yet.

## Consequences

- **Somebody who has to be sure on macOS can't rely on Spruit for it.** They can limit which hosts the machine reaches.
- **A server that leaves out a certificate could be accepted there.** 0106 says that the connection is refused if the machine doesn't have that certificate. If macOS did fetch it, the check could succeed. In our trial, every such connection was refused.
- **Which servers Spruit trusts doesn't change.** The certificate still has to be for the right name, and has to lead back to a root that the machine trusts.
- **If a test can show it one day,** a new record can take this one back.

## Alternatives considered

- **To say that 0106 holds on macOS.** The settings are the same. But nothing has shown that they are enough there.
- **To wait with the code for storage until it is shown.** Nobody knows how long that takes, and the limit can be stated.
- **To leave macOS out of the test altogether.** But the cases with Spruit's settings can still find a request there, if one comes.
