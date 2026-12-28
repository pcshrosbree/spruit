# Fidelity run: the same events, live and from Capture

> *The run took place on 23 December 2026 from 00:24 to 02:14 UTC. 43 test events were sent once, read live with two .NET AMQP libraries, and looked for in Capture's files, to
> test the rules of proposed [decision 0019](../../docs/decisions/0019-event-fidelity-across-capture-and-the-hub.md). Everything sent was received, and everything that
> Capture should store was stored. By the rules fixed before the run, 35 events match and 2 settle an open rule. **Six are not closed:** four with a time around
> year 1, one with a far year in an annotation, and one whose check missed a time margin by 0.7 ms.*

The tools that made this run are not in the repository yet, and its raw records are not published, but for [six events](../../testdata/pairs/README.md), each as the message and in Capture's file. The events, the rules for what counts as a match and the script that applies them were
fixed before the first event was sent. "The present rules" below are those that decision 0019 proposed at that time.

## Results

**51 messages were sent: the 43 test events and 8 ordinary control events.** The hub accepted all of them.

| | Expected | Seen |
| --- | --- | --- |
| Received live, with Microsoft.Azure.Amqp 2.7.5 | 51 | 51 |
| Received live, with AMQPNetLite.Core 2.5.5 | 51 | 51 |
| Stored by Capture | 48 | 48, each once |

Three test events went to a hub without Capture, so 48 could be stored. For every test event, the two libraries received the same bytes. Two separately written decoders read the same from all
440 Capture files.

### Verdicts

| Verdict | Meaning | Events |
| --- | --- | --- |
| Match | The result was as predicted. For 31 events, both origins give the same result by decision 0019's rules; 38 and 39 were checked live only, and 42 and 43 are for the event model | 35 |
| Settles a rule | The run showed which rule to use, as agreed in advance | 2 |
| Changed on the way | The event did not arrive as it was sent, so it did not test what it was meant to | 2 |
| Open | The rules give no verdict | 3 |
| Different | The two origins give different results by the present rules | 1 |

### Event by event

"Property" is an application property, and "annotation" a message annotation. The common view is what a reader would hand to an application, whichever origin the event came from. "Dropped" means that a value is left out of it, and that a flag on the event says so.

| No. | What was sent | Verdict | What was seen |
| --- | --- | --- | --- |
| 1 | `ubyte`, `int` at both ends, binary and a symbol as properties; `int` and binary as annotations; a list and two maps as properties | Match | The list and the maps are dropped from both origins |
| 2 | All 13 fields of the properties section | Match | Same from both |
| 3 | A timestamp with milliseconds, as property and annotation | Match | Same from both |
| 4, 5 | A described type, as property and as annotation | Match | Dropped from both. Capture stores its error text |
| 6 | A timestamp 1 ms before year 1, as a property | **Different** | [See below](#times-around-year-1) |
| 7 | The same, as an annotation | **Changed** | [See below](#times-around-year-1) |
| 8, 9 | The first millisecond of year 1, as property and as annotation | **Open** | [See below](#times-around-year-1) |
| 10, 11 | A creation time and an expiry time after year 9999: 1 January of the year 10000 | Match | Unset from both. Capture stores `9999-12-31T23:59:59.9999999` |
| 12 to 17 | An annotation named like a field, with a value that fits | Match | Fills the field from both |
| 18 to 23 | The same names, with a value that does not fit | Match | The value is dropped and the field is unset, from both |
| 24 to 29 | The same names, and the real field with another value | Match | The real field wins. Capture stores the name once, with the field's value |
| 30, 31 | A message id and a correlation id given as the bytes `ab cd ef` | **Settles a rule** | Capture stores `ABCDEF`. To match it, the live side would write capitals |
| 32 | A timestamp far after year 9999, as a property: 1 January of the year 100000 | Match | Dropped from both |
| 33 | The same, as an annotation | **Changed** | [See below](#a-far-year-in-an-annotation) |
| 34 to 37 | A NaN with a payload, `float` and `double`, as property and as annotation | Match | The payload is kept all the way |
| 38, 39 | A `decimal32` and a `decimal64` as an AMQP value body, on the hub without Capture | Match | The body was received exactly as sent |
| 40 | The character U+1F600 as an AMQP value body, on the hub without Capture | **Open** | The body was received exactly as sent. [See below](#event-40) |
| 41 | An ordinary string as an AMQP value body | Match | The same encoded section from both |
| 42 | A message with no body section | Match | Stored with a `null` body |
| 43 | A message with two data sections, `ab` and `cd` | Match | Stored joined, as `abcd` |

Six names stand for the kinds of field in 12 to 29: `message-id`, `user-id`, `subject`, `content-type`, `creation-time` and `group-sequence`. Events 42 and 43 are for the event model
([#16](https://github.com/pcshrosbree/spruit/issues/16)), not for decision 0019. Neither stopped Capture.

Event 1 was written with the encoder of Microsoft.Azure.Amqp, a second client: earlier probes of a symbol and a map had used another. All other events were written with the test tool's own encoder.

### Times around year 1

| No. | Place | Sent | Received | Stored |
| --- | --- | --- | --- | --- |
| 6 | Property | 1 ms before year 1 | As sent | `0001-01-01T00:00:00.0000000`, without `Z` |
| 7 | Annotation | 1 ms before year 1 | **The first millisecond of year 1** | `0001-01-01T00:00:00.0000000`, without `Z` |
| 8 | Property | The first millisecond of year 1 | As sent | `0001-01-01T00:00:00.0000000Z` |
| 9 | Annotation | The first millisecond of year 1 | As sent | `0001-01-01T00:00:00.0000000Z` |

- **Capture's stored text tells the two times apart:** of these four, only the time before year 1 is stored without the `Z`.
- **Live, an annotation doesn't.** In both libraries, the time in event 7 arrived with the same bytes as the first time in event 9. The records don't show where on the way it was changed.
- **The text without `Z` was named before the run,** as one of two stored forms that would settle a rule for these four events.
- **Why there is no verdict for 8 and 9:** the rule for these four was to be judged on all of them together, and 7 did not arrive as sent. Without a new rule, 8 and 9 each match.

Events 8 and 9 also carried a second time, one millisecond later, which Capture stored as an ordinary time.

### A far year in an annotation

Event 33's timestamp, 1 January of the year 100000, arrived as 1 January of the year 10000. Capture stored `9999-12-31T23:59:59.9999999`. The same value as a property (32) arrived as sent. By the present rules both origins drop the
annotation, so they still agree. But it did not test the value that was planned.

### Event 40

Events 38 to 40 hold values known to stop Capture, so the sender asked Azure again, before each, whether Capture was off on that hub. When the message then left is not in the records. To count such a reading as an event's own, the rules asked that
it began at least 50 ms after the event's turn did. **For event 40 that was 49.3 ms, so by the rules it is open.** The rule was not changed afterwards.

What the records say besides:

- Azure said that Capture is off on that hub directly before and after the send, and in each of the three readings during it.
- Both libraries received the body with exactly the bytes sent.
- **Found after the records were opened:** by the hub's own time stamps, the hub took in each of the three events after its reading had been answered, event 40 by at least 22.9 ms. The difference between the two
  clocks was bounded by the other 42 events of the same send. The hub that received these three got no other event then, so this assumes that its clock agreed with those of the other two hubs, and that the difference stayed within those bounds during the send.

### The token test

This was a separate test in the same deployment, for [decision 0018](../../docs/decisions/0018-dotnet-amqp-transport-microsoft-azure-amqp.md). [Spike D](spike-d.md#token-renewal-no-verdict) had seen the hub end links some time after a token ran out, and its logs
did not show why. This time the tool also recorded which words of a fixed list appear in the text that the hub sends when it ends a link. Each library opened a link with a 10-minute SAS token and did not renew it. An event was sent every 30 seconds.

| Library | Expiry to link ending | Link opening to link ending | Last delivery to link ending | Condition |
| --- | --- | --- | --- | --- |
| Microsoft.Azure.Amqp | 299.97 s | 899.2 s | 0.40 s | `amqp:link:detach-forced` |
| AMQPNetLite.Core | 299.97 s | 899.5 s | 0.22 s | `amqp:link:detach-forced` |

- **Events kept coming for about five minutes after the token's expiry,** until the link ended. The connection was still open then.
- **Four words of the list were found in the hub's text:** "token", "renew", "unauthorized" and "claim", the same with both libraries. None of the list's four words for expiry ("expired", "expires", "expiry", "expiration") was found.
- **The tool classed the reason as ambiguous,** so by the rule fixed before the run it would not count as an ending caused by expiry. The four words suggest a cause to do with the token. The tool doesn't keep the text itself, because such a text can repeat a token, so the records don't establish why the links ended.

**This settles nothing for decision 0018.** It shows that the hub sent a text when each link ended, and which listed words the tool found in it. There was one run for each library, and none with Entra ID.

## What was run

- **The hubs.** One Standard namespace with one throughput unit and three hubs: one without Capture, and two with Capture every 60 seconds, empty files included.
- **Two rounds.** Events 1 to 41 were sent at 00:52 UTC, with four controls. Both libraries read all 45, and the 42 that Capture stored were fetched and decoded. Only then, at 00:57:57 UTC, did the second round begin: events 42 and 43, with four more controls.
- **Each new kind of value had a partition of its own.** Events 1 to 4 and 41, which hold only kinds that Capture had stored before, shared one. Events 38 to 40 shared one on the hub without Capture. On each hub with Capture, one partition had only controls and one had nothing, to
  tell a stopped Capture from a slow one.
- **No event was sent twice,** and none was refused.
- **Two readers, each alone, checked by hand** whether Capture was off for events 38 to 40, and whether 42 and 43 came after all the others. They agreed on every point; for event 40, see above.
- **Capture was turned off at 01:03 UTC,** after the second round had been fetched. The last listing, at 02:12 UTC, just before the request to delete the deployment, showed no new file. The last copy holds all 440 files that any listing during the run showed.
- **The run stopped once, before anything was sent.** The program that lists Capture's files ran in a container without the Azure storage library. One line was changed, to name an image that has
  it, and the run went on 15 minutes later.
- **The machine.** A Linux x86-64 workstation, not in Azure.

## What this does not show

- Other values of the types tried. Each test event was sent once.
- Other AMQP value bodies than an ordinary string, and sequence bodies, from both origins.
- The three values of 38 to 40 from Capture: they went only to the hub without it.
- Clients in other languages, and other tiers of Event Hubs. The [Premium run](premium-run.md)
  has since repeated most of the test events on Premium. What was received and stored matched; the
  verdicts above were not judged again.
