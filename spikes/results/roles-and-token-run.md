# Roles and token run: which data role is enough, and when links with an expired token ended

> *One small Standard hub, 24 December 2026 (UTC). **An identity that holds only Azure Event Hubs Data Receiver can list a hub's partitions, ask for their properties and read them,** with Microsoft's .NET and Python libraries. **After the role was given, it took about eight minutes until listing, asking and reading had all worked twice in a row;** before that, the same call was let through once and refused the next time.
> **Four links whose token was never renewed ended about 5 or 10 minutes after it had expired,** with `amqp:link:detach-forced`.*

The tools that made this run are not in the repository, and its raw records are not published. What was expected was written down before the run.

## The roles

A new identity, a service principal, tried four calls. The set-up had checked that it held no role in the subscription and belonged to no group. Another identity then gave it one role at a time, on the resource group:

1. no role: 2 rounds;
2. Azure Event Hubs Data Receiver: 17 rounds;
3. Azure Event Hubs Data Sender in its place: 13 rounds;
4. Data Receiver again, in place of Data Sender, to prepare the links with a token: 9 rounds.

Each round tried all four calls with `Azure.Messaging.EventHubs` 5.12.2 for .NET and with `azure-eventhub` 5.15.1 for Python, each library with a fresh sign-in. All but the listing went to partition 0. Just before and just after, each library also made one extra call that should work. In steps 2 to 4 the new identity made it itself: a read, or in step 3 a send. In step 1, where it had no role, the extra call was a read with a shared access policy. A round started every 30 seconds until two in a row gave the expected answers. The limit was 10 minutes, and no step reached it.

| Role on the resource group | List partitions | Partition properties | Read | Send |
| --- | --- | --- | --- | --- |
| None | Refused | Refused | Refused | Refused |
| Data Receiver | **Worked** | **Worked** | Worked | Refused |
| Data Sender, in its place | Worked, [but see below](#what-stays-open) | Worked, but see below | Refused | Worked |

The table gives the last two rounds of steps 1 to 3, where both libraries agree. In each of those rounds, the extra call worked both before and after with at least one library. In step 1 that shows that the hub was serving reads, and in steps 2 and 3 also that the hub was letting the new identity use its role. It can't rule out a short failure in between.

### The role took minutes to arrive

The command that gave Data Receiver in step 2 returned at 03:35:35 UTC, and Azure's own list of role assignments showed the role four seconds later. The hub was slower. The times here run from that return to the end of a call, and count the calls of all 17 rounds:

| Call | First let through after | Last refused after | Changes of answer |
| --- | --- | --- | --- |
| Read, .NET | 8 s | 369 s | 6 |
| Read, Python | 252 s | 402 s | 3 |
| List partitions, .NET | 308 s | 368 s | 3 |
| List partitions, Python | 309 s | 430 s | 3 |
| Partition properties, .NET | 368 s | 338 s | 1 |
| Partition properties, Python | 369 s | 431 s | 3 |

- **One success didn't mean that the role had arrived.** Reading with .NET worked after 8 seconds, and was then refused and let through again three times, the last time after 399 seconds.
- **The calls didn't change together.** In two rounds, Python could read while listing the partitions was still refused.
- **The first two rounds in which both libraries could list, ask and read** had done so 7 minutes 40 seconds and 8 minutes 10 seconds after the role was given.
- **We had decided beforehand not to count a refusal** in a round where neither library could read both just before and just after. That was so in seven of the 17 rounds. This table shows their calls too, but the answer for Data Receiver doesn't rest on them.
- **A role that was taken away lasted too.** In step 3, reading still worked in some rounds until about 100 seconds after Data Sender was given. In step 4, sending still worked in some rounds until more than three minutes after Data Receiver was given again. In four rounds of these two steps, one library could both read and send.
- **Links met the same.** Four minutes after step 4's change, when reading had just worked twice, we tried two links with an Entra ID token. The hub accepted both tokens, but neither link stayed: one ended at once with `amqp:unauthorized-access`, the other never opened and gave no condition. Six and a half minutes later, both opened.

A tool that checks its set-up after a role was given should therefore keep trying for some minutes, and shouldn't take the first success for the end of the wait. Three changes on one evening don't show how long is always enough.

## Links whose token expired

Four links received one plain event every 30 seconds. Each had one token and never got another. Two used an Entra ID token, on partition 1; two used a shared access signature (SAS) of 10 minutes, on partition 0. All four were opened afresh after the two refused links above.

| Token | Library | From expiry to the link's end | From opening to the end | Last event before the end |
| --- | --- | --- | --- | --- |
| Entra ID | Microsoft.Azure.Amqp | 300.40 s | 64 min 59 s | 1.2 s |
| Entra ID | AMQPNetLite.Core | 600.24 s | 69 min 59 s | 1.0 s |
| SAS | Microsoft.Azure.Amqp | 599.79 s | 19 min 59 s | 30.0 s |
| SAS | AMQPNetLite.Core | 300.01 s | 14 min 59 s | 0.2 s |

- **All four ended with `amqp:link:detach-forced`,** and none with `amqp:unauthorized-access`. Their connections were still open.
- **The records show when the links ended, but they don't prove why.** Of the hub's text, our tool keeps only the words that it knows. Here these were "token", "renew", "unauthorized" and "claim".
- **Events came about 30 seconds apart until the end,** also after the token had expired: 10 to 20 events on each link, depending on how long it stayed open.
- **Every link ended within 1.2 seconds of a multiple of five minutes after it had opened.** The eight links of [spike D](spike-d.md) that weren't renewed did so too, within 1.35 seconds. This run doesn't show why some ended about 5 minutes after the expiry and others about 10. Each library had both.
- **Both Entra ID tokens had about an hour left when we got them.**

[Decision 0018](../../docs/decisions/0018-dotnet-amqp-transport-microsoft-azure-amqp.md)'s fourth check stays open: whether a link survives when its token is renewed was not part of this run.

## Against what was expected

Two values were outside the expected ranges:

- **SAS with Microsoft.Azure.Amqp:** we expected the end 285 to 315 seconds after the expiry, as in the [fidelity run](fidelity-run.md). It came after 599.79.
- **Entra ID with Microsoft.Azure.Amqp:** we expected the end 65 to 95 minutes after the opening. It came 0.9 seconds before the 65 minutes.

One wrong expectation was put in on purpose in each of the run's two tables, and both were reported.

## What stays open

- **May Data Sender alone list partitions and ask for their properties?** Both worked in all 13 rounds of that step, over six minutes. But Data Receiver had been taken away just before, and a removed role can last. The step doesn't tell the two apart.
- **Why a link ended about 5 minutes after the expiry, or about 10.**

## What was run

- **The hub:** one Standard namespace with one throughput unit, and one hub of two partitions, without Capture.
- **The machine:** a Linux x86-64 workstation, not in Azure.
- **A refusal** is what our probes recorded as one, from the library's own error. The four calls, without the extra ones, were refused 170 times. For 99 of these the records hold the condition `amqp:unauthorized-access`. For the others they hold only the type of the error: .NET's `UnauthorizedAccessException` 28 times, and Python's `AuthenticationError` 43 times.

## What this does not show

- Other tiers and regions, managed identities, and roles given on the namespace or the hub.
- How long a role takes in general.
- Reading through Kafka.
