# 0114. Certificates in Rust on Windows: the system may ask other hosts

> *In Rust on Windows, Spruit uses Windows' own encryption. If a server leaves out a certificate that is needed to check it, Windows can fetch it from an address that the server's certificate names. Spruit can't turn that off there. Which servers Spruit trusts doesn't change. The documentation says so, and names the settings of the machine that turn it off. Everywhere else, decision 0106 holds as it is.*

- **Status:** Accepted
- **Date:** 2026-12-27
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0106](0106-what-spruit-asks-other-hosts-while-it-checks-a-certificate.md) (point 1, for Rust on Windows alone)
- **Issue:** none

Spruit reads nothing from Azure yet, so "Spruit does" means the design. We read documentation and source code for this record, and ran nothing.

## Context

[Decision 0106](0106-what-spruit-asks-other-hosts-while-it-checks-a-certificate.md) says that Spruit asks no other host for anything while it checks a server's certificate. It left open how Rust keeps that on Windows and macOS, and said that a system which does not allow it needs a new decision.

**Windows is that system.** By [decision 0099](0099-storage-dependencies-logs-and-two-rules-for-retries.md), point 3, Rust uses the encryption that Windows brings. While Windows checks a certificate, it can by default ask two kinds of hosts:

- **For a missing certificate, the address that stands in the server's certificate** ([Microsoft's page](https://learn.microsoft.com/windows-server/security/authority-information-access-retrieval)).
- **For a root that the machine does not know, Microsoft's update site** ([Microsoft's page](https://learn.microsoft.com/windows/client-management/mdm/policy-csp-admx-icm#certmgr_disableautorootupdates)).

A program can forbid both when it [asks Windows for the check](https://learn.microsoft.com/windows/win32/api/wincrypt/nf-wincrypt-certgetcertificatechain). In Rust, the crate `schannel` does the asking. It forbids neither, and offers no setting for it.

**The others can keep 0106.** .NET forbids both requests on Windows with the settings of 0106, point 4. Rust on Linux asks nobody. As we read it, a small check of Spruit's own can forbid it on macOS.

## Decision

1. **In Rust on Windows, Spruit keeps Windows' own encryption, and point 1 of 0106 does not hold there.** Windows may fetch a missing certificate, and may ask Microsoft's update site about a root that it does not know.
2. **All else of 0106 holds there too.** Above all, nobody is asked online whether a certificate has been withdrawn. Windows only looks at what the machine has stored about that.
3. **The documentation says so,** where it says what Spruit asks other hosts. It names the two settings with which an administrator turns these requests off for the whole machine:
   - for a missing certificate, "Allow issuer certificate (AIA) retrieval during path validation", in the group policy's "Certificate Path Validation Settings";
   - for roots, the group policy "Turn off Automatic Root Certificates Update".
4. **Spruit connects on threads of its own there.** Windows' check holds up the thread that it runs on, and Spruit cannot break it off. On a thread of its own, a try to connect still ends after 30 seconds without a byte ([decision 0093](0093-more-exact-rules-for-waiting-and-trying-again.md), point 3), and the program's other work goes on. The number of these threads has a limit. While all are held up, a new try waits for one, within its 30 seconds.
5. **No test and no text claims more than that.** What is tested on other systems for point 1 of 0106 is not said of Rust on Windows.

This holds for every connection for which Rust uses Windows' own encryption. Today that is storage. Which encryption Rust uses for the connection to a hub is not decided yet.

## Consequences

- **Whoever answers in storage's place can make the machine send a plain request to an address of their choice,** also inside the network, and more than once. They learn when it was sent. It carries no token and no event.
- **They can't make Spruit trust them that way.** The certificate still has to lead back to a root that the machine trusts, and has to be for the right name.
- **A slow address can keep such a thread busy for a while after Spruit has given up.** If all of them are busy, Spruit makes no new connection to storage until one is free. The program's own runtime does not wait for them when it ends.
- **A later check on the same connection can hold up a thread of the program's runtime** until Windows gives up. We found no documented limit for that. On a runtime with a single thread, it is the whole program, and the 30 seconds don't hold then. Windows asks for such a check when the server [sends certain messages](https://learn.microsoft.com/windows/win32/secauthn/decryptmessage--schannel#remarks) after connecting. It only takes long if Windows fetches a certificate again and the address is slow. A stranger cannot choose the address then, since the server has passed the check once. The documentation says so.
- **.NET and Rust differ on Windows.** With a server that leaves out a certificate, Rust can connect where .NET refuses.
- **The two settings are for the whole machine,** and so for every program on it. Without the second kind of request, somebody has to bring new roots to the machine in another way.

**Not tried:** that connecting on threads of its own can be built as we read it. If it can't, that is a new question.

## Alternatives considered

- **`rustls` and `aws-lc` on Windows too, as on Linux.** Nobody would be asked. But building Spruit there would need a C compiler, which 0099 avoids. And a certificate that an administrator has installed to fill a gap would count only if Spruit loads it itself.
- **To call Windows' check ourselves, and forbid both requests.** That keeps 0106 whole. But it needs `unsafe` code, which the crate forbids, and a connection that we put together ourselves, at the place where a mistake lets a wrong server in.
- **The whole connection on threads of its own, and not only connecting.** No check would hold up the program. But Spruit would need a tokio runtime of its own there, and all bytes from storage would pass from one thread to another, for a case that should be rare. It can still be done later, since nothing that a program sees would change.
- **No threads of Spruit's own.** It is the least code. But whoever answers in storage's place could hold up a thread of the program at every new connection.
- **To ask the makers of `schannel` for a setting.** This decision does not depend on it, and it stays possible. With such a setting, the exception could go.
