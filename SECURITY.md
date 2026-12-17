# Security policy

## Supported versions

Spruit has not made a release yet. Security fixes go to the `main` branch. Once packages are
published, the latest minor release of each package receives security fixes.

## Reporting a vulnerability

**Do not report security vulnerabilities in public issues, discussions or pull requests.**

Report them privately through GitHub:
[**Report a vulnerability**](https://github.com/pcshrosbree/spruit/security/advisories/new)
(the repository's *Security* tab, then *Report a vulnerability*).

Please include:

- a description of the vulnerability and its impact;
- the steps to reproduce it, or a proof of concept;
- the affected packages and versions, if known;
- any mitigation you have found.

## What to expect

1. We acknowledge the report within 3 business days.
2. We assess its severity and keep you informed of progress.
3. Once it is fixed, we publish patched packages and a security advisory, and credit you
   unless you prefer to stay anonymous. We agree the disclosure date with you.

## Using Spruit safely

Spruit reads from Azure Event Hubs and Azure Storage with credentials you supply.

- Prefer Microsoft Entra ID with a managed identity over connection strings or SAS keys.
- Grant only read access: the *Azure Event Hubs Data Receiver* role on the hub, and *Storage
  Blob Data Reader* on the Capture container. Checkpoint storage needs write access to its own
  container only.
- Event bodies and properties are your data. Spruit must never log them; take care if your
  own code does.
