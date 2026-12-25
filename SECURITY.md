# Security policy

## Supported versions

Spruit has not made a release yet. Security fixes go to the `main` branch. Once packages are
published, the maintainer releases each package's security fixes as new patch versions in its
latest minor series. Older minor series are not patched.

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
2. The maintainer assesses its severity and keeps you informed of progress.
3. The maintainer agrees the disclosure date with you. Once the vulnerability is fixed, the
   maintainer publishes patched packages and a security advisory. The advisory credits you unless
   you prefer to stay anonymous.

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
