# Spike D results: the .NET AMQP transport

> *One deployment, 21 and 22 December 2026. **Token renewal (blocker 4) has no verdict for either library:** no control
> showed that the hub enforces expiry, and each renewal run fell short of the rules for a reason of its own. **Raw bytes:**
> both libraries gave the received bytes of all 115 messages, but `GetPayload()` in Microsoft.Azure.Amqp never returned a
> whole message. Blockers 2 and 3 were not measured, so
> [decision 0018](../../docs/decisions/0018-dotnet-amqp-transport-microsoft-azure-amqp.md) cannot be accepted on these
> results. Check 1 (native AOT) was read locally, and is recorded below.*

**Since then:** decision 0018 was accepted on 23 December 2026 with these checks open. They are now a
condition for releasing the .NET live reader. Where this page says that the decision cannot be
accepted, it gives the state before that. On 24 December, separate receive loops for both libraries were published
with native AOT on Linux, Windows and macOS, and none of the three clean publishes gave a trim or AOT warning. On the same
day another run gave the verdict on token renewal that this page couldn't: with both libraries, and with SAS and Entra ID,
a link stayed open when its token was renewed ([renewal run](renewal-run.md#token-renewal)). So did one of the Rust library
`fe2o3-amqp`. Checks 2 and 3 were measured on 24 and 25 December, and both libraries cleared them
([memory, credit and takeover run](memory-credit-takeover-run.md)). Memory, credit and takeover were also
checked with `fe2o3-amqp` on 25 December ([run for Rust](rust-memory-credit-takeover-run.md)).

The tool that made these runs, `spike-amqp`, is not in the repository yet, and neither are its evidence format's
description, its tests and the template of this deployment. The command lines, source names and record names below refer to
it. The evidence logs are not published either.

The rules under "Verdict rules" were written before the first run. The tool records; it decides nothing.

## Results

The runs used one deployment, set up as described below. It was made on 21 December at 19:42 UTC, and Capture was checked
and found off before the probes were sent. One tool did both the sending and the receiving; it was built from a clean
checkout of its commit `84c41b6`, which is not published yet. All times are UTC. The verdicts apply this page's rules as
they were written before the first run.

### Runs

| When (UTC) | What | Main options of `spike-amqp` |
| --- | --- | --- |
| 21 Dec 19:43 | Send the probes | `send --mode probes` |
| 21 Dec 19:44 | Read them back, once with each library | `receive --mode raw --from 0 --count 115 --idle 60s --sent FILE` |
| 21 Dec 19:49 to 22 Dec 17:16 | Four renewal runs and eight controls, one at a time | `receive --mode renew`, with the options under [Check 4](#check-4-cbs-renewal-blocker-4) |
| 21 Dec 19:44 to 22 Dec 18:06 | A sender for each of those runs | `send --mode trickle --every 30s` |

The table leaves out the connection, sign-in and deployment options. Each trickle sender ran for its receiver's planned
duration plus 20 minutes. The runs were made on a Linux x86-64 workstation, with .NET SDK 11.0.101. The libraries were Microsoft.Azure.Amqp 2.7.5 and AMQP
Lite 2.5.5.

### Token renewal: no verdict

| Library and sign-in | The control | The renewal run | Verdict |
| --- | --- | --- | --- |
| Microsoft.Azure.Amqp, SAS | Two runs; neither showed expiry enforced | Rule 7 undecided | Inconclusive |
| Microsoft.Azure.Amqp, Entra ID | Two runs; neither showed expiry enforced | Rule 3 failed | Inconclusive |
| AMQP Lite, SAS | Two runs; neither showed expiry enforced | Rule 7 undecided | Inconclusive |
| AMQP Lite, Entra ID | Two runs; neither showed expiry enforced | Rule 3 failed | Inconclusive |

**The controls.** A control counts only if its first ending has the condition `amqp:unauthorized-access`. In all eight, the
receiver link ended with `amqp:link:detach-forced` instead, and the connection was still open:

| Control | Attempt | Expiry to link ending | Link opening to link ending | Last delivery to link ending |
| --- | --- | --- | --- | --- |
| Microsoft.Azure.Amqp, SAS | 1 | 599.8 s | 1,199.1 s | 29.1 s |
| Microsoft.Azure.Amqp, SAS | 2 | 299.9 s | 899.0 s | 29.1 s |
| AMQP Lite, SAS | 1 | 599.8 s | 1,199.8 s | 29.7 s |
| AMQP Lite, SAS | 2 | 299.9 s | 899.7 s | 29.7 s |
| Microsoft.Azure.Amqp, Entra ID | 1 | 300.4 s | 3,899.1 s | 0.1 s |
| Microsoft.Azure.Amqp, Entra ID | 2 | 300.7 s | 3,899.6 s | 0.3 s |
| AMQP Lite, Entra ID | 1 | 300.0 s | 3,898.7 s | 29.6 s |
| AMQP Lite, Entra ID | 2 | 600.5 s | 4,199.2 s | 0.3 s |

- The sender sent one event every 30 seconds, and the controls received them about 30 seconds apart until the link ended.
- Every link ended within 1.35 seconds of a multiple of 5 minutes after it opened. The logs do not show why the links
  ended.
- The second AMQP Lite Entra ID link also ended 0.46 seconds after the 10-minute grace.
- The other seven windows ended with the receiver link, before the full grace had passed. The tool accepts a link ending
  as evidence, so these logs say `evidence recorded`. None of the endings had the condition the rule needs.

Each control was repeated once. The rules say that an inconclusive control is repeated, and set no limit. We stopped at two
runs each, a limit we adopted during the deployment, after two controls had ended the same way.

One more sender log belongs to an attempt at the Microsoft.Azure.Amqp Entra ID control that we stopped before its receiver
started. It gives no evidence.

**The renewal runs.** In all four, every token request was accepted, no ending of the receiver link or its connection was
observed, and the final sample showed both open. That was 65 minutes after the first token's expiry with SAS, and 140
minutes after it with Entra ID. The rules ask for more:

- **Entra ID, rule 3.** Each renewal must extend the expiry. In each run, 36 of the 39 renewals carried the same expiry as
  the token before. The logs do not show whether it was the same token. Rule 7 also fails, read literally: it
  asks for a delivery between each pair of consecutive expiries inside the window, and 30 of those 33 expiries repeated
  the one before. Deliveries did continue between the three different expiries inside the window, and from the last of
  them to its end.
- **SAS, rule 7.** The planned end of each run coincided with the expiry of its next-to-last token: 10-minute tokens,
  renewed every 5 minutes, for 75 minutes. The run ended 0.40 seconds before that expiry with Microsoft.Azure.Amqp, and
  0.13 seconds after it with AMQP Lite. A comparison within 1 second is undecided, and rule 7 needs it.

We applied the renewal rules to the logs only after the last run, so these two limits were not known while the runs could
still be changed. A control that counted would not have given any pair a verdict.

**The sender.** Each run had its own sender, from about 5 minutes before the run to about 15 minutes after its planned end.
Every event those twelve senders sent was accepted.

### Raw-section mode

On 21 December at 19:43, 118 probe messages were sent and 115 were accepted. Each library then read those 115. Both runs
ended `evidence recorded`, and their accounting matched.

**Byte access: yes, for both libraries.** No message lacked its raw bytes, and the splitter refused none. The two ways
in differ: Microsoft.Azure.Amqp gives the bytes through its public `ToStream()`, while the tool reached AMQP Lite's
through members that are not public and could change in a later release.

**The `GetPayload()` fault: shown on the live service.**

- For 112 messages, `GetPayload()` returned fewer bytes than were received. What it returned held one data section, and was
  as long as the received message's data section.
- For the other 3 it threw: `AmqpException` for a `decimal32` and a `decimal64` application property, and
  `ArgumentOutOfRangeException` for the character U+1F600 as an application property.
- No live probe had two data sections, so these runs do not test the dropped section described under "Found before the
  first run".

**Section fidelity.** Both libraries received the same bytes for every message:

| Section | Messages received with it | Same bytes as sent |
| --- | --- | --- |
| Application properties | 115 | 115 |
| Data | 115 | 115 |
| Properties | 22 | 22 |
| Message annotations | 115 | 0 |

Every received message carried four annotations that the sender had not sent: sequence number, sequence number epoch,
offset and enqueued time. So no annotations section matched whole, and the 71 messages sent without one gained one.

Of the 44 accepted messages that were sent with an annotation, 40 arrived with it unchanged, byte for byte. The other 4
differed, in the same way for both libraries:

| Annotation sent | As received | Value |
| --- | --- | --- |
| List holding the integer 1 | The integer in a shorter encoding | Same |
| Map holding the integer 1 | The integer in a shorter encoding | Same |
| Array of 1 and 2 | The array in a longer encoding | Same |
| `decimal128` 12.5 | First value byte `0C` instead of `30` | **Changed:** 1.25 × 10⁻⁴⁶⁰⁷ |

Each row is one message. The logs do not show where the change was made. The same `decimal128` as an application property
arrived unchanged.

**Other observations.** These are outside the verdicts:

- **Refused probes.** Three annotations were recorded as refused when sent: `decimal32` and `decimal64` with
  `amqp:invalid-field`, and the character U+1F600 with `amqp:decode-error`. The log does not show whether the hub or
  something before it refused them.
- **AMQP Lite's decoder** read 3 of the 115 messages differently from their bytes. It gave U+F600 for the character
  U+1F600. Twice, in an application property and in an annotation, it read the first millisecond of the year 10000 as the
  last of the year 9999.

## Set-up for this deployment

The deployment held only what these runs use:

- one Standard namespace with one throughput unit, with shared access signatures on;
- the policy `spike-d`, with Listen and Send only;
- one hub, `small`, with one partition, one day's retention and no Capture. Raw-section mode and
  the renewal check both use it.

The load hubs that check 2 needs were not deployed.

The deployment is gone. Azure reported its deletion complete on 22 December at 18:08 UTC, and a later
check found no such resource group.

## Found before the first run: GetPayload on the fake peer

These results come from Microsoft.Azure.Amqp 2.7.5, against the tests' fake peer, on the
two-data-section message (`Messages.Plain()` in the tests). The tool receives through a
`ReceivingAmqpLink` message listener, takes `ToStream()`, and then calls `GetPayload()`. On that
path, `GetPayload()` throws `AmqpException`, and the tool records only the type. The order of
the two calls makes no difference.

The earlier research found the first of the two data sections dropped, a 151-byte payload
against 170 on the wire. It reached `ReceiveMessageAsync` and read the message's sections before
calling `GetPayload()`. When this tool's path is changed to read `Header` first, it gives that
same result: 151 bytes, and one data section where the wire has two.

`GetPayload()`'s result therefore depends on whether the message was decoded first. As built,
raw mode calls it on the undecoded message. A live run can show the throw, but not the dropped
section, which appears only after a decode. Testing the dropped section would need a decode before
the call to `GetPayload()`.

## Verdict rules (fixed before the first run)

> These are the rules applied to this deployment. They were fixed before its first run, and not changed after seeing a
> result. Five explanatory sentences were corrected afterwards, to match what the tool does and records: on a control's
> coverage, on which records the rules read, on `afterObservation`, on a control with no ending, and on the CBS links. No
> criterion changed.

A run whose last line is `inconclusive` gives no verdict, for either library, until it is run
again. A log that does not end in exactly one `run` line, with nothing after it, is read the same
way: one with no `run` line was cut short, and one with two is not one run. There is one
exception: a record that a rule below names as direct negative evidence
counts whatever the run line says, because no fuller observation could undo it.

Each check is run with both libraries. A rule names the records it reads; `U(x)` is a record's
`utc` time. For a `cbs-reply` record `r`, `E(r)` is its `expiresAt`.

### Check 1: native AOT (blocker 1)

**The build.** Check 1 reads the warnings of the live build: the tool published in `Release`
for `linux-x64` with `PublishAot=true`, without `SpikeTestHarness`. It is published with
`TrimmerSingleWarn=false`, so that a library's warnings are each listed with their member and
not folded into one warning for the assembly, and with warnings not treated as errors, so that
all of them are listed. The `obj` and `bin` folders for that runtime are removed first, so the
native compiler runs, and its output must show `Generating native code`. A publish that fails,
or that does not run the native compiler, gives no verdict and is repeated.

**The warnings.** Each distinct `IL2xxx` (trim) or `IL3xxx` (AOT) warning in that output is
classified by the first of these that applies:

1. **Off the receive path: not a blocker.** The member the warning names is outside connection,
   CBS, link and message-decoding code, such as a reflection serializer. The test: the member
   and its area are written beside the verdict, and the area is none of those four.
2. **Avoidable: not a blocker.** A change in the calling code removes it, as `UnsafeAccessor` in
   place of reflection does for the tool's raw-byte accessors on AMQP Lite. The test: with the
   change made, a new publish no longer gives the warning, and the AOT smoke test still passes.
3. **Narrowly justified: not a blocker.** One suppression of one warning code on one member,
   with a written reason why the code the analysis cannot see is kept or never reached. The test:
   the AOT smoke test runs that member in the published binary, against the fake peer, and
   passes. A suppression on a type, an assembly or a library is not narrow.
4. **Otherwise a blocker** for the library on whose receive path the warning lies.

**Limits.** The original local check covered one runtime and one SDK. The native compiler analyses only code that
the tool can reach, so library code the tool never calls gives no warning at all. The smoke test
runs the harness's build, which differs from the live build only in its transport (plain TCP to
the fake peer): a warning in the TLS path would be listed and classified, but class 3's test
could not run it. The warnings are counted from the publish output; a planted `Type.GetType` call
on a value the analysis cannot see gave one `IL2057` there, so the count sees a trim warning.

**Recorded locally.** This rule was written after the first of these publishes. An earlier
publish, after the raw-byte accessors on AMQP Lite moved from
reflection to `UnsafeAccessor`, gave no warning. The publish of the tool at the commit that adds
this rule, with .NET SDK 11.0.101 on `linux-x64`, exited 0, ran the native compiler and gave no
`IL2xxx` or `IL3xxx` warning. There is no warning to classify, so the live build shows no check 1
blocker for either library on `linux-x64`. Separately, the AOT smoke test passed for both
libraries against the harness's build of the same code. The same publish of the tool once its
sender was added, from a working tree with those changes, also exited 0, ran the native compiler
and gave no `IL2xxx` or `IL3xxx` warning; the smoke test does not run the sender.

**On three systems.** On 24 December 2026 (UTC) the [receive loops for this check](../aot-receive/README.md),
one for each library, were published with native AOT for `net10.0` on GitHub's runners, in
[the first run of the workflow](https://github.com/pcshrosbree/spruit/actions/runs/51531873330). The versions were
Microsoft.Azure.Amqp 2.7.5 and AMQPNetLite.Core 2.5.5. Each system published the loops twice. The planted publish
holds calls that are meant to give warnings, to show that the check sees them; the clean publish leaves them out.

| System | Clean publish: trim and AOT warnings | Planted publish: expected warning patterns seen | Clean publish: receive-path methods compiled | Clean publish: sample message decoded |
| --- | --- | --- | --- | --- |
| `linux-x64` (Ubuntu 26.04) | 0 | 3 of 3 | 14 of 14 | With both libraries |
| `win-x64` (Windows Server 2025) | 0 | 3 of 3 | 14 of 14 | With both libraries |
| `osx-arm64` (macOS 26) | 0 | 3 of 3 | 14 of 14 | With both libraries |

Each planted publish gave 12 distinct warnings. The clean ones gave none to classify, so these builds show no check 1 blocker for either library.

**What that run doesn't show.** The loops didn't connect to a hub, and macOS on Intel wasn't run.

**A long read with Microsoft.Azure.Amqp.** Against the fake peer, with the receiver granting 300 credits at a time,
disposing of each message alone let the session's window of 5,000 transfers run out. The peer then stopped sending, without
an error until the idle time-out. With `link.DisposeDelivery(message, true, AmqpConstants.AcceptedOutcome)` for each message
the window stayed open, and all 10,000 events arrived. Against Event Hubs, the receiver
[also stopped after 5,000 events](memory-credit-takeover-run.md#more-than-5000-events-on-one-link). The published
loop lacks the call. On `linux-x64`, adding it gave the same result for check 1: no trim or AOT warning, and the same
`DisposeDelivery` methods compiled.

### Checks 2 and 3: not in this deployment

The recorders for checks 2 (allocation and pooling) and 3 (flow control and takeover) are not
built in this deployment, and their draft rules have been withdrawn. They will be written again
with the recorders, before those checks run. Until both checks are measured, decision 0018's
blockers 2 and 3 stay open, and the decision cannot be accepted. (That was the state then: see the
note at the top.)

### Check 4: CBS renewal (blocker 4)

**Runs.** Each library is measured separately with each sign-in kind, SAS and Microsoft Entra
ID. Each pair of library and kind has a renewal run and a control run, and a verdict on one
kind says nothing about the other. Throughout both runs, `spike-amqp send --mode trickle
--every 30s` sends one event every 30 seconds to the partition, and its log is kept with the
pair.

| | SAS | Entra ID |
| --- | --- | --- |
| Renewal run | `--sas-lifetime 10m --renew-every 5m --duration 75m` | `--renew-every 5m --duration 200m` |
| Control run | `--no-renew --sas-lifetime 10m --expiry-grace 10m --duration 30m` | `--no-renew --expiry-grace 10m --duration 105m` |

An Entra token lives 60 to 90 minutes. Its control must therefore last at least the first
token's remaining life plus the grace, so 105 minutes covers a token with up to 95 minutes
left. Coverage is checked from the log, not assumed: if no receiver-link ending was recorded, the
tool makes the control inconclusive unless `window-end` comes after `E(r0)` plus the grace.

**The pair.** A renewal run and a control form a pair only when their `start` records agree on
all of these:

- `library`, `auth` and `hub`;
- `settings.partition`, `settings.group` and `settings.epoch`;
- `settings.deployment`, a digest of the namespace;
- `settings.signIn`, a digest of the sign-in identity;
- for SAS, `settings.sasLifetimeSeconds`.

In addition, `settings.renew.renewing` must be true in one and false in the other. A run with no
such partner gives no verdict.

**Order and the interval.** Rules read the run's settings from its `start` record and its result
from its `run` record. Of the evidence records, they read `window-start` and `window-end`, and
those whose `receiver` field is `receiver`.

- **Order.** Evidence records are ordered by `mono`. Those with the same `mono` keep the order of their
  lines.
- **Comparing with an expiry.** A comparison with a token expiry `E` uses `utc`. When `U(x)` lies
  within 1 second of `E`, the comparison is undecided, and so is the rule that needs it.
- **The interval** runs from the run's one `link-open` to its `window-end`, both included. A run
  with more than one `link-open`, or with none, is inconclusive.
- **The token chain** is the run's accepted `cbs-reply` records in order: `r0`, the first token,
  which must come before the `link-open`, then `r1` to `rn`, the renewals.
- **The final sample** is the `connection-state` record marked `final`, which comes after
  `window-end`.
- **Endings.** An ending is a `link-close` or `connection-close` inside the interval. A
  `link-close` marked `afterObservation` was recorded after the observation had ended, and is
  never an ending.

**Renewal shown.** A renewal run shows renewal when all seven rules hold:

1. Every `cbs-reply` in the run has `status` accepted, and the run has no `credential` record.
2. Each renewal is accepted before the token it replaces expires: `U(ri)` is earlier than
   `E(ri−1)`, for every `i` from 1 to `n`.
3. Each renewal extends authorisation: `E(ri)` is later than `E(ri−1)`, so no two tokens in the
   chain share an expiry.
4. The chain covers the whole interval: `E(rn)` is later than `U(window-end)`.
5. The chain was put to the test: at least two of `E(r0)` to `E(rn−1)` fall inside the interval.
6. The link was not lost: the interval holds no ending, and the final sample shows
   `connectionOpen` true and `linkEnded` false.
7. Delivery continued: between each pair of consecutive chain expiries that fall inside the
   interval, and between the last of them and `window-end`, there is at least one `delivery`.

**Dispositions.** Every pair has exactly one outcome. The first case that applies decides it,
and anything that matches no case is inconclusive.

The exclusions, cases 1 to 4, come before case 5, so a failed credential, a failed exchange, a
late renewal or a cached token can never meet it.

1. **Inconclusive** when any of these holds:
   - either log does not end in exactly one `run` record whose `result` is `evidence recorded`,
     with nothing after it;
   - the runs do not form a pair;
   - the control does not show expiry enforced (below);
   - an order or expiry comparison that a case below needs is undecided.
2. **Inconclusive** when the renewal run holds a `credential` record. The credential failed;
   no token was put, so nothing is shown about the library.
3. **Inconclusive** when a `cbs-reply` has status `refused`, `timeout`, `transport` or
   `unknown`. This holds however often it recurs, and whether or not a repeat run fails the same
   way: a failed exchange does not show that renewal needs the link closed. The runs are kept for
   investigation.
4. **Inconclusive** when rule 2 or 3 fails: a renewal was accepted late, or did not extend
   authorisation. The schedule or the credential is at fault, which says nothing about the
   library. A credential that returns a cached token with the same expiry fails rule 3 in this
   way.
5. **Renewal may need the link closed: inconclusive in this run, and brought to the project
   owner** (below). The renewal run's first ending meets all of these:
   - it has `condition` `amqp:unauthorized-access`;
   - it is the run's own receiver link or its connection ending (`receiver` is `receiver`): the
     connection that carries both the CBS exchange and the receiver link;
   - it falls within the recorded exchange of one renewal `ri` (`i` of 1 or more): after that
     renewal's `cbs-request` record, and no later than its `cbs-reply`, which case 3 has left
     accepted. That says when the ending came, not what caused it.
6. **Inconclusive** when the first ending has `condition` `amqp:unauthorized-access` and case 5
   does not hold, such as an ending after an accepted renewal but outside its exchange. Nothing
   in the log ties such an ending to a renewal: the service may have withdrawn authorisation for
   another reason. The runs are kept for investigation.
7. **Inconclusive** when rule 4 or 5 fails. These come after case 5 because an ending
   also ends the window, and so shortens the interval they read.
8. **Inconclusive** when rule 6 fails in any other way: another condition, no condition, or a
   final sample that is not open.
9. **Inconclusive** when rule 7 fails, because a quiet producer looks the same as a stalled link.
10. **Renewal shown** when all seven rules hold.

**Case 5 in this run.** A pair that meets case 5 is recorded as inconclusive and brought to the
project owner, never as a blocker. The receiver stamps a renewal's `cbs-request` and writes that
record before it hands the token to the library (`CbsExchange.PutAsync` in `Receiving.cs`), and
it does not check, after that stamp, whether the receiver link has already ended. An ending in
that gap falls inside the recorded exchange although the renewal had not yet gone out, and the
log cannot tell it from an ending the renewal caused. Until the recorder can rule that out, the
case is evidence to investigate, not a finding.

Blocker 4 is cleared for a library only when renewal is shown with both SAS and Entra ID. In this
run no outcome finds the blocker; any outcome other than renewal shown with both kinds leaves
blocker 4 open.

**The control** shows expiry enforced when its first ending meets all three conditions:

- It has `condition` `amqp:unauthorized-access`.
- Its `U` lies from 1 second before `E(r0)` to `settings.renew.expiryGraceSeconds` after it.
- It comes before `window-end`.

The control is inconclusive in every other case, and is then repeated. That includes:

- an ending with another condition, or with none;
- an ending more than a second before `E(r0)`;
- an ending after the grace but before `window-end`;
- no ending at all, so that enforcement was not observed in that run.

**Limits.** The log does not show that the connection and links stayed the same, so the rules
do not claim it. The log records the receiver link's opening and ending and the connection's
ending. It does not record connection or link identities, the connection's opening, or the
lifecycle of the links used for CBS. Rule 6 therefore claims only that no ending of the receiver link or its
connection was observed. The tool opens one connection, the CBS link or
links (AMQP Lite uses one each way) and one receiver link, and never reopens them. A library that silently replaced one of them would not be seen. The
producer's sends are not in the log either: a gap in deliveries cannot be told from a gap in
traffic. With the Azure CLI's account, `settings.signIn` cannot tell one account from another,
so the operator must run a pair under the same account. Case 5 narrows, but cannot remove, the
chance that something else withdrew authorisation during the exchange, such as a change to the
policy or to a role assignment; the log cannot show that, so the operator changes neither while
a pair runs. A renewal's `cbs-request` is stamped once the credential has given its token, so
the wait for the token, recorded as `credential-wait`, is never inside the exchange that case 5
reads.

### Raw-section mode (decision 0019, and 0018's raw bytes)

Each library is run with `--count` and, when probes are sent, `--sent`. A run gives two
separate findings: whether the library gives the bytes, and what decoding them shows.

**Byte access** (0018's raw bytes):

- **Direct negative evidence.** A `raw-message` with `missingRaw` true is a message whose bytes
  the library did not give; `rawError`, when set, names what failed. One such record answers
  "no" for that library, whatever the run line says.
- **Recorder faults.** A `raw-message` with `recorderFault` set is one whose bytes the tool
  failed to copy: a missing accessor, a refused layout check, or a failed copy. It says nothing
  about the library, so it is never "no", and it leaves the question undecided.
- **Accounting.** The run's `delivery` ordinals and its `raw-message.delivered` ordinals must
  match one to one:
  - the set is not empty, and holds at least `settings.raw.count` ordinals;
  - each ordinal appears once on each side;
  - there is no `delivery-lost` record;
  - `raw-result` shows `delivered`, `messages` and `written` equal.

  Any gap, duplicate or loss leaves the question undecided. The tool's run line is then
  `inconclusive` too.
- **"Yes"** needs all of these:
  - a run whose last line is `evidence recorded`;
  - the accounting above;
  - `missingRaw` false on every `raw-message`;
  - no `recorderFault`.

  Decoding does not enter: a message that the splitter refused (`error` set) still came with its
  bytes.
- AMQP Lite decodes each message before the tool can copy its bytes, so a message it cannot
  decode ends the link instead of arriving. A run that ends that way before `--count` is
  inconclusive, not negative evidence: an unrelated failure ends a link in the same way. This is
  a limit of the method for AMQP Lite.

**The GetPayload fault** (Microsoft.Azure.Amqp only). Each `raw-message` with `missingRaw` false
and no `recorderFault` is read through its `getPayload` record, unless that record has its own
`recorderFault`: the tool's copy of the payload failed, which says nothing about the library.
Each of these is direct evidence of the fault on the live service, whatever the run line says:

- `error` set: `GetPayload()` threw on that message.
- `sameAsWire` false: `GetPayload()` gave bytes other than those received.
- `dataSectionsPayload` less than `dataSectionsWire`, both numbers: a data section was dropped.
  A null count says nothing, since the splitter did not take those bytes whole.

The fault's absence needs a run whose last line is `evidence recorded`, with `error` null and
`sameAsWire` true on every message.

**Section fidelity** (decision 0019's live half) is read from `sameAsSent` in a run with
`--sent` whose last line is `evidence recorded`. A message that the splitter refused gives no
section evidence; `raw-result` counts those messages in `refused`.

**The sender.** The probes are sent by `spike-amqp send --mode probes`, which writes the sent
file and a manifest beside it. Every raw result names the sender's version that produced it: the
receiver's `start` record gives the sent file's SHA-256 (`settings.raw.sent.sha256`), and the
manifest with that same `sentSha256` gives the sender's commit (`senderCommit`). A run whose sent
file has no such manifest gives no section evidence. The commit is the one the sender was built
from; a sender built from uncommitted changes names its last commit, so the operator builds it
from a clean checkout.
