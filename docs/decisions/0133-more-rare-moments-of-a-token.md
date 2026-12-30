# 0133. More rare moments of a token

> *Several reads can share one fetch of a sign-in token, and the program's retry strategy hears of it. This record says who waits for the strategy, how often Spruit fetches while the strategy holds a request back, and what follows if a token is refused that had already run out.*

- **Status:** Superseded in part by [0144](0144-the-token-that-spruit-holds-counts-as-a-request-goes-on.md), [0146](0146-which-token-a-request-to-storage-goes-out-with.md), [0148](0148-when-memory-runs-out-while-a-hubs-token-is-fetched.md), [0153](0153-which-token-counts-when-spruit-looks-once-more-before-a-try.md) and [0157](0157-a-lack-of-memory-while-spruit-ends-a-request-to-storage.md)
- **Date:** 2026-12-29
- **Deciders:** Peter Shrosbree
- **Adds to, and makes clearer:**
  - [0107](0107-when-spruit-fetches-a-new-token-for-storage.md) (points 1 and 4): no new fetch after a "no" merely because the token had run out when it came, which time counts for a token, from when the pause counts, and which requests share a fetch;
  - [0124](0124-when-storage-refuses-a-token-or-a-token-has-run-out.md) (point 4) and [0126](0126-rare-moments-of-a-token-for-storage.md) (point 1): the one second chance of a token that has run out;
  - 0126 (points 7 and 10): a limit goes before a mistake of Spruit's own, and who waits while `Ended` runs;
  - [0104](0104-rare-moments-of-a-storage-request.md) (point 6) and [0130](0130-more-exact-rules-for-reading-files-from-storage.md) (points 13 and 15): what counts first beside a mistake, and beside a lack of memory;
  - [0132](0132-when-a-fault-stops-the-fetch-of-a-token.md) (points 1 and 6): when a mistake settles how a fetch ends;
  - 0110 (points 14 and 18): from when the pause between two renewals counts, and the 30 seconds for handing over a token if an opening has joined the fetch (point 5);
  - 0110 (point 16): a try at the hub goes on with a good token that Spruit holds if none comes in the middle of it (point 4);
  - [0094](0094-names-for-retries-and-the-waits-that-spruit-brings-along.md) (point 2): a refused token that had run out is "no token" for the strategy (point 8)
- **Supersedes in part:**
  - 0107 (point 3), in .NET: "the old token is used at once" becomes "as soon as `Ended` has returned", if an `Ended` is due (point 1);
  - 0107 (point 4): those that wait get "no token" only if Spruit holds no good one at the end of the fetch, such as after the clock was set back (point 4). The same goes for a sentence of 0124, point 4: "If it brings no token, the request that needed it fails with "no token"";
  - 0107 (point 5) and 0126 (its consequences), for storage: a new token that ends no later than a good old one doesn't take its place (point 9). In Rust, the pause after a token that had run out counts from when it came, and not from when Spruit would have stored it (point 5);
  - 0126 (point 7): a request whose limit is over doesn't end by that if the fetch has failed for good, Spruit holds no good token, and it sees that before it acts on the limit (point 3);
  - 0126 (points 7 and 11), for storage: a pause follows after each token that comes, and not only after one with less than five minutes left or one that has run out, so in Rust, the "one more fetch", if it is an early one, begins 30 seconds or more after the dropped token came (point 5);
  - [0090](0090-corrections-to-how-spruit-waits-and-tries-again.md) (point 5), after a "no": a request whose token has run out takes over a newer one that another request has fetched, also if that had run out when it came (point 7);
  - [0087](0087-when-a-file-read-is-refused-and-how-long-a-success-counts.md) (point 6): a hub has had a token from when Spruit receives one, not only from when a read has it (point 6);
  - if a token is refused that had run out by the machine's clock when the try went out (point 8):
    - 0124 (points 1 and 4), that in Rust a request ends after any 401, and what follows if storage refuses such a token;
    - [0085](0085-how-long-spruit-waits-for-storage.md) (point 9), that a 401 of storage fails at once;
    - [0110](0110-when-a-live-reads-connection-to-the-hub-breaks.md) (point 7), that the read ends if the hub refuses a token that Spruit has just fetched;
    - [0072](0072-the-storage-library.md) (point 3), [0086](0086-a-program-can-bring-its-own-retry-strategy.md) (point 6), [0093](0093-more-exact-rules-for-waiting-and-trying-again.md) (point 16) and [0120](0120-how-spruit-reads-storages-answers.md) (point 11), that the strategy is told of a wait which storage names;
    - 0090 (point 7) and 0110 (point 16), that the strategy hears `Answered`
- **Issue:** [#106](https://github.com/pcshrosbree/spruit/issues/106) (whether Spruit looks for a token again after a "no" of the strategy)

*To fail* means an exception in .NET and a panic in Rust. A *good* token is one that has not run out and that Spruit still holds for use. *A "no"* is the answer `false` of the strategy's `MaySend`. An *opening* is an attempt to open a receiver at the hub. No program can read from storage or from a hub with Spruit yet.

## Context

**Several requests can wait for one fetch of a sign-in token.** A program can bring a retry strategy of its own. Spruit asks it before each try, and tells it with `Ended` how the try went.

**Building this showed moments that the older records leave open, or in which they can be read in two ways.** Two examples:

- An early fetch brings no new token, and the old one is good for four more minutes. Everybody can go on with it. But the strategy's `Ended` writes to a log server that hangs. Do the requests wait for it?
- The machine's clock is ten minutes fast, so each new token looks as if it had run out. A circuit breaker says "no" for some minutes, and Spruit asks it anew every 100 milliseconds. Does it fetch a token each time before that?

## Decision

### Who waits while the strategy hears how the fetch went

1. **If it is settled that a shared fetch brings no token, and what each request that waits does next** (0132, point 1), **the languages differ:**
   - *In Rust,* the requests go on at once, while `ended` still runs. That needs a free thread in the program's runtime.
   - *In .NET,* they go on as soon as `Ended` has returned. Until then, neither their time limit nor a cancellation frees them (0126, point 10). A request that has left before Spruit calls `Ended`, since it was cancelled or its time was up, doesn't wait for it (0130, point 15).

   So in .NET, 0107, point 3, means: if the strategy holds an early fetch back, and a wait was granted, the old token is used as soon as `Ended` has returned. If no wait was granted, no `Ended` is due, and it is used at once.

   *If the end isn't settled,* nothing changes for those who have joined the fetch: all wait for `Ended` in both languages, within the rules of 0126, point 10. *The same holds for the hub's token,* for an opening that waits for the fetch. In Rust, that comes with its sign-in to the hub.

   *For storage, a request that comes only once a new token has come, while `Ended` still runs,* doesn't join that fetch if Spruit holds a good token. It uses that at once, in both languages, however long `Ended` takes. So "all requests of the hub that need one share that fetch" (0107, point 1) isn't about such a request. At the hub, nothing changes: an opening uses every token that hasn't run out (0110, point 18).

### A mistake of Spruit's own, or a lack of memory, beside something else

2. **If a mistake of Spruit's own stops the fetch before Spruit calls `Ended`, the end is settled, also if a token had come.** That token is lost. Those who wait go on as 0132, points 4 and 6, say, and a failure of that `Ended` changes nothing for them. In .NET, a lack of memory in `Ended` still goes first (0132, point 1). If the mistake comes only while `Ended` runs, a token that had come wasn't settled, and the failure counts.

   *This makes 0132, point 1, more exact.* It lists "a token has come" under "Not settled", and doesn't speak of a mistake in between.
3. **If a request's time is up and a mistake has stopped the fetch, the request ends with "time is up",** also if the old token is good (0126, point 7). It doesn't end with the error that Spruit is at fault. That is so also if the mistake came first, and the time is up while `Ended` runs. A cancellation goes before both (0093, point 9). If nobody else hears of the mistake, Spruit's telemetry shows it (0132, point 9).
   - *If Spruit holds no good token, a failed try after which no other one is allowed goes before the mistake too:* those who wait hear how the try failed. If it holds a good one, that is used, as point 4 says.
   - *If Spruit holds no good token, and a request's time is up beside such a failed try,* it hears how the try failed too, if Spruit sees that before it acts on the limit. 0104, point 6, says so of a request's own try. It holds for a shared token as well. A cancellation still goes first.
   - *If memory runs out first,* and a call of the strategy that is still running then fails in another way, the lack of memory counts. If the strategy fails first, that counts (0130, points 13 and 15).

### The clock and the pause

4. **Whether a token has run out is asked of the clock as it is at that moment.** If the machine's clock is set back during a fetch, an old token can be good again.
   - *At every end of a fetch that brings no token, a good token that Spruit holds is used,* for storage and at the hub: also if no other try is allowed, or if the strategy gives up. A cancellation, a limit that is over and a lack of memory go first. So does an exception or a panic of the strategy, but not one of `Ended` that changes nothing by 0132, point 1. For storage, all this is about a fetch before a try, and not about a token that storage demands in the middle of one.
   - *At the hub, that holds in the middle of a try too.* If the hub refuses the token that it was handed, and the credential then brings none, the try goes on with a good one that Spruit holds. The refused one counts as refused before Spruit looks, also if it was the opening's own, so it can't be that one. That happens once in a try. If the hub refuses that token too, Spruit drops it, and the try has failed with "no token", as if it had held none.
   - *A fetch that was needed stays one.* An early fetch becomes an ordinary one if the old token runs out (0107, point 4), and doesn't turn back. So its tries and its time don't change.
5. **After each attempt to fetch a token for storage that went out, the next early one begins 30 seconds later at the earliest, whatever the attempt brought and whatever became of that. This pause counts from the end of the attempt, and if a token came, from when it came,** and not from when the strategy's `Ended` returns. It begins with that moment, also while `Ended` still runs.
   - *The pause holds back early fetches alone.* A request without a good token, or with one that storage has refused, never waits for it. So it hardly shows: if a token comes with about five minutes left, if the machine's clock is set, or if `Ended` fails on a new token.
   - *Three exceptions,* each for its own attempt. A pause that has begun already stays.
     - The attempt was given up because nobody waited for it any more, since everybody had left or all limits were over, also if Spruit sees that only later (0107, point 4; 0126, point 7): no pause.
     - Memory ran out before the attempt had ended: no pause. In Rust, an error of the credential that reports a lack of memory counts as a failed attempt (0130, point 14), so there the pause follows.
     - A mistake of Spruit's own or, in Rust, the end of the runtime stopped the fetch: the pause follows also if no attempt had gone out, from when Spruit notices it (0132, points 3 and 4).
   - *All this is about a fetch before a try.* A token that storage demands in the middle of one belongs to that try alone (0107), and begins no pause.
   - In Rust, the end of an attempt can be later than the end of its 30 seconds, if the credential blocks its thread and the runtime has no other one free.
   - *At the hub, the pause counts in the same way:* from the end of the attempt, and if a token came, from when it came, also if `Ended` then fails. Handing the new token over belongs to the attempt (0110, point 14), so if no connection takes it, the pause counts from the end of that. It ends when a connection has taken the token, when none is left that could, or when the attempt's 30 seconds are over. If an opening has joined the fetch, that isn't cut off after them (0110, point 18), and they count from when the token comes, for handing it over.
   - *When the pause follows at the hub* stays as 0110, points 14 and 18, and 0132, points 4, 5 and 7, say. Four things need saying:
     - An attempt of the background that is given up, since the last receiver has gone or since an opening that had joined has left again, has brought nothing. So the pause follows, from then.
     - If the background's new token has less than five minutes left when it comes, and a connection takes it, the pause follows too.
     - If an opening fetches a token for itself that was still good when it came but had less than five minutes left, the pause follows, from when it came. That holds before a try and in the middle of one, whatever the hub then says.
     - After a lack of memory, no pause begins, but one that has begun stays.

### A hub's first token

6. **A hub has had a token from the moment when Spruit receives one from the credential, if a request still waits for it then.** From then on, Spruit may try again after a later failure to get one (0085, point 11). It counts also if no request gets that token: because `Ended` fails, because all requests are cancelled while `Ended` runs, or because a mistake of Spruit's own stops the fetch then. It doesn't count if Spruit has already acted on the cancellation of the last request when the token comes. A token that had run out when it came counts too. This holds for storage's token and for the live hub's, each by itself.

### A "no" of the strategy, and a token that had run out

7. **After a "no", Spruit doesn't fetch anew only because its token had run out when it came.** The second chance of 0124, point 4, is one for each time that a request waits for a token before a try, however long the strategy then holds that try back. The look after a granted wait has one of its own, as before (0090, point 5), as long as the strategy hasn't said "no" to the try.
   - *For storage,* a newer token that another request has fetched is taken over, also if that one had run out when it came. Then it is no reason for a new fetch. *At the hub,* a newer one is taken over only if it is good.
   - Spruit does fetch if a token was good and has run out since, or was refused. *For storage,* the token that Spruit holds decides whether it fetches. What became of the one that the request itself had doesn't count for that. Spruit also renews a good one early, as before. *At the hub,* an opening uses every token that hasn't run out, and only the background renews early (0110, point 18). There the opening's own token decides whether it fetches, since a token that had run out when it came is kept only by the openings that waited for its fetch, unless the hub has taken it.
   - Whether a token had run out when it came, or was refused, counts for each time that one comes, since a credential can give the very same one again.
   - *For storage,* if the request waits for an early fetch, since another request has brought a good token, and that token goes bad meanwhile, 0107, point 4, holds: if the fetch brings nothing, and Spruit holds no good token then either (point 4), the request gets "no token". It doesn't go out with one that had run out.
8. **If the service refuses such a token with the status 401, the try has failed with "no token", and Spruit prepares another one.** *Such a token* had run out by the machine's clock when the try went out with it. Spruit drops that token and no other. If it holds a good one by then, the next try goes out with that. Otherwise it fetches by the ordinary rules. The strategy hears `Failed`. If Spruit asks it about the next try, it hears `NoToken` as the last failure. A wait that storage names with that 401 doesn't count, since the refusal is about the token. Spruit may try again after it, since the hub has had a token by then (point 6).
   - *That happens once* for each request that the strategy hears of, with all its tries. At the hub, that is one request of 0110, point 15: all openings until the connection is repaired, the check is given up or the files take over. If a later try ends with a 401 too, the request ends with the refusal, as before, unless a cancellation, the end of its limit or a failure of the strategy decides it (0126, point 5). If it ends in another way, that counts as always.
   - *If no other try goes out,* the request ends as after every other failed try that allows another one: with the end of the limit, also for a wait that would be too long; with "gave up", if the strategy gives up on the request; or with "no token", if the fetch brings none and Spruit holds no good one, also if the strategy refuses the fetch or gives up on it. The ordinary rules for a cancellation, a failure of the strategy, a lack of memory and a mistake of Spruit's own still hold. The error names the refusal as the last answer. For storage, that is the status 401, and storage's error code if Spruit knows it. The hub speaks no HTTP, so there the error says in words that the hub refused the token.
     - *At the hub,* such an end is one of a failed opening. It doesn't end the read in a check that Spruit makes by choice (0110, point 10), or if the files take over first (0110, point 11).
     - *In a search in the files,* it is a failed request like every other one (0130, point 8; 0093, point 14).
   - *What counts is Spruit's look right before the try goes out.* It changes nothing for a token that was good then, or for a 403.
   - *A part that is only fetched ahead stays out.* Its request ends as before, and Spruit asks for the part afresh once the read needs it (0085, point 5).
   - *In .NET, the second request that the storage library can send inside a try comes first.* This point holds only if the try still ends with a 401. *At the hub,* point 4 comes first in the same way: if the try goes on with another good token, it hasn't failed. The 401 there is the hub's answer to the token that Spruit hands over. A token fetched in the middle of a try counts too. There, Spruit's look right before it hands the token over counts. A token that only the renewal hands over isn't meant: 0110, point 14, stays as it is.
   - *The log says* that a token was refused which had run out by the machine's clock, and why the next try didn't go out, if it didn't. It never has the token, anything read from it, or the text of the service's answer or of an exception.

### A new token that ends sooner

9. **If a new token for storage would end no later than the one that Spruit holds, and the old one is still good, the old one stays.** What counts is the moment when Spruit decides whether to store the new one, right after the strategy's `Ended`. All requests go on with the old one, also those that begin later.
    - The strategy hears `Answered`, since the credential has given a token. The pause of point 5 follows.
    - If the credential gives the very same token again, nothing changes.
    - For the hub's token, 0110, point 14, says already that the old one stays, and the pause follows there too. The strategy hears `Answered` there too.

## Consequences

- **In .NET, a strategy whose `Ended` hangs holds up every request that still waits for the fetch when `Ended` begins,** also with a good old token. In Rust, it holds up none of them if the end was settled and a thread is free, and it doesn't hold back the next fetch either. Then a program doesn't see that its strategy hangs.
- **In Rust, each `ended` that never returns keeps a thread of the program's runtime.** With early fetches, that can be one more every 30 seconds or so, until the old token has run out. If no thread is left, the runtime stands still.
- **If the end wasn't settled, such an `ended` keeps the hub without a new token,** as long as a request waits for that fetch, since a request that needs one joins it.
- **In Rust, a circuit breaker can be asked about a request to storage before it has heard how the fetch went.** *For example,* it lets the fetch through as its only trial. The fetch fails, and the request goes on with the old token. If the breaker still counts its trial as open, it can say "no" or give up, and then the read can end. In .NET, it hears of the fetch first.
- **If `Ended` runs out of memory in .NET, those who wait hear of it,** since they are still there.
- **While a strategy holds a request back, the credential isn't called again and again.** But after minutes, a token can go out that has really run out, although the credential has a good one by now. Point 8 can save the read then. It can't if the strategy allows only one try.
- **For storage, a request can end with "no token" although it had a token that it could have sent** (point 7). That is so if its own had run out when it came, a newer one has run out since or was refused, and the fetch then brings nothing. With a wrong clock, storage might have taken its own.
- **After a 401 by point 8, one request has gone out in vain.** A circuit breaker for storage hears of a failure although storage is alive. If many partitions report such a try at once, it is likelier to open. If each token is refused for another reason, such as a wrong tenant, and the machine's clock is fast, the program gets its error one try later than before.
- **If the strategy gives up on the request after such a refusal, the error says "gave up",** with the 401 beside it. If it refuses the fetch of the next token, or gives up on that, and Spruit holds no good one, the error says "no token". With a strategy that never tries again and a clock that is wrong for good, a program that reads again meets one of the two each time.
- **Once the next try has gone out, its own end counts.** The program may then not hear of the first 401.
- **If somebody has taken the sign-in away since the first token, the error comes later,** by up to the time limit (point 6), also if no request had got that token.
- **A longer good token isn't lost to a shorter one** (point 9). But the shorter one is thrown away. Before, a request could end with "no token" although the token with which it had begun was still good.
- **If the service has withdrawn the old token, and the new one ends sooner, a request can be refused** that the new one would have let through. That can last less than five minutes, since the early fetch begins only then. The first 401 drops the old token (0124, point 5). Rights that only a new token shows can come later by the same time.
- **If the strategy fails after a new token has come, that token is lost,** and Spruit doesn't ask for another one for up to 30 seconds. While the old one is good, that costs nothing. If the old one runs out or is refused, no pause holds the fetch back.
- **A good token can still be lost:** if storage refuses the one that stayed or that took its place; if the clock is set back; or if the new one isn't stored because `Ended` failed, a mistake stopped the fetch, or, in Rust, everybody left meanwhile. Spruit fetches anew then. If that brings nothing, a request can end with "no token".
- **The specification and the documentation follow,** ITEM-24 and ITEM-25 with the code. The page on the API names the difference of point 1.

## Alternatives considered

- **For point 1, go on at once in both languages.** A strategy that hangs would then hold up no good read. But in .NET, nobody would be left to hear that `Ended` has run out of memory.
- **For point 1, wait for `Ended` in both languages.** The strategy would always hear of the fetch before it is asked anew, in the same order in both. But in Rust, a read with a good token could end because `ended` hangs.
- **For point 1, let a request join a fetch whose token has come already.** It would be one rule for all who need a token. But a strategy that hangs would then hold up a new request too, although it has a good token, if it has more than 30 seconds left and no pause is under way: in Rust until its own limit is over, and in .NET until `Ended` returns.
- **For point 2, let the failure of `Ended` count if a token had come.** It is the letter of 0132, point 1. But that token is lost either way, and a read with a good old token would end for a failure that changes nothing.
- **For point 3, let "time is up" go before a failed try.** A limit that is over would then go before a failed try too, though not before a strategy that has given up (0104, point 2). But the program would hear only that the time ran out, and not that the sign-in failed. And a shared token would have another rule than a request's own try.
- **For point 5, a pause for storage only after an attempt that brought no token, or one with less than five minutes left.** That is the rule of 0107 and 0126. If a new token is lost, because `Ended` has failed or, in Rust, because everybody has left, another one would come sooner. But a strategy that fails or is slow each time could then make each new request call the credential again, although the old token is good. And Spruit would have to know what each attempt has brought, and when to measure its five minutes.
- **For point 5, let the hub's pause count from when `Ended` returns.** The strategy would have a rest between two attempts too. But a slow one would put the renewal off, and there are only five minutes for it.
- **For point 6, only once a request has the token.** It is the letter of 0087. But a short outage could then end a read although the sign-in has worked.
- **For point 6, also if nobody waits any more.** But Spruit can have given the call up by then, so chance would decide.
- **For point 7, a new fetch each time.** It finds a good token soonest. But it can call the credential about 1,200 times a minute for one request, and a fetch that fails or hangs could end a request whose token the service would have taken.
- **For point 7, a new fetch every 30 seconds at most.** It takes few calls. But a failing or hanging sign-in could still end the request, or, with a fetch that Spruit can do without, hold up a "yes" by up to 30 seconds.
- **For point 4, end the read if the hub refuses the held token too.** The refusal would come out at once. But without that token, the try fails with "no token", and Spruit may try again. So a passing failure of the sign-in would end the read only because Spruit had tried one more token.
- **For point 4, leave the end of such a fetch as it is.** Those that wait would then get "no token" beside a good one, and only the next request would use it.
- **For point 7, let the request's own token decide for storage too.** It would be one rule for storage and the hub. But a request whose own token had run out when it came would then go out with a token that has run out, although Spruit knows that a newer one was good until a moment ago, or was refused. And each request would have to know whether its own token was good or had run out when it came. With the way chosen, after a "no" it only needs to know that, and whether it has used its second chance.
- **For point 7, let the token that Spruit holds decide at the hub too.** That would be one rule as well. But Spruit would then have to hold tokens there that it doesn't hold today. And an opening would give up a token about which nothing has changed, and could end with "no token" if the fetch fails.
- **For point 8, end with the refusal whenever no other try goes out.** The program would hear at once that somebody has to act. But another try was allowed, and only the time, the strategy or the next token was missing, as after a busy service. It would be the one failure of that kind with an end of its own.
- **For point 8, only once until the connection is repaired,** also if the files take over in between. But the strategy hears of a new request then, and Spruit would have to remember the old one's chance.
- **For point 8, no other try.** No older record would change. But a read could end because of a token of which Spruit knew that it had run out.
- **For point 9, let a request go on with its own token if that is still good.** The newest token would serve everybody else, so a withdrawn one would go out less often. But a request that begins after the shorter one has run out has none of its own, and can fail although the longer one is good. And each request would have to know by itself whether its token was refused.
- **For point 9, both together,** as at the hub. It would leave the least. But what it adds for storage takes a refusal or a clock that was set back.
- **For point 9, only the token that Spruit holds, whichever came last.** It is the rule of 0107. But a read can then end for want of a token although a good one was there.
