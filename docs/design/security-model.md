# Security model

> *What Spruit trusts, what it promises, and what is left to the program that uses it. Today Spruit reads one Capture file, from a
> local disk or from bytes that the program has. What is marked "built" is in place, and what is marked "design" is decided, and no program can use it yet. "Planned" is work for
> the first release. The last section lists questions that are still open.*

> **Status:** as of 28 December 2026. No release has been made. Spruit has no public way yet to read from Azure.

This page is for somebody who assesses the security of a system that uses Spruit, and for a reviewer who checks Spruit's code. To report
a vulnerability, see the [security policy](../../SECURITY.md).

The page collects what the specification, the decision records and the contributor guides say, and links to them. It adds advice for users, and no rules for Spruit.

- **Built:** the code, or the set-up of the repository, does it today.
- **Design:** it is decided or written down as a rule, and no program can use it yet. Some of its code can be in the libraries already, with tests.
  That code is *built, not yet exposed*: no program can call it yet. The [roadmap](../../ROADMAP.md#where-to-start) lists these parts.
- **Planned:** it is work to be done for the first release.

Some words that the page needs:

- **Capture** is the part of Azure Event Hubs that writes events to files in Azure Storage.
- **A handler** is code of yours that Spruit calls with a batch of events.
- **A checkpoint** is a saved position, from which a read goes on after a restart.
- **The owner** of a group of partitions is the copy of a service that has been given the group to read. A group can have one partition.

## At a glance

No release has been made, and Spruit has no public way yet to read from Azure. If you copy a row, copy its marks too: only what is marked "built" protects you today. Code that is built and not yet exposed protects nobody yet.

| Area | What Spruit trusts | What it promises | What it does not cover | What you do |
| --- | --- | --- | --- | --- |
| [Capture files](#capture-files) | Whoever can write the file. The bytes are checked | **Built:** the decoder checks every length, has limits, and ends with events or an error if there is enough memory | Forged events. How long a file takes. A small crafted file can need almost 2 GB in .NET and about 700 MiB in Rust | Let nobody but Capture write to its container. Limit the memory of a process that reads files from others |
| [Answers from the network](#answers-from-the-network) | What storage and the hub say about which files and events exist | **Design:** certificates are always checked. For storage, answers are checked and limited too, and each request has a time limit unless you switch it off. *Built, not yet exposed:* the check of the certificates of storage and of the hub, a limit of 64 KiB for the hub's answer to a token, and one of 2 MiB for a message | Still open for the hub: limits for its other answers over AMQP, how much it may send beside messages that nobody asked for, and how long a read waits for live events. A proxy or gateway with a certificate that the machine trusts for the name can read everything. A certificate that was withdrawn but has not expired can still be accepted | Keep the time limit for storage, or choose another. Decide which certificates the machine trusts. If a server leaves out one that is needed for the check and the machine doesn't have it, install it on the machine |
| [Sign-in and tokens](#sign-in-and-tokens) | The credential and the addresses that you give | **Built:** errors about a file leave out what looks like a secret in its name. **Design:** settings refuse connection strings and signed URLs, and a second credential is for storage alone. *Built, not yet exposed:* the sign-in to storage, whose token goes to the container's own host alone, and the sign-in to a hub, with a token of its own | A key on its own in the settings. A wrong namespace or container address: it gets your tokens | Grant only the rights that are needed. Take addresses only from sources that you trust |
| [Paths on a disk](#paths-on-a-disk) | The path that you give, and that the file stays as it is | **Built:** only a regular file is read, with rare exceptions | Links are followed, and no folder is a limit. A drive that hangs | Check a path that comes from others, and keep secrets out of it |
| [Handlers and other code of yours](#handlers-and-other-code-of-yours) | Your code, which runs with all the rights of your program | **Design:** a batch whose handler failed is not saved | Code that hangs. Errors of your own stream | Treat what is in an event as untrusted input |
| [The checkpoint store](#the-checkpoint-store) | The store, and everybody who can write to it | **Design:** a store has to refuse the writes of a former owner. How it does that is open | Checkpoints that somebody changes on purpose. Events that come twice | Let only the service itself write there |
| [Packages](#packages) | nuget.org, crates.io, GitHub, and the libraries that Spruit uses | **Built:** dependencies are checked for known vulnerabilities. **Planned:** publishing without a stored key, in Rust after a crate's first version | Spruit's own copy of a decompressor for Rust, which is checked by hand | Keep Spruit and its dependencies up to date |
| [Logs, metrics and traces](#logs-metrics-and-traces) | Your code that receives them | **Built:** an error about a file holds no body and no property. **Design:** neither does Spruit's telemetry, but for the ids and flags of a sender's trace. In .NET, the storage library's own logs and traces are off for Spruit's client | Names of hubs and hosts, and sequence numbers: they can be reported. The storage library's own logs and traces in Rust. What Spruit does about those of the AMQP libraries is open | Decide who may read them. In Rust, keep the storage library's Cargo feature `debug` off |

## Capture files

**A small file can make Spruit use much memory.** A crafted file of less than 1 MB can need almost 2 GB in .NET and about 700 MiB in Rust. These are examples, and not upper limits. Both are measurements of ours with files made for it, of 24 December 2026
([the one for .NET](https://github.com/pcshrosbree/spruit/pull/274)). The decoder has
[limits](../../spec/capture-file.md#limits), and a program can't set them yet.

Built:

- **Given enough memory, the decoder ends with events or an error, whatever the bytes are** ([CAP-1](../../spec/capture-file.md#reading)). Good events can come out before the error. Both
  languages read the same [damaged files](../../testdata/capture/README.md) in their tests, and have tests with random damage. Both have fuzz targets, which are run by hand; CI runs them over fixed inputs only. Rust also has
  [proofs](../contributing/rust.md#kani) for parts of the decoder, each within bounds.
- **Every length is checked before memory is taken for it** (CAP-1, [CAP-32](../../spec/capture-file.md#limits)).
- **No event comes out of a block that can't be decoded** ([decision 0041](../decisions/0041-nothing-of-a-faulty-block-is-delivered.md)).

What this does not cover:

- **A lack of memory.** Where the system reports one, .NET gives an `OutOfMemoryException` and Rust an error of its own. But in Rust, the process ends if one of a few
  small allocations fails. The system can also end a process that goes over a memory limit.
- **Time.** No limit bounds how long a file takes. In one trial of the decompressor for Rust, the slowest stream took 10 times as long for each byte as the slowest ordinary file
  ([decision 0046](../decisions/0046-our-own-copy-of-a-decompressor-for-rust.md)). We know of no such measurement for .NET.
- **A file that is well formed and wrong.** A file has no signature and a block no checksum. Whoever can write to the container can make up events.
- **A file that was cut exactly between two blocks.** It looks whole.
- **A sound file that goes over a limit.** It is refused.
- **An event that can't be read.** One event without a usable time or offset, or with a text that is not valid UTF-8, ends the read. A restart that comes to the same event fails again
  ([EVENT-4 and EVENT-5](../../spec/event-model.md#fields), [CAP-24](../../spec/capture-file.md#values)). Whether such a text in a property should do that is open
  ([#20](https://github.com/pcshrosbree/spruit/issues/20)).

**What you do:** let nobody but Capture write to its container. Give a process that reads files from others a memory limit, and be ready for it to end.

## Answers from the network

Design, for storage and the hub ([decision 0101](../decisions/0101-how-spruit-connects.md)):

- **Every connection to storage and to the hub is encrypted, and its certificate is checked** against the container's host or the namespace's own name. Only the request to a proxy to open a tunnel, and its reply, are in clear text. The request names the host to connect to, which for the hub is that of `ConnectTo` if it is set. No setting turns that off or accepts another name. Spruit trusts the certificates that the
  machine trusts.
- **To check a certificate, Spruit asks no other host.** It fetches no missing certificate. If the server leaves out one that is needed for the check and the machine doesn't have it, the connection is refused.
  Spruit also doesn't ask whether a certificate has been withdrawn. One that was withdrawn but has not expired is accepted, if it passes the other checks. Whoever has its private key can pass as the server until it expires, if they can also take its place on the network
  ([decision 0106](../decisions/0106-what-spruit-asks-other-hosts-while-it-checks-a-certificate.md)). The operating system and your program's credential can still ask other hosts, by their own rules.
  In .NET, the settings for this are *built, not yet exposed*, for storage and for the hub, with tests on Linux and Windows that would see such a request. In Rust, the check of the certificate is *built, not yet exposed*, for both, and no such test exists yet.
- **In Rust on Windows, that is different, for storage and for the hub.** Windows checks the certificate there, and can fetch a missing one from the address that the server's certificate names. Whoever answers in the place of one of them can so make the machine send a plain request to an address of their choice, also inside your network. It carries no token and no event, and which servers Spruit trusts doesn't change. Windows can also ask Microsoft's update site about a root that it doesn't know. An administrator can turn off both for the whole machine: with "Allow issuer certificate (AIA) retrieval during path validation" and "Turn off Automatic Root Certificates Update". If an address that Windows asks is slow while Spruit is connected, a thread of your program's tokio runtime can stand still until Windows gives up. With a single thread, that is the whole program ([decision 0114](../decisions/0114-certificates-in-rust-on-windows.md) and [decision 0159](../decisions/0159-encryption-for-rusts-connection-to-a-hub.md)).
- **On macOS, this is not confirmed.** We haven't been able to confirm that nothing is fetched while a certificate is checked, and we don't promise it there. If something is fetched, a server that leaves out a certificate can be accepted. Which servers Spruit trusts doesn't change. If you have to be sure, limit which hosts the machine can reach ([decision 0115](../decisions/0115-certificates-on-macos.md)).
- **A proxy or a gateway passes on what it can't read.** The exception is one with a certificate for that name that the machine trusts, as a proxy that inspects TLS has. It can read the tokens and the events.
- **If a proxy fails, Spruit never sends that request directly instead.** But once a question to the hub has two ways, one that fails over HTTPS can go over AMQP, which leaves the proxy if it runs over TCP
  ([decision 0077](../decisions/0077-how-the-reader-asks-the-hub.md), point 4).
- **To open a connection has an end,** set by the part of Spruit that asks for it. What is held of the answers of a proxy or a WebSocket server is limited. The values are open.
- **Spruit never follows a redirect.** Text from a proxy, a gateway or a library stays out of Spruit's errors, their causes, logs and traces. An error can give the HTTP status.

Design, for storage:

- **The container's address must use `https`.** It holds no user name, no password, no query and no fragment ([decision 0059](../decisions/0059-a-hubs-settings-are-plain-data.md), point 4).
- **An answer has to hold what was asked for.** Spruit checks the version, the range and the length of each part of a file, and limits a page of a listing in entries and bytes. It never joins parts
  of two versions of a file ([decision 0072](../decisions/0072-the-storage-library.md), points 7, 8 and 10).
- **Each request that a read needs has a limit of five minutes,** with all its tries and the token for it. You can set another limit or none. A part that was fetched ahead can take twice as long, and a whole
  read has no limit ([decision 0085](../decisions/0085-how-long-spruit-waits-for-storage.md), points 1 to 5).

For the hub, the contributor guides demand that its bytes count as untrusted and that every buffer is bounded ([.NET](../contributing/dotnet.md#untrusted-input), [Rust](../contributing/rust.md#untrusted-input)). *Built, not yet exposed,*
in both languages: once the login is done, a frame from the hub can have at most 64 KiB. The hub's answer to a token can have at most 64 KiB too, and a connection that brings no byte for two minutes ends. A message can have at most 2 MiB, and Spruit asks the hub for no more messages than may wait. If the hub sends a larger one or more than that, if the numbers of its deliveries have a hole, or if it takes back a message that it has begun to send,
the read ends with an error. Nothing comes out of a message that was taken back, even if what has come of it can be read as an event. The settings for these limits, and the limit in bytes, are designed ([decision 0123](../decisions/0123-limits-of-a-live-read.md)). Other limits are [open](#open-questions), some of those on time too. By the design, a read can wait for the hub without an end: if the hub's receiver brings nothing, and the hub gives no useful answer when it is asked for its newest event. The reader then asks again and again. That is so at a silent live link ([decision 0166](../decisions/0166-when-a-live-read-hears-nothing.md), point 6), and when the read goes live because Capture has stalled ([decision 0187](../decisions/0187-before-a-switch-after-a-stall-calls-events-lost.md)). An event or a useful answer can end the wait, and so can a new file if the read may use the files.

**What you do:** keep the time limit for storage, or choose another. Decide which certificates the machine trusts. If a server or proxy leaves out one that is needed and the machine doesn't have it, install it on the machine.

## Sign-in and tokens

Built:

- **An error about a file leaves out what looks like a secret in the file's name:** the query and the fragment of a URL, and any name that seems to hold a password
  ([CAP-33](../../spec/capture-file.md#errors)). This can't find every secret.

Design:

- **A hub's settings have no place for a secret.** Spruit refuses connection strings and signed URLs there, and repeats a refused value in no error, log or trace. A key on its own can pass as ordinary text
  ([decision 0059](../decisions/0059-a-hubs-settings-are-plain-data.md), points 4 and 5). In Rust, the check of the container's address and of the hub's name is *built, not yet exposed*.
- **The setting `ConnectTo` says only where the connection goes.** Spruit sends the token after it has checked the certificate against the namespace's name. So another host can't read it, unless it can show such a certificate that the machine trusts ([decision 0101](../decisions/0101-how-spruit-connects.md), points 12 and 13).
- **The proxy's address holds no password.** Spruit refuses one there, and in a proxy variable of the environment that it would use (decision 0101, points 10 and 14).
- **You choose the identity.** Spruit never looks for one. If you give a second credential, it is for storage alone, and the first is then never used for storage (decision 0059, points 7 and 10).
- **A token for storage goes to the container's own host alone.** Before each request, Spruit compares the scheme, the host and the port with the container's address, and sends nothing if one differs. It follows no redirect.
  What your credential throws, or in Rust the error that it gives back, stands in no error of Spruit's, since its text can hold a secret. This is *built, not yet exposed*.
  In Rust, an error that your credential gives back for a storage token counts as a failed attempt, also if it reports a lack of memory ([decision 0130](../decisions/0130-more-exact-rules-for-reading-files-from-storage.md), point 14). We leave it at that for two reasons. To look for a lack of memory would take more code in a part that all requests share. And it would help only if the credential kept the original error inside its own.
- **A token for a hub is never used for storage, and a token for storage never for a hub.** Spruit asks your credential for each with the scope of that service. What your credential throws stands in no error about the hub either.
  This is *built, not yet exposed*. In Rust, Spruit overwrites the frame that it writes with a token in it. The token as your credential gave it isn't Spruit's to overwrite.
- **Spruit's errors about storage use its own words.** They hold no text of storage or of its library, because Spruit doesn't control what stands in it. The same goes for its logs and traces
  ([decision 0072](../decisions/0072-the-storage-library.md), point 11).

**What you do:** the namespace and the container's address decide who receives your tokens. Spruit has no list of Azure's own host names to compare them with, so take them only from sources that you trust. Prefer a managed
identity to keys. Grant only the rights that [the security policy](../../SECURITY.md#using-spruit-safely) names: *Azure Event Hubs Data Receiver* on the hub, *Storage Blob Data Reader* on Capture's container, and write
rights for the checkpoint store alone. If Spruit is to look up Capture's settings itself, it needs a right to read the hub's management too. Give it the settings to avoid that.

## Paths on a disk

Spruit opens the path that you give. It follows links, and doesn't keep a read inside a folder. In .NET, each loop over the events opens the path anew. The asynchronous read opens it on a thread of its own, which takes over what flows with the caller. On Windows, that can include another user, on whose behalf the program opens the file.

Built, for [CAP-37](../../spec/capture-file.md#where-the-bytes-come-from):

- **Only a regular file is read.** A folder, a pipe or a device gives an error. Spruit looks at the path first, and then at the file that it has opened. There are rare
  exceptions: a pipe that takes the file's place between the two looks can make the read wait, and on .NET 10, a device that does the same can pass for an empty file.
- **Nothing is read beyond the length that the file had when it was opened.**

What this does not cover:

- **A file that changes during the read.** Spruit notices only some changes. Any other can go unnoticed, or look like damage.
- **A disk or a network drive that hangs.** The plain read in .NET and the read in Rust wait as long as it does. **Built:** the asynchronous read of a path in .NET has a limit of five minutes for each step, unless the program sets another one or none. A step that hangs can stay behind after that. While 16 or more ended loops in the process still have such a step, closing the file included, new asynchronous reads of a path are refused ([CAP-38](../../spec/capture-file.md#where-the-bytes-come-from); [decision 0090](../decisions/0090-corrections-to-how-spruit-waits-and-tries-again.md), points 17 to 22; [decision 0093](../decisions/0093-more-exact-rules-for-waiting-and-trying-again.md), point 26). Rust gets no such reads ([decision 0082](../decisions/0082-more-ways-to-read-one-capture-file.md), point 3).
- **The path itself.** An error can show it, in .NET also with the folder that a relative path was found in.

**What you do:** check a path that comes from somebody else before you give it to Spruit. Give it no path of the system's own files, such as those under `/proc` on Linux. Some give their length as 0, but are very long, or wait
when they are read. In .NET, such a file can hold up the read. In Rust, it gives an error at once, like an empty file. Keep secrets out of the path and its folders. Keep the file unchanged during the read, and in Rust as long as
your program uses the opened file.

## Handlers and other code of yours

Handlers run in your process, with all its rights, and Spruit trusts them. The same goes for all other code that you give to Spruit: the function that decides about gaps, a retry
strategy, a credential, an implementation for metrics, a stream of your own and, later, another decoder.

Design:

- **Spruit saves nothing for a batch whose handler failed** ([decision 0058](../decisions/0058-a-run-and-how-it-saves-stops-and-fails.md), point 5).
- **A retry strategy gets no text of storage or its library** ([decision 0086](../decisions/0086-a-program-can-bring-its-own-retry-strategy.md), point 6).

What this does not cover:

- **One failure for all.** A handler that fails ends the whole run, for all its partitions. Your host has to start it again ([decision 0058](../decisions/0058-a-run-and-how-it-saves-stops-and-fails.md), point 12).
- **Code that hangs.** Spruit can't interrupt it. A handler, a strategy or a stream that doesn't return can hold up the read.
- **An error of your own stream.** If Spruit reports it, it doesn't change it, so the error can hold a secret. And if
  the stream can't give its length, events can be missing at its end without an error ([decision 0082](../decisions/0082-more-ways-to-read-one-capture-file.md), points 6 and 10).
- **Another decoder.** Spruit still checks the file's container and its schema. But it can't check that the events are those in the file, and doesn't bound the decoder's memory or time
  ([decision 0037](../decisions/0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md), points 6 and 7).

**What you do:** treat what is in an event as untrusted input, whether it comes from a file or from the hub. The sender chooses the body, the application properties, the message's own fields, such as the message id, the user id and the subject, the partition key, and annotations of its own. Take none of them as proof of who sent the event. Whoever can write a file can choose every field. Spruit checks how an
event is stored, and the few fields that it needs for reading. Whether the contents are safe for your program is for your program to check.

## The checkpoint store

Whoever can write to the store decides where a read goes on, and so which events your program gets again, or never gets.

Design:

- **Every store has to refuse a former owner's writes,** and a write that arrives late must never replace a newer checkpoint ([Coordination](coordination.md#coordinator);
  [decision 0058](../decisions/0058-a-run-and-how-it-saves-stops-and-fails.md), point 11). How a store does that is [open](#open-questions).
- **A checkpoint holds positions and times,** and no body and no property of an event ([Coordination](coordination.md#checkpoints)).
- **If the store doesn't answer at the start, the run fails.** It never takes that for a first start ([decision 0058](../decisions/0058-a-run-and-how-it-saves-stops-and-fails.md), point 3).
- **With a coordinator, a live read is exclusive in its consumer group.** It disconnects the readers of the partition there that are not exclusive, and exclusive ones with a lower number, such as a former owner. One with a higher number, whoever runs it, can keep Spruit out
  ([decision 0052](../decisions/0052-the-consumer-group-of-a-live-read.md)).
- **A resume normally compares three fields of the event with the checkpoint.** If only the offset differs, the match counts as probable, and a gap item says that it is unproven. With `Gaps.Stop`, the read ends there
  ([decision 0098](../decisions/0098-when-only-the-offset-differs.md)). In some cases it goes on without having found the event ([invariant 5](invariants.md)). The comparison finds mistakes. It is no protection against
  somebody who changes a checkpoint on purpose.

What this does not cover:

- **A former owner can go on reading files for a while,** until it learns that it has lost the group.
- **Events can come again** after a restart ([invariant 14](invariants.md)), and when a group goes to another owner. For a short time, both owners can then work on the same events
  ([decision 0058](../decisions/0058-a-run-and-how-it-saves-stops-and-fails.md), point 18).

**What you do:** give the service a container of its own for checkpoints, and let nothing else write there. Give it a consumer group of its own too, the same for all its copies.

## Packages

Built:

- **Known vulnerabilities:** the dependencies of the Rust crates are checked on pull requests that touch Rust, and daily. An ordinary restore of the .NET solution checks its packages, and a daily run checks them afresh, with the
  tools. Code scanning runs on every pull request, and a new alert of high severity or above blocks the merge ([Continuous integration](../contributing/git-workflow.md#continuous-integration)).
- **Where dependencies come from:** nuget.org for .NET ([`NuGet.Config`](../../NuGet.Config)) and crates.io for the Rust crates ([`deny.toml`](../../rust/deny.toml)).
  Only the fuzz targets, which are never published, also take code from GitHub, at a fixed commit.
- **The workflows** need no stored secrets, and have read rights by default. Two jobs have more, for publishing the documentation and for code scanning. Every third-party action is pinned to its exact commit (Continuous integration, as above).
- **Unsafe code:** the Rust crates [forbid it](../contributing/rust.md#unsafe-code). The .NET library has none today, and [new unsafe code needs a maintainer's approval](../contributing/dotnet.md#stop-and-report). This says nothing about the
  libraries that Spruit uses.

What this does not cover:

- **A second person's approval.** Every change to `main` needs a pull request and passing checks. But Spruit has one maintainer, so no approval by somebody else is required
  ([Pull requests](../contributing/git-workflow.md#pull-requests), point 7).
- **Older versions.** Once there are releases, only the newest version of a package gets fixes, so a fix can mean an upgrade ([security policy](../../SECURITY.md#supported-versions)).
- **Microsoft's libraries.** The Event Hubs package for .NET depends on Microsoft's libraries for storage and for AMQP, so every program that uses Spruit's .NET package brings them and the packages they need, also one that only reads files from a disk. The Rust crate brings the one for storage too by default; a program can leave it out by disabling the Cargo feature `storage`, provided no other dependency enables it ([decision 0099](../decisions/0099-storage-dependencies-logs-and-two-rules-for-retries.md), point 4).
- **Spruit's own copy of a decompressor for Rust.** It is exempt from the strict lints of the crate, and no tool checks it for advisories. Corrections are brought over by hand, and the dependencies of Rust's fuzz targets are checked by hand too
  ([decision 0046](../decisions/0046-our-own-copy-of-a-decompressor-for-rust.md)).
- **An encryption library other than `aws-lc`.** In Rust on Linux and macOS, Spruit uses the one that your program sets for its process, for its connections to storage and to a hub. Spruit is tested with `aws-lc` alone. A fault in the library that you set also affects those connections
  ([decision 0116](../decisions/0116-which-encryption-library-rust-uses.md) and [decision 0159](../decisions/0159-encryption-for-rusts-connection-to-a-hub.md)).
- **Where an assembly comes from.** A strong name is no proof of that: the private key for the .NET assemblies is public on purpose
  ([decision 0038](../decisions/0038-strong-names-for-the-dotnet-assemblies.md)).

On nuget.org, the name prefix `Spruit` is reserved for the maintainer's account.
Planned for the first release, and not in place ([#32](https://github.com/pcshrosbree/spruit/issues/32)): publishing from GitHub without a stored key, and a rule that protects the release tags. The first version of each crate still needs a token of crates.io. The first .NET packages will have the signature of nuget.org, and none of the author's.

**What you do:** keep Spruit and its dependencies up to date.

## Logs, metrics and traces

Built:

- **An error about a file holds no body, no property key and no property value** ([CAP-33](../../spec/capture-file.md#errors)). It can hold the file's name, sequence numbers, and up to 32 bytes of
  an unknown codec's name, with every byte escaped that is not printable ASCII.

Design:

- **Spruit's telemetry never holds** a property key or value, a body, a partition key, a message id, a token, a connection string or a signed URL
  ([Telemetry](telemetry.md#rules), rule 4).
- **There is one exception, for traces:** a link to an event's sender holds the ids of the sender's trace and span, and its flags. The sender chooses these, and they have to have the right form. The link holds nothing else of the
  event ([decision 0091](../decisions/0091-what-spruit-does-for-traces.md), point 3).
- **What it does hold:** metrics, logs and spans can name the namespace, the hub and the partition. Logs and spans can also hold sequence numbers, and spans the consumer group and the name of the host that was asked, which for storage gives the account's name.

- **In .NET, Spruit switches off the storage library's own logs and traces,** for the client that it makes
  ([decision 0099](../decisions/0099-storage-dependencies-logs-and-two-rules-for-retries.md), point 5).

What this does not cover:

- **The storage library's own logs and traces in Rust.** Spruit can't switch them off alone, so your program decides what to keep of them. The library logs the addresses of requests and some headers, and normally hides the token.
  Its Cargo feature `debug` removes that protection, and the log level `debug` does not (decision 0099, point 6). In its requests to storage, Spruit gives the library no token that it could read or print.
- **The AMQP libraries' own logs and traces.** What Spruit does about them is [open](#open-questions).

**What you do:** decide who may read your logs, metrics and traces. Check what your own code logs of an event. In Rust, make sure that nothing in your program turns on the storage library's Cargo feature `debug`.

## Open questions

Spruit promises nothing on these points today. These are the ones that matter most for security, and not all that are open.

| Question | Related work |
| --- | --- |
| How large may an answer of the hub over AMQP be, other than the one to a token, and one of a proxy or a WebSocket server? And how much may a hub send that nobody asked for, such as many small frames, or sessions that it opens by itself? | Decisions [0077](../decisions/0077-how-the-reader-asks-the-hub.md) and [0101](../decisions/0101-how-spruit-connects.md) ask for limits on answers and give no values. For the hub's answer over HTTPS, both libraries have one: 64 KiB. Its answer to a token over AMQP has the same in both, and a message has 2 MiB |
| How long does a read wait for the hub, for a checkpoint store or for a coordinator? | Decisions [0166](../decisions/0166-when-a-live-read-hears-nothing.md) and [0187](../decisions/0187-before-a-switch-after-a-stall-calls-events-lost.md) for a hub that brings nothing: the wait can go on without an end as long as the hub gives no useful answer. For the others, "Not settled here" in [decision 0085](../decisions/0085-how-long-spruit-waits-for-storage.md) |
| What happens with a checkpoint that is damaged, or that somebody has changed on purpose? | [#31](https://github.com/pcshrosbree/spruit/issues/31) has the open points on checkpoints, but not this one |
| How does a store refuse the write of a former owner? | [#31](https://github.com/pcshrosbree/spruit/issues/31) |
| Can a hub be opened with a key or a connection string in place of a credential? | [#34](https://github.com/pcshrosbree/spruit/issues/34) |
| Are the decoder's limits the right ones? | [#20](https://github.com/pcshrosbree/spruit/issues/20) |
| How can you check where a package came from? | [#32](https://github.com/pcshrosbree/spruit/issues/32) has the publishing, but not this |
| What does Spruit do about the AMQP libraries' own logs and traces? | None yet. [Decision 0099](../decisions/0099-storage-dependencies-logs-and-two-rules-for-retries.md) settles it for the storage libraries only |
