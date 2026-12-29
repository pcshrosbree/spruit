# Retry cases

> *What Spruit asks and tells a retry strategy during one request to storage, which tries go out, and how the request ends. Each case has events with their times, and what has to come. Nothing here is a file or a real answer. A test needs no storage, and with a clock of its own it does not have to wait. The tests of each library run all cases that are for it.*

They show [ITEM-24](../../spec/stream-items.md#requests-to-storage) and the decisions behind it, above all [0086](../../docs/decisions/0086-a-program-can-bring-its-own-retry-strategy.md), [0090](../../docs/decisions/0090-corrections-to-how-spruit-waits-and-tries-again.md) and [0093](../../docs/decisions/0093-more-exact-rules-for-waiting-and-trying-again.md). The names of the calls and values are those of [0094](../../docs/decisions/0094-names-for-retries-and-the-waits-that-spruit-brings-along.md), in Rust's form.

The calls, tries and ends were worked out by hand from the decisions. [`check_retry_cases.py`](../../spikes/capture-cases/check_retry_cases.py) works them out again from the events and compares the two, and `just spikes-cases-check` runs it.

## The form

`cases.json` is a list of cases, each with a `name`, a `description`, what is `given` and what is `expected`. With `"only": ".NET"`, a case is for that library alone.

All times are whole milliseconds. `at` in `expected`, `from`, `to`, `ready_at`, `cancel_at` and `taken_at` are moments. They count from when the request is needed, which is when its limit begins. The times in `bytes_at`, and `at` in `sign_in`, count from the start of their try. All others are lengths of time.

### What is given

| Key | Meaning |
| --- | --- |
| `limit` | The limit, or `null` for none |
| `kind` | The kind of the request: `list_files`, `read_file` or `get_token`. Without this key, it is `read_file` |
| `had_token`, `found_name` | Whether the hub has had a token for storage before, and has found the name of the account. Without the key, it has |
| `ready_at` | When the room in memory is there, and the token if one is needed before a try. If `had_token` is `false`, none is needed then: storage demands one in the middle of a try, or the request is itself one for a token. Without this key, at once. `null` is never |
| `strategy` | What the strategy answers, in the order of the questions |
| `tries` | How each try goes that is sent, in their order |
| `cancel_at` | When the program cancels. In Rust, that is when it drops the stream |
| `taken_at` | When the program takes the result. Without this key, at once |
| `ended_throws` | Which call of `ended` throws, and which exception. `{"1": "B"}` means that the first call throws `B`. In Rust, that call panics |

An answer of the strategy has one of these keys: `wait` (`wait_before` grants a wait), `give_up` (`true`: `wait_before` gives `None`, or `null` in .NET), `may_send` (what `may_send` answers, `true` or `false`), or `throws`, with a name for the exception. In Rust, the strategy panics, and the test needs a build in which a panic unwinds. An answer can have more:

| Key | Meaning |
| --- | --- |
| `takes` | How long the call takes. Without this key, no time |
| `cancelled_inside` | The program cancels while the call runs, just before it returns |
| `token_runs_out` | With `wait`: the token runs out at the moment when this wait ends, and Spruit begins to get a new one then. That `takes` so long, or never ends if it is `null`. With `fails`, none comes |

A try has these keys:

| Key | Meaning |
| --- | --- |
| `after` | How long after its start the try has its outcome, which is one of the next three |
| `status` | A whole answer with this HTTP status. With the fault `broken_off`, the answer began with it and did not become whole |
| `token` | `true`: the credential has given a token. Only for the kind `get_token` |
| `fault` | A failure without a whole answer: `no_connection`, `host_not_found`, `no_token` or `broken_off` |
| `hangs` | `true`, in place of `after`: storage gives no outcome. Spruit gives the try up, or it ends with a `sign_in` that fails |
| `requested_wait` | How long storage asks to wait before another try |
| `bytes_at` | When single bytes come that do not make the answer whole. If a try has an outcome and not this key, no byte comes before the outcome |
| `sign_in` | For .NET alone, since Rust never sends a second request within a try ([decision 0124](../../docs/decisions/0124-when-storage-refuses-a-token-or-a-token-has-run-out.md), points 1 and 2). Storage demands a token `at` this time after the start of the try. The credential `takes` so long from then on, and the request goes out again at once. With `fails`, it gives none, and the try has failed at that moment. Nothing comes from storage in between |
| `name_found` | The name server has given an address, although the try fails |
| `token_runs_out` | The token runs out during this try. Once the try has failed, Spruit begins to get a new one. That `takes` so long, and the next question comes only then. Only for a failure after which there is to be another try |
| `before_stop` | The outcome comes at the moment of the limit or the cancellation, or later, and is there before Spruit acts on that. So the test lets Spruit see the outcome first |

### What is expected

**`calls`** has every call to the strategy, in order. `call` is `wait_before`, `may_send` or `ended`, and `at` is when it begins. `ended` has a `result`: `answered`, `failed` or `abandoned`. The other keys are what the strategy is told, each `null` if it is empty:

| Key | Meaning |
| --- | --- |
| `elapsed` | The time since the request was needed |
| `time_left` | The time until the limit. Empty if there is none |
| `failed_tries` | How many tries have failed |
| `last_failure` | How the last of them failed: `no_connection`, `host_not_found`, `no_token`, `no_answer`, `broken_off`, `busy` or `server_error` |
| `http_status` | The status of that failure, if it was `busy` or `server_error` |
| `requested_wait` | What is left of the wait that storage asked for with that failure. Empty once it has passed |

`ended` gets the same values as the question before it, and not those of its own moment. Two more values are not written down, and a test checks them too: the request's number, which is the same in all calls of a case, and its kind, which is the one that is given.

A cancellation or a limit has its effect at its own moment. Spruit cannot interrupt a call of the strategy, though, and looks at both when the call returns. A test with a clock of its own first lets everything run that can run, and only then moves the clock on. In Rust, this includes a call of `ended` after the stream has been dropped. With `before_stop`, the test holds the limit or the cancellation back until Spruit has seen the outcome.

**`tries`** has every try that went out, with its start and its end. A sign-in in its middle is part of it. `given_up` says whether Spruit stopped it, because of the limit, a cancellation or 30 seconds without a byte.

**`end`** says when the request was over, how many `tries` went out, and how it ended, the `outcome`. That is about the request and not about the stream: what a program still gets after it has cancelled is no matter of these cases. `at` does not depend on `taken_at`.

| Outcome | Meaning |
| --- | --- |
| `answered` | A whole answer, with its `http_status`. It can be one such as 403 or 404, for which the request has failed all the same. For a token, `http_status` is `null` |
| `refused` | The strategy gave up before the first try |
| `gave_up` | The strategy gave up after failed tries. `last_failure` has the last one |
| `not_tried_again` | The try failed, and the rules allow no other. `last_failure` says how |
| `time_up` | The limit is over, or a wait did not end before it |
| `no_token` | The token ran out, and there was no new one |
| `cancelled` | The program cancelled before the request had an answer. It also counts if the request had already failed in one of the ways from `refused` to `no_token`, but the program had not taken the error yet. In Rust, nothing comes out then |
| `threw` | The strategy threw this `exception`. If the program has cancelled, nothing comes out in Rust |

**The pause after a "no".** Spruit pauses for 100 milliseconds after `may_send` has said no ([decision 0099](../../docs/decisions/0099-storage-dependencies-logs-and-two-rules-for-retries.md)). The cases do not count on that length. A test adds it: `pauses` says how many have passed since the request began, and each one is added to `at`, `from`, `to` and `elapsed`, and taken from `time_left` and `requested_wait`. Without this key, there was none. In the cases, every pause that is taken from `requested_wait` comes after the failure with which storage asked for that wait. The cases hold for every pause of more than a millisecond and less than a second, if all pauses of one request are equally long. With a shorter pause, `the-limit-after-a-no` and `cancelled-after-a-no` would need one more answer of the strategy. The script tries 2, 100 and 999 milliseconds.

**A cancellation and another error.** A cancellation goes before the errors of `time_up`, `refused`, `gave_up`, `not_tried_again` and `no_token`, as long as the error has not come out. It does not go before `threw`.

**A call of `wait_before` or `may_send` that throws** ends the request with that exception, also if the limit is over by then or the program has cancelled. If `wait_before` gives up when the limit is over, that counts too, and not the limit.

**`ended` throws while the request is ending already.** If that is because of the limit, a cancellation, a failure after which the rules allow no other try (`not_tried_again`), or a token that could not be renewed (`no_token`), that first cause counts, and the exception does not come out. In Rust, Spruit catches the panic of `ended` for this. If the request would have gone on, or the try was answered, it ends with the exception in .NET. After a failure that allows another try, Spruit looks at the limit before it calls `ended`, and at a cancellation only after it. So such a cancellation has not ended the request yet, and the exception comes out. In Rust, `ended` must not panic, so the cases in which its exception comes out are for .NET alone.

**A failure after which the rules allow no other try** counts also if the limit is over by then, as long as Spruit sees the failure first.

[Decision 0099](../../docs/decisions/0099-storage-dependencies-logs-and-two-rules-for-retries.md) and [decision 0104](../../docs/decisions/0104-rare-moments-of-a-storage-request.md) say all this.

## A new token while an old one is valid

`renewals.json` shows a fetch of a new token for storage that begins with less than five minutes left on the old one ([decision 0107](../../docs/decisions/0107-when-spruit-fetches-a-new-token-for-storage.md)). A second fetch follows only if the new token has already run out, and the old one too ([decision 0124](../../docs/decisions/0124-when-storage-refuses-a-token-or-a-token-has-run-out.md), point 4). If the limit or a cancellation has ended the request by then, the strategy is not asked about a second one, and the credential is not called again. One request alone waits for it. The form is that of `cases.json`, but for this:

- **Moments count from when Spruit looks at the token,** which is when a fetch would begin. `after` counts from the start of its attempt, as before. The kind is always `get_token`, and the hub has had a token before. Neither is written down.
- **`old_token_until`,** in `given`, is the moment when the old token runs out, less than five minutes away. At that moment it is no longer valid.
- **`limit`** is what the request that waits has left of its limit at the start, or `null` for none.
- **`given_up`** is also `true` for an attempt that is cut off after 30 seconds. If the old token is still valid at that moment, an outcome at exactly 30 seconds has `before_stop`, since otherwise nobody could say which of the two Spruit sees first. A later one can't have it then.
- **`new_token_until`,** beside `token` in a try, is the moment when the new token runs out, by the machine's clock. At that moment it is no longer valid. Without this key, it has more than five minutes left. The key is only there for a token that has run out by the request's first look at it. A test of these cases has to look at the token as the library does. While the old token is valid, that look is the moment when Spruit decides whether to store the new one ([decision 0126](../../docs/decisions/0126-rare-moments-of-a-token-for-storage.md), point 2).
- **`ended_takes`,** in `given`, says how long a call of `ended` takes. `{"1": 200}` means 200 milliseconds for the first call. Without it, each takes no time. Only a call about a token that has come has it, and no limit and no cancellation comes from its beginning to its end. The request first looks at a new token after that call.
- **`fetch`,** in a call, is `2` for a call of the second fetch. That fetch is a request of its own for the strategy: it has another number, and its `elapsed` and failed tries begin anew. `time_left` is still about the request that waits. In `end`, `tries` counts those of both.
- **The outcome `old_token`** means that there is no new token that can be used, and that the request goes on with the old one. `answered` means that it goes on with the token that has come last. `gave_up` is about the fetch: the request that waits for it ends with `no_token`.
- **The pause after a "no"** comes only once the old token has run out. While it is valid, there is none.
- **Of the keys of `given`,** only `limit`, `strategy`, `tries` and `cancel_at` are used beside `old_token_until` and `ended_takes`. `cancel_at` is above zero. An answer of the strategy has none of the further keys.

## When Spruit looks for a token before a try

`looks.json` shows one request to storage that needs a token, and the fetches for it, from the first question to the answer. Spruit holds no token at the start. It has the token before it asks the strategy about the request ([decision 0090](../../docs/decisions/0090-corrections-to-how-spruit-waits-and-tries-again.md), point 5). After the wait, Spruit doesn't look again if the token that it holds is good, or if it is still the one with which the first look ended and had run out then already. Otherwise Spruit looks again. A token that storage has refused is no longer held. Each look has a second fetch of its own for a token that has run out when it comes ([decision 0124](../../docs/decisions/0124-when-storage-refuses-a-token-or-a-token-has-run-out.md), point 4). These cases have a form of their own:

| Key in `given` | Meaning |
| --- | --- |
| `tokens` | One entry for each call of the credential: the moment at which its token runs out, in milliseconds from the start. At that moment it is no longer valid. `null`: it stays good. The credential is called just as often as there are entries |
| `wait` | How long the strategy lets the request itself wait. A fetch never waits |
| `breaker` | The strategy is a circuit breaker that lets one request through at a time. It picks that one in `wait_before` or in `may_send`, as the key says: the first one that it is asked about there. Until it has heard `ended` for it, it says no to every other in `may_send`. Without the key, it says yes to all |
| `gives_up_on` | The number of the fetch on which the strategy gives up, in `wait_before`. The credential isn't called for it. Without the key, the strategy gives up on none |

Nothing but `wait` takes time. The limit is five seconds, and storage answers at once.

**`calls`** has all calls to the strategy in one order, those about the request and those about the fetches together. `about` says which it is, and `fetch` is the number of the fetch, counted from 1. For the strategy, each fetch and the request have a number of their own. `says` is what the strategy answers in `may_send`. `ended` has a `result`, as in `cases.json`. **`sent`** is the number of the token with which the request goes out, or `null` if nothing goes out. **`end`** is `answered` or `no_token`.

## What the cases do not cover

- **The 30 seconds between two attempts for a new token,** and the early renewal of a token that came with less than five minutes left.
- **When an early fetch begins:** the five minutes themselves, that Spruit looks at the token before each try, and that the five minutes do not count after a wait of the strategy.
- **What happens to the credential after the 30 seconds:** that Spruit asks it to stop, that a token which comes later is dropped, and that a credential which blocks its thread can't be cut off in Rust.
- **A token that several requests share.** In `cases.json`, the calls for a new token, which is a request of its own, are not listed either, and neither is why none came.
- **That Spruit has the room in memory before it starts to fetch a token.** `ready_at` is the moment when it has both.
- **A part of a file that is fetched ahead** of being needed.
- **The waits that Spruit's own strategy chooses.** The strategy here gives fixed answers.
- **A request for a file's properties.** Its kind is `read_file`, and nothing else is different.
- **Which fault it is** when a name server does not answer, a certificate is refused, or bytes come that are not HTTP. A case gives the fault by its name.
- **The texts of errors, the log and the metrics.**
- **A limit or a cancellation that comes while `ended` runs.** Here, that call takes no time, or neither of the two comes during it. If the limit ends only then, and `ended` throws, the exception counts.
- **An old token that runs out while `ended` hears of a failed attempt.**
- **A token that changes during the wait because of another request:** storage refuses it, or a newer one comes, which can have run out too.
- **A call of the credential that brings no token,** in `looks.json`. There, only the strategy ends a fetch.
- **A "no" of the strategy while Spruit holds a token that had run out when it came.** Whether Spruit then looks for another one is open.
- **What counts if Spruit looks at the time late** and more than one thing has happened by then ([decision 0126](../../docs/decisions/0126-rare-moments-of-a-token-for-storage.md), point 7).
- **An answer that says success and is no list of files.** For the strategy it is an answer like any other.
- **What the stream does** when a request that it needs has failed, and which events still come out after a cancellation.
