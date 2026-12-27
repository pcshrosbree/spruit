# Security policy

## Supported versions

Spruit has not made a release yet. Security fixes go to the `main` branch. Once packages are
published, only the newest version of each package gets fixes, in a new version of that package.
Older minor series are not patched. [Decision 0102](docs/decisions/0102-which-versions-get-fixes.md)
has the details.

## Reporting a vulnerability

**Do not report security vulnerabilities in public issues, discussions or pull requests.**

Report them privately through GitHub:
[**Report a vulnerability**](https://github.com/pcshrosbree/spruit/security/advisories/new)
(the repository's *Security* tab, then *Report a vulnerability*).

If private reporting is not available, email the maintainer at
[spruit@rydra.dev](mailto:spruit@rydra.dev) instead.

Please include:

- a description of the vulnerability and its impact;
- the steps to reproduce it, or a proof of concept;
- the affected packages and versions, if known;
- any mitigation you have found.

## What to expect

1. The maintainer acknowledges the report within 7 days.
2. The maintainer assesses its severity, and sends you news at least every 30 days until the
   report is closed. No date is promised for a fix.
3. The maintainer agrees the disclosure date with you. If you have agreed on none, you may publish
   90 days after your report, whether or not there is a fix.
4. On the agreed date, the maintainer publishes a security advisory. If none was agreed, the
   advisory follows once there is a fix, or once you have published. If there is a fix, a new version
   of each affected package comes out with the advisory, for packages that have been released. The
   advisory credits you unless you prefer to stay anonymous.
5. When a vulnerability in a released Rust crate becomes public, fixed or not, the maintainer also
   reports it to [RustSec](https://rustsec.org/), whose list `cargo audit` and `cargo deny` read.

Spruit has one maintainer. If an illness or an accident keeps the maintainer from answering, the 90 days
still count from your report.

## Using Spruit safely

Spruit is designed to read from Azure Event Hubs and Azure Storage with credentials you supply.
The [security model](docs/design/security-model.md) says what it trusts, what it promises and what
is left to you.

- Prefer Microsoft Entra ID with a managed identity over connection strings or SAS keys.
- Grant read access only: the *Azure Event Hubs Data Receiver* role on the hub, and *Storage
  Blob Data Reader* on the Capture container. The one exception is checkpoint storage, which
  needs write access to its own container only.
- Reading the Capture configuration from Azure Resource Manager, rather than supplying it
  explicitly, also needs read access to the event hub's management plane, such as the *Reader*
  role on the hub. Supply the configuration explicitly to avoid that grant.
- Event bodies and properties are your data. Spruit must never log them. Check whether your
  own code logs them.
