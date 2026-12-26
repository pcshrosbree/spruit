# A model of the retry rules

> *Spruit's rules for waiting and trying again are small, but requests, limits, cancellations and
> tokens can meet in many orders. This model lets a tool look at every state that they can lead to in small
> examples. The tool found no fault in the present rules in these examples. That is less than a proof, and this
> page says what the examples leave out. You need none of this to use Spruit. It is for readers who want to know how the
> rules were checked, and for those who write a retry strategy of their own.*

The rules are in decision records [0085](../../docs/decisions/0085-how-long-spruit-waits-for-storage.md),
[0086](../../docs/decisions/0086-a-program-can-bring-its-own-retry-strategy.md),
[0087](../../docs/decisions/0087-when-a-file-read-is-refused-and-how-long-a-success-counts.md),
[0090](../../docs/decisions/0090-corrections-to-how-spruit-waits-and-tries-again.md) and
[0093](../../docs/decisions/0093-more-exact-rules-for-waiting-and-trying-again.md). If the model and
a record differ, the record is right and the model has a fault. "93.6" below means record 0093,
point 6.

## What a model is

A model is a short description of the steps that a program and the world around it can take: a
strategy grants a wait, a token runs out, a program cancels. It is written in
[TLA+](https://lamport.azurewebsites.net/tla/tla.html), a language for this purpose. A tool, TLC, then
goes through every state that these steps can reach in an example of a fixed size. It checks some promises in every state.
For promises about what happens in the end, it looks for a way to go on for ever without getting there. If a promise is
broken, TLC can show the steps that lead there.

A model is not Spruit's code. It checks a description of the rules, and that description can have mistakes
of its own.

## An example: a token that never comes

Two requests share a token. The program's strategy is a *circuit breaker*: after a failed try it pauses,
lets one try through as a test, and holds back all others until `Ended` tells it how that try went.

1. A try has failed and the pause is over. The breaker lets request 1 through as its test.
2. In the middle of this try, storage demands another token.
3. In the broken copy of the rules, request 1 joins the shared fetch of a token.
4. That fetch asks the breaker too. The breaker says no, because it still waits for request 1.

Request 1 waits for the token, the token waits for the breaker, and the breaker waits for request 1. Without a limit and
without a cancellation, the fetch goes on asking, the breaker goes on saying no, and request 1 never ends. Every other request that
needs a new try waits with it. That is why a token which storage demands in the middle of a try belongs to that try alone, and why
the strategy is not asked about it (93.2). The case `break-P14-joinInTry` leaves that rule out, and
TLC finds the way into this standstill.

If you write a strategy that lets one request through as a test, remember its number and its count of failed tries, and act only on
the `Ended` that has both. Never hold back anything that the test itself needs.

## The files

| File | What it has |
| --- | --- |
| [`Retry.tla`](retry/Retry.tla) | The order of the calls to a strategy, shared tokens, room in memory, limits and cancellations. It has no clock: a limit can end at any moment. |
| [`Waits.tla`](retry/Waits.tla) | How long `Backoff`, Spruit's own strategy, waits with its default values, with a clock in tenths of a second and a timer that can be a little wrong |
| [`MCWaits.tla`](retry/MCWaits.tla) | How wrong the timer is in most cases: on time, or a tenth of a second early |
| [`calls.json`](retry/calls.json), [`waits.json`](retry/waits.json) | The cases for each of the two: their size, the promises to check, and what has to come out |

## What is checked

The name in brackets is the promise's name in the files.

**In every state:**

- No request ends twice. (85.7, 85.13, 86.4) [P1]
- A granted wait gets at most one `Ended`, and a request that is over owes none. (86.5, 90.8) [P2]
- `Ended` has the number and count of its own wait and comes before the next question about that request. The number stays the same over all
  tries, and the count goes up by one after a failed one. (86.6, 90.1, 90.3, 90.8) [P3]
- Each try has a granted wait, which can be zero, and a "yes" from `MaySend`, both its own. (86.4, 90.2) [P4]
- A strategy is not asked about a request after it gave up, or after the request has ended. (86.4, 90.2) [P5]
- No try goes out once the time is up or the program has cancelled. (86.7) [P6]
- Spruit tries again only after a failure that the rules allow. (85.9, 85.11, 86.8, 87.6, 90.13, 93.4) [P7]
- `Ended` gives the right result: `Answered`, `Failed` or `Abandoned`. (90.7) [P8]
- Spruit has the room in memory and the token for a request before it asks about it. (90.5) [P9]
- The breaker of the example gives no new "yes" before its pause is over, or while it waits for its test. (0090, "Consequences") [P15]
- A request without a limit never ends because of time. (85.3) [P16]
- Once a hub has had a token, a later failure to get one can be tried again. The same holds, by itself, for finding the storage
  account's name, once the name server has given an address. The strategy and the limit still decide whether there is another try. (87.6, 93.4) [P17]
- The limit or the cancellation of one request does not end another one that needs the same token. (93.1) [P18]
- If the program cancels before the error of a limit has come out, the cancellation counts. (93.9) [P19]
- A whole answer that arrived before Spruit acted on a limit or a cancellation counts, also if the answer is a failure. (93.8) [P20]
- No try goes out if the wait for its token was too long for the request, or if that fetch ended without a token. (93.1) [P21]
- A wait that `Backoff`, Spruit's own strategy, chooses with its default values is at least half a second, and at least as long as storage asks for. If it would
  not end before the limit, Spruit fails the request at once. With 10.5 seconds or more left, by the time that the strategy is told, a wait leaves ten of them, if storage's wait allows that, and it is shortened no more than that needs. If requests share
  a token, that is the longest time that any of them has, so another one can have less left, or fail. (93.1, 93.5, 93.6) [P10...]

**In the end,** if each call of the strategy returns, and the program takes each result that is ready:

- With a limit, every request ends, whatever the strategy answers. (85.2, 93.11) [P11]
- With a limit, every granted wait gets its `Ended`. (86.5, 90.8) [P2end]
- When no request needs a token any more, Spruit stops waiting for it, unless a new request takes the fetch over first. (93.3) [P11tok]
- A cancelled request ends, also without a limit. (85.13, 85.14) [P12]
- Without a limit, a request ends if the services work again, the strategy says yes in the end, no try and no sign-in
  hangs, and memory becomes free. (90.4, 93.3) [P13]
- With the breaker and without a limit, every request that is not cancelled gets an answer once the services work again. The answer can
  be an error, such as "not found". Here the hub has had a token and found the account before, and no try or sign-in
  hangs. (90.5, 90.6, 93.1, 93.2) [P14]

## How a check can fail

A check that cannot fail shows nothing. Of the 137 cases, 38 have to pass. In the other 99, the tool has to report a broken promise:

- **Broken copies.** Each leaves out or changes one part of a rule, and the promise that is meant has to notice.
- **States that have to be reached,** such as a cancellation that comes while the strategy is being asked. The case promises that it never happens, and the tool has to show that it does. If the tool never got there, the other promises would say nothing about it.
- **Cases without one of the conditions.** They show what Spruit cannot promise then. For example, without a limit, a request whose sign-in hangs goes on until the program cancels.

A promise sees the faults that the broken copies put in. A different fault of the same kind could still pass. For example, P20 notices
if a successful answer is replaced by "the time is up", but misses it if that answer is replaced by "not found".

## How big the examples are

- **`Retry.tla`:** one hub and one or two requests. In most cases, they share a token that they need before a try; in some, storage demands one in the middle of a try. A request has at most one or two failed tries. After that, a try that ends brings an answer, as soon as the service works. In
  some cases, a try or a sign-in can also hang. A token runs out at most once, and a service can stop working at most once more. The largest case has about 810,000 states.
- **`Waits.tla`:** one request, with a limit of 40 seconds or of five minutes, or with none. In the main cases, there are four lengths of a try, and eight waits that storage can ask for, from none to 30 seconds.
  Other cases look at single choices, with a limit of half a second, or give another request that shares a token more time.

A fault that needs three requests, or more failed tries of a request than these, would not be found in `Retry.tla`.

## What the model leaves out

- The time of 30 seconds without a byte (93.3). In the model, a try simply comes to an end, but for the cases in which it hangs.
- A part that is fetched ahead (93.12, 93.13), and a strategy that throws or panics (93.21, 93.22).
- Several hubs, and more than two requests.
- The search for an offset (93.14), what an error says, the log and the counters.
- `Backoff` with other values than the default ([0094](../../docs/decisions/0094-names-for-retries-and-the-waits-that-spruit-brings-along.md)). With a small first value, waits can be
  shorter than half a second, and with zero, tries can follow each other at once.
- The default waits together with the order of the calls. Each of the two files checks its own half.
- The strategy's values beyond a request's number and count, and very long or negative waits.
- That a token demanded in the middle of a try is not put to the strategy. The model takes that for granted. Only the broken copy above does otherwise.

## What the first version did not see

The first version of `Waits.tla` counted in whole seconds, and looked at the last ten seconds only after a wait that
Spruit had shortened. It reported no fault, and yet the rule had two:

- A wait could leave the last try almost no time, although a shorter one would have left it ten seconds.
- With just over ten seconds left, the waits could shrink to nothing, and one try would follow the other at once.

The rule has been changed, and the clock now counts in tenths. The cases that begin with `first-` run the rule as it was
before, with the finer clock, and they show both faults. Under the present rule, the last try can still have little time, if storage's wait or the
time that is left demands it. A model only answers the questions that it is asked, at the scale at which it is asked.

## Run it yourself

You need Java, Python 3.7 or later and TLC 1.7.4 (it was last run with Java 25):
[`tla2tools.jar`](https://github.com/tlaplus/tlaplus/releases/download/v1.7.4/tla2tools.jar), with the SHA-256
`936a262061c914694dfd669a543be24573c45d5aa0ff20a8b96b23d01e050e88`. From the repository's root:

```sh
# One case, about a minute: the standstill described above
python3 tools/models/check.py --jar tla2tools.jar spec/models/retry/calls.json break-P14-joinInTry

# All cases of the default waits: about six minutes
python3 tools/models/check.py --jar tla2tools.jar spec/models/retry/waits.json

# All cases of the calls: about 40 minutes
python3 tools/models/check.py --jar tla2tools.jar spec/models/retry/calls.json
```

The times are from one computer, with four threads. Java's heap is held at 4 GB; `--memory` changes that. A line
says "as expected" if the case came out as its list says, also if that is a broken promise. With `--log`, it also shows TLC's own report, with the steps that lead to a broken promise. No automatic check runs the model today.

**To try a strategy of your own,** describe it in place of the breaker: `CanYes` and `CanNo` say when it may answer yes or no, and `SayYes`
and `CallEnded` change what it remembers. Begin with the cases whose names begin with `token-lives`. First check that what they assume, and what
they expect, still holds for your strategy: P15, for example, is a promise of the breaker alone.
