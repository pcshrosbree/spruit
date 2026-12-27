# 0059. A hub's settings are plain data, with the credentials beside them

> *A hub's settings say what to read: the namespace, the hub, and the address of the container that holds its Capture files. They hold no client and no credential, and have no place for a secret. The program gives its credential where it makes the hub, and a second one if storage needs its own. Both are the credential types that Azure's own libraries use.*

- **Status:** Superseded in part by [0081](0081-several-capture-files-of-one-second.md), [0099](0099-storage-dependencies-logs-and-two-rules-for-retries.md) and [0101](0101-how-spruit-connects.md)
- **Date:** 2026-12-24
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [decision 0011](0011-rust-runtime-and-credentials.md), where it names one library for Rust's tokens; and decisions [0010](0010-amqp-transport.md) and [0018](0018-dotnet-amqp-transport-microsoft-azure-amqp.md), one connection per namespace, for hubs that are given different credentials
- **Issue:** [#34](https://github.com/pcshrosbree/spruit/issues/34), in part: [what stays open](#still-open) is listed below

## Context

To read a partition, Spruit talks to two services: the Event Hubs namespace, and the storage account with the Capture files. [Invariant 1](../design/invariants.md) gives each partition source its own credentials, Capture location and blob name format. The first sketch of the API passed a storage container and one credential. It did not say what kind of object the container was, or whether storage could have a credential of its own. The reader is not built yet, so nothing depends on either.

**A container could be a live client,** an object of a storage library that is ready to send requests. That has three costs:

- **The settings can no longer be written down.** Such an object does not come from a configuration file as it is, and to compare or print it does not tell what it was made from.
- **A test cannot use the program's own settings.** It has to make a client for a storage account that it does not want to reach, or leave the field empty.
- **Spruit's public interface would name a storage library,** although which one Spruit uses is still open in both languages ([decision 0011](0011-rust-runtime-and-credentials.md#open), [decision 0012](0012-hand-written-avro-decoder.md#open)).

**An address alone is not enough either.** The names of the Capture files follow a format that the owner of the hub can change ([Platform facts](../design/platform-facts.md#verified-facts)). And the identity that may read the hub is not always the one that may read the container: Capture can write to [an account in another subscription](https://learn.microsoft.com/azure/event-hubs/event-hubs-capture-managed-identity#capturing-events-to-a-capture-destination-in-a-different-subscription).

## Decision

All names here are those of the sketch, and none is final.

### The settings

1. **A hub's settings are plain data:** text, numbers, times and choices. They hold no client, no credential, no secret and no function. Making them contacts nothing.
2. **They always name three things:** the namespace by its full host name, the hub, and the archive. The archive has no default, so nobody gets a read without files by leaving something out.
3. **An archive that Capture writes is the address of its container,** and the format of the blob names if that is not Capture's default:

   ```csharp
   Archive.Capture(new Uri("https://example.blob.core.windows.net/orders-capture"))
   ```

   ```rust
   Archive::capture("https://example.blob.core.windows.net/orders-capture")
   ```

   The format is Azure's own text for it, with all of its nine fields in any order, such as `{Namespace}/{EventHub}/{PartitionId}/{Year}/{Month}/{Day}/{Hour}/{Minute}/{Second}`.
   Leaving the format out means Capture's default.
4. **The settings have no place for a secret, and Spruit refuses the forms in which Azure hands them out:**
   - The namespace is a host name and nothing else. A connection string is refused.
   - The container's address has the scheme `https`, a host, and a path that names a container. It has no query, no fragment, and no user name or password. Each part of the path holds only letters, digits and hyphens, and perhaps a `$` at its start, which is enough for the names of accounts and containers. So a shared access signature does not pass, not even an encoded one.
   - The hub's name holds only what [Event Hubs allows](https://learn.microsoft.com/azure/azure-resource-manager/management/resource-name-rules#microsofteventhub): letters, digits, periods, hyphens and underscores. The same goes for the consumer group, and `$Default` is allowed there.
   - The format has all nine fields, and none of the characters `?`, `&`, `;` and `%`. Shared access signatures and connection strings need them.
5. **Spruit checks point 4 when the program sets a value,** without a request, so that settings never hold a value that was refused. It checks the text as the program gave it, before anything is shortened or decoded, and keeps nothing of it but what has passed. The error names the option and what is wrong with it. **Neither the error, nor one inside it, nor a log or a trace of Spruit's repeats the value.** This is about what a value may contain. Whether a read needs an option, and has it, is checked before the read, as decisions [0052](0052-the-consumer-group-of-a-live-read.md) and [0053](0053-which-source-a-read-uses.md) say for the consumer group. So a name with a forbidden character is refused for files only too, and a missing one is not.

### The credentials

6. **The program gives its credential where it makes the hub,** beside the settings:

   ```csharp
   await using var hub = new EventHub(settings, credential);
   await using var other = new EventHub(settings, credential, storageCredential);
   ```

   The Rust form has the same two parts. How it says the optional one is open.
7. **One credential serves the hub and its storage. If a second one is given, it is for storage alone.** The first is then never used for storage, not even if the second is refused. Spruit asks for a separate token for each service.
8. **Each hub has its own,** as invariant 1 says. A program may give the same object to several hubs. Hubs of one namespace share an AMQP connection if they were given the same object as their first credential, and otherwise not. A second credential plays no part in that. Spruit never shares an AMQP connection between different first credential objects.
9. **The credential's type is the platform's own:** in .NET the class [`TokenCredential`](https://learn.microsoft.com/dotnet/api/azure.core.tokencredential) of `Azure.Core`, and in Rust the trait [`TokenCredential`](https://docs.rs/azure_core/latest/azure_core/credentials/trait.TokenCredential.html) of `azure_core`. The credentials of `Azure.Identity` and `azure_identity` fit, and so does one that the program writes itself. Spruit adds no type of its own.
10. **The program chooses the identity.** Spruit never looks for one by itself. Renewing a token in time is Spruit's work. In .NET, the program keeps its credential usable until the hub is disposed, and disposes of it itself if that is needed. In Rust, Spruit holds a share of it for as long.

**Both languages behave the same.** In decision 0011, the runtime stays as it is. Only its point that Entra ID tokens come from `azure_identity` changes: they come from the credential that the program gives, and `azure_identity` is the usual place to get one.

## Consequences

- **A program can keep its settings in a configuration file,** and compare or print them. They still name its resources.
- **A test can use the settings that the program has in production.** Nothing in them has to be replaced. What a test opens instead of the real hub is for the testing packages, which are not built yet.
- **No check recognises every secret.** Point 4 refuses whole connection strings and signatures. A key on its own can pass, as the name of a hub or inside a format.
- **The namespace and the container's address decide who receives the tokens.** So a program must not take either from somebody whom it does not trust.
- **A program that makes a new first credential for each hub** gets a connection for each hub that it reads live. One that wants to share the connection shares the credential.
- **Spruit makes its own storage client,** from the address and the credential. A program cannot hand over one that it has set up, with a proxy or a retry policy of its own. If programs need such a thing, it becomes an option that says what is wanted.
- **The choice of a storage library stays free.** Changing it breaks no program.
- **No part of an Azure host name is built in,** so an address in another Azure cloud can be given as it is. Which tokens Spruit has to ask for there is not checked.
- **A read of [files only](0053-which-source-a-read-uses.md) that never asks the hub** needs a token for storage alone: from the second credential, or from the first if there is no second.
- **`Spruit.EventHubs` will depend on `Azure.Core`,** and pass it on to its users, also to those who only read [a file in memory](0039-a-capture-file-in-memory-and-no-channels-in-the-api.md). On 24 December 2026, version 1.65.1 brings 15 further packages on .NET 10, among them the Microsoft Authentication Library and eight `Microsoft.Extensions` packages. On .NET 11, which contains those eight itself, it brings 7. All are under the MIT licence. A program that uses `Azure.Identity` has `Azure.Core` already, perhaps in an older version. The capability that needs the package is signing in, so [decision 0027](0027-core-packages-take-only-needed-dependencies.md) allows it.
- **`spruit-eventhubs` will depend on `azure_core`,** which has had a stable version 1 since May 2026. The lowest version that Spruit asks for, and the features that it turns on, are chosen when the dependency is added, in both languages.
- **A new major version of either library that changes the type** is a breaking change for Spruit too.

## Still open

- **Keys, connection strings and shared access signatures.** The settings take none, in any case. Whether a hub can be opened with one in place of a credential stays in [#34](https://github.com/pcshrosbree/spruit/issues/34).
- **The local emulators.** The one for Event Hubs supports [neither Microsoft Entra ID nor Capture](https://learn.microsoft.com/azure/event-hubs/overview-emulator#differences-between-the-emulator-and-cloud-service). The one for storage is often reached without `https`, which point 4 refuses.
- **What else the reader has to know about Capture:** how long its window is, and whether it writes a file for an empty one ([Archive mode](../design/reader.md#files-mode)). The settings do not ask for either yet.
- **How the format's fields are filled in.** `{Namespace}` is a name and not a host name, and the two need not match if the program uses an alias. Whether `.avro` belongs to the format is to be checked too.
- **Formats whose names do not sort by time.** They can be given. How the reader finds its place in such an archive is open ([Seeking](../design/reader.md#seeking)).
- **Looking the archive up in Azure Resource Manager** ([Attaching](../design/reader.md#attaching)). If Spruit offers that, it gives the same plain data as a program that writes it by hand.
- **A hub without Capture,** and how its settings say so.
- **An address or a format that is well formed and wrong.** Spruit can report that storage refused it. But a container in which nothing matches looks like one that Capture has not written to yet. What the program then hears is to be settled with the errors ([#27](https://github.com/pcshrosbree/spruit/issues/27)).
- **The id of a source** in the items of a group ([#34](https://github.com/pcshrosbree/spruit/issues/34)).
- **All names.**

## Alternatives considered

- **A storage client in the settings.** The program could set up every detail of it. The costs are those in the context.
- **A storage client beside the settings,** in the place of the second credential. The settings would stay plain. But the public interface would still name the storage library, and Spruit would have to accept whatever the client was set up to do, such as retries that Spruit cannot count.
- **The credentials in the settings.** One object would then hold everything. It could not come from a file, and a test would have to invent a credential.
- **One credential only.** Most programs need no more. A program whose container needs another identity could then not use Spruit without a credential of its own making that tells the two services apart.
- **Two credentials, always both given.** Nobody could forget the second. But most programs would write the same one twice.
- **A type of Spruit's own for credentials,** such as a function that returns a token. Neither library would pass on Azure's packages for it, which suits a program that wants none of them. But every program that has an Azure credential would have to wrap it, and Spruit would have to define what such a function promises about the services it serves, a token's expiry and its own errors.
- **The archive as the names of the account and the container.** Shorter to write, but Spruit would have to know the host name of storage in every Azure cloud, and an address of another form could not be given.

## References

- [Decision 0007](0007-connector-interface-stays-internal.md): what a hub is opened on stays internal.
- [Security policy](../../SECURITY.md#using-spruit-safely): the roles that each service needs.
