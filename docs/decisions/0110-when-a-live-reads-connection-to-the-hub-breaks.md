# 0110. When a live read's connection to the hub breaks

> *After a break, Spruit opens the hub again at the last event that it gave out. It tries for five minutes, unless the program sets another time, and waits between tries as it does for storage. Failures that only a person can mend end the read at once. Capture's files help out where nothing is lost. And a start at the newest event ends with an error if the hub doesn't say which event that is.*

- **Status:** Superseded in part by [0123](0123-limits-of-a-live-read.md), [0129](0129-exceptions-for-rare-moments-of-a-shared-token.md), [0132](0132-when-a-fault-stops-the-fetch-of-a-token.md), [0133](0133-more-rare-moments-of-a-token.md), [0138](0138-when-a-shared-connection-to-a-hub-closes.md), [0153](0153-which-token-counts-when-spruit-looks-once-more-before-a-try.md), [0161](0161-a-second-question-to-the-hub-at-a-start-at-a-number.md), [0166](0166-when-a-live-read-hears-nothing.md), [0174](0174-the-limit-for-the-hub-runs-until-the-place-is-proven.md), [0187](0187-before-a-switch-after-a-stall-calls-events-lost.md), [0189](0189-an-unreadable-event-can-be-the-place-of-a-read.md) and [0200](0200-which-error-ends-a-read-when-several-wait.md)
- **Date:** 2026-12-27
- **Deciders:** Peter Shrosbree
- **Adds to:** [0057](0057-where-a-live-read-goes-on-after-it-has-lost-its-place.md), [0067](0067-the-readers-set-times.md), [0086](0086-a-program-can-bring-its-own-retry-strategy.md) (point 10), [0094](0094-names-for-retries-and-the-waits-that-spruit-brings-along.md) and [0101](0101-how-spruit-connects.md)
- **Supersedes in part:** [0066](0066-a-checkpoint-can-hold-a-start.md) (what points 4 and 7 say about an ordinary read at the newest event)
- **Issue:** [#106](https://github.com/pcshrosbree/spruit/issues/106)

Spruit reads nothing from a hub yet, so "Spruit does" means the design.

## Context

**For storage, the records say how long Spruit tries, how it waits, and what an operator hears.** For the hub they say only that a read opens again and checks its place. They leave open how often, how long, and after which failures.

*For example,* a read has given out event 200. The connection breaks, and the hub refuses new ones for two minutes. Then it works again. The program should get 201 next, and should not have to know of the break.

**A hub that is away is not a quiet hub.** Waiting for the next event is no failure and has no limit.

## Decision

### Trying again

1. **After a break, Spruit opens a receiver at the last event that it gave out,** and checks that the hub returns it (invariant 4). If it does, the stream shows nothing of the break. If not, the rules for a lost place (0057) or for another event under the same number (0062) apply. If the hub refuses the place, as one does that hasn't reached that number, it holds neither this event nor a later one. The rules for a lost place then apply at once, and Spruit doesn't ask for that place again.
2. **Spruit tries for five minutes by default.** The setting is `HubTimeout` in .NET and `hub_timeout` in Rust. A program can set another time, or none. The time runs while the read needs the hub and has no open receiver. The strategy's waits and the fetch of a token are in it, before the first try too. When it is up, or if the retry strategy gives up before, the read ends with an error that says how long and how often Spruit tried.
3. **The connection is repaired when an event has come that the program has not had, or when the receiver has stayed open for 30 seconds.** Then the next break has the full time again. If the receiver breaks before that, the old time goes on from where it stood.
4. **One try to open gets 30 seconds,** from the look-up of the name to the open receiver. Spruit has a valid token before the try goes out. If the hub asks for another one in its middle, they stand still while Spruit waits for the program's credential.
5. **A connection that brings no byte for two minutes counts as broken.** Spruit asks the hub for signs of life, and a quiet hub sends them too.
6. **No new receiver uses an old connection,** that is, one that broke, one on which a link fell silent (0057), or one on which a try to open ran out of time. It can be dead without a word, and the next opening would hang on it too. Other receivers that are on it stay, and Spruit closes it when the last one has gone. A connection on which the hub refuses an opening isn't old because of that. But nothing brings back one that is old already.

### Which failures end the read at once

7. **These do:** another reader has taken over the partition; the hub refuses the right, or at an opening a token that Spruit has just fetched; the hub, the partition or the consumer group doesn't exist; or the hub's answer breaks the protocol or one of Spruit's limits.
8. **If another reader has taken over, a run with a coordinator first asks whether the partition is still its own** (0058, point 20). If it isn't, that partition ends and the run goes on. If it is, or if the coordinator doesn't answer, the read ends with the error, as it does without a coordinator.
9. **After every other failure, Spruit tries again.** The table under "Names" lists them. It doesn't ask again for a place that the hub has refused (point 1). No token, and a name that isn't found, are tried again only once each has worked for the live hub (0085, point 11).
10. **A failure in a check that Spruit makes by choice never ends the read.**

### The files help out

11. **This is for a read that may use both sources.** If there has been trouble with the hub for 30 seconds, no receiver is open, and the files hold the last event given out and a later one, Spruit goes on in the files. Trouble begins with a break, or with the first try at the start, and ends when the connection is repaired. If a receiver is open when the 30 seconds are over, Spruit waits: either the connection is repaired, or the receiver breaks, and then Spruit goes over at once. A mode change says so, with the reason `live-unavailable`. The change itself brings no gap item. All other rules for the files hold, such as those for a step from one file to the next. If the files come that far only later, Spruit goes over then.
12. **While it reads files, the time of point 2 doesn't run,** also while it waits at their end for the next one. So a long Capture window doesn't end the read. The ordinary rules say when Spruit goes back to the hub. The read needs the hub again only if no new file has come for the silence time of the files (0067). Then it has the full time again. With the hub away, nobody can tell a stalled Capture from a quiet partition, so both count.
13. **If the files don't hold the last event, Spruit goes on trying the hub** until the time is up. It doesn't go on in the files with a gap. That differs from a silent link (0057, point 7): there the hub had its chance to answer.

### The token

14. **Spruit renews the hub's token five minutes before it runs out.** An attempt gets 30 seconds to fetch the new one and hand it to the hub. After one that brought nothing, the next begins 30 seconds later. A token that runs out no later than the old one is none. Meanwhile Spruit reads on, also if the hub refuses the new token, and also after the old one has run out, for as long as the hub keeps the receiver open. If the hub ends it after that, it is a break, whatever reason the hub gives, unless another reader has taken over. The next opening then follows points 1 to 9.

### The retry strategy

15. **The hub's strategy, `liveRetry`, hears one request each time the read needs a receiver,** of the kind `RequestKind.OpenReceiver`. That can be at the start, after a break, after a silent link, on the way back from the files, or for a check by choice. It ends when the connection is repaired, the read ends, the check is given up, or the files take over. It begins without a failed try, so a break after a repair is none. The elapsed time and the time left stand still while a receiver is open.
16. **Each wait that the strategy has granted gets exactly one `Ended`** (0090, point 8):
    - `Answered`, if the connection is repaired, if the hub refuses the place, or if it gives an answer that ends the read or the partition, also while a receiver is open;
    - `Failed`, if the receiver didn't open for any other reason, or if it broke or fell silent before the repair. That is so too if the hub asks for a token in the middle of the try and none comes, and if a name or a token has never worked, although this ends the read;
    - `Abandoned`, if the outcome isn't known yet when the program cancels, the time is up, the check is given up or the files take over; if the strategy says "no"; and if the token runs out during the wait and no new one comes, since no try has gone out then (0090, point 5).

    If `Ended` throws, 0104, points 3 to 5, hold here too. After `Answered`, the read ends with that exception. Events that came before still come out, and the event with which the connection was repaired doesn't. It comes after a restart.
17. **By default, the strategy is `Backoff.Exponential` with 1 and 30 seconds,** as for storage.
18. **Spruit has a valid token before it asks the strategy about an opening** (0090, point 5). Otherwise a circuit breaker could let the opening through and hold back the token that it needs. A token that the hub asks for in the middle of a try belongs to that try, and the strategy isn't asked about it (0090, point 6).
    - **Renewing in time is one attempt and one pause for the whole hub.** Each attempt is a request of its own with one try, of the kind `GetToken`. If the strategy gives up, asks for a wait, or says "no", that attempt falls away, and the next is due 30 seconds later.
    - **An opening uses every token that hasn't run out.** If it needs a new one while an attempt is under way, it joins. From then on, the attempt isn't cut off after 30 seconds, and if it fails, that is its first failed try (0107, point 4). A pause doesn't hold such an opening back.
19. **Several reads can share a connection, and each makes its own tries.** The first whose strategy says yes begins to make the connection. Others that have their yes meanwhile join.
    - **Making a connection has 30 seconds of its own,** from its start, for name, TCP and encryption. If it fails, each read that waits for it has a failed try. It goes on as long as one of them needs it.
    - **The receiver is each read's own matter.** If one can't be opened, no other read's try has failed.
    - **A read whose strategy hasn't said yes isn't touched.** Its wait goes on, and when it may try, the connection may be there already.
    - **Each read keeps its own limit.** If one gives up, the others go on.

### Before the first event

20. **A start at the newest event needs the hub's answer which event that is.** If it doesn't come within the answer time (0067), by the ways of asking that Spruit has (0077), the read ends with an error that says so, and why. That holds for a run and for an ordinary read. A read of files only takes the end of the files, as before.
21. **If the connection breaks before the first event, Spruit goes on as a restart from the checkpoint of that moment would** (0066). So the place of the start doesn't move. If the hub has removed the event behind which or at which the read began, the rules for a lost place apply, with a gap item. If Spruit hadn't found such an event yet, as with a start at the earliest event before anything has come, it makes the start again, and there is no gap item.
22. **There is one exception, for a start at the newest event.** If the hub still names the same event as its newest, nothing has come since, and there is no gap item, also if the event itself has been removed.

### Names

| | .NET | Rust | Specification and logs |
| --- | --- | --- | --- |
| How long Spruit tries | `HubTimeout` | `hub_timeout` | |
| The kind of request | `RequestKind.OpenReceiver` | `RequestKind::OpenReceiver` | `open_receiver` |
| Failure: too many readers | `RetryFailure.TooManyReaders` | `RetryFailure::TooManyReaders` | `too_many_readers` |
| Failure: a condition that Spruit doesn't know | `RetryFailure.Unknown` | `RetryFailure::Unknown` | `unknown` |
| Reason of the mode change; each language names it like the others, once it has a type for them | | | `live-unavailable` |
| A partition has had trouble with the hub for 30 seconds (point 11), and no receiver is open. One warning, and one entry when the connection is repaired. Without the warning, there is no such entry | | | `hub.unavailable`, `hub.recovered` |
| A token couldn't be renewed; once, until it works | | | `hub.token_not_renewed` |

**What the strategy hears of a failure.** The hub speaks no HTTP here, so `HttpStatus` is always empty, and so is `RequestedWait`.

| `RetryFailure` | When |
| --- | --- |
| `NoConnection`, `HostNotFound`, `NoToken` | As for storage (0094, point 2) |
| `NoAnswer` | The 30 seconds of a try, or those of the shared connection that it waits for, are over, or a receiver fell silent (0057) before the connection was repaired |
| `BrokenOff` | A receiver that was open has ended before the repair, for none of the reasons below: without a reason or with a general one, because the token has run out, or because no byte came for two minutes |
| `Busy` | The hub says that it is busy |
| `ServerError` | The hub reports a fault of its own |
| `TooManyReaders` | The consumer group has as many readers of this partition as it may |
| `Unknown` | The hub gives a reason that Spruit doesn't know, or none at an opening |

## Consequences

- **A short break costs a program nothing but time.**
- **A connection that breaks again and again goes on for ever, if each receiver stays open for 30 seconds.** If each opens quickly enough, there is no warning, and only the entries for each try show it.
- **By default, a program that is one reader too many hears of it only after five minutes.** The log warns after 30 seconds. After a break, the hub may still count Spruit's own old receiver. We have not measured that.
- **A program that starts just after it was given its role can end with "refused".** In [one run](../../spikes/results/roles-and-token-run.md), that went on for about eight minutes, also after a success.
- **While the files help out, events come later,** by up to Capture's window and more. If the silence time of the files is shorter than that window, the read can end between two files. 0067 says already that it has to be longer.
- **A read can end although the files hold later events,** if they lack the last one.
- **Events can come after the token has run out.** In [our runs](../../spikes/results/roles-and-token-run.md), the hub ended such receivers about 5 or 10 minutes later.
- **One read's strategy can't hold back others on the same connection.** So a circuit breaker for one hub doesn't keep Spruit from connecting to a namespace that another hub's read uses too.
- **After a silent link there are two connections for a while,** if other reads still use the old one.
- **A circuit breaker hears nothing of a break that comes after a repair,** except that a new request begins.
- **On a quiet hub, `Answered` comes only 30 seconds after the receiver has opened.** A breaker that tests with one try holds the other reads back for that long, and their time runs.
- **Until Spruit can ask over AMQP too, a program that can't reach the hub over HTTPS can't start at the newest event.**
- **In a group, one partition's error ends the whole read,** as with storage.

**Not settled here:**

- **A connection that lives and brings no event,** on a hub without Capture ([#40](https://github.com/pcshrosbree/spruit/issues/40)).
- **How a proxy's failures count in a live read.** [0101](0101-how-spruit-connects.md) left that to this record. It comes with WebSockets, since AMQP over TCP uses no proxy.
- **Where a read opens next if the hub has refused its place and the files hold no later event,** and how it goes on in a hub whose numbers have begun anew. That belongs with a hub that has moved to its other region.
- **What follows if only the offset differs after a break,** as on a hub that has moved to its other region ([0098](0098-when-only-the-offset-differs.md)).
- **How often Spruit looks at the list of files while the hub is away** ([#28](https://github.com/pcshrosbree/spruit/issues/28)).

## Alternatives considered

- **One setting for storage and hub.** One value would have to be right for both.
- **Repaired as soon as the receiver is open.** A hub that accepts and drops would keep the read trying for ever.
- **Repaired only by an event.** On a quiet hub, short breaks would add up and end a healthy read.
- **End the read for a condition that Spruit doesn't know.** A harmless new one would end every read.
- **Go on in the files with a gap item.** A short outage would cost events that the hub still holds.
- **End the read when the token runs out.** An outage of the sign-in service would end every live read.
- **Begin at the newest event without the hub's answer.** Spruit would not know its place, and a break could pass over events unseen.
