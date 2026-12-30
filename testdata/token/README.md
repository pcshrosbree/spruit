# What a request does with the shared token

> *All requests of a hub to storage share one sign-in token, and one fetch of a new one. These two tables say what a request does when it looks at that token, and when it goes on after a fetch. They were written from the decision records alone, without a look at either library. Only Rust's tests go through them so far, and .NET's don't yet.*

| File | What a line says |
| --- | --- |
| [`looks.jsonl`](looks.jsonl) | A request looks at the token that Spruit holds, and hasn't waited yet. Does it use that one, or does it need a fetch? |
| [`ends.jsonl`](ends.jsonl) | A request has waited for a fetch, and that has ended. What does it do next? |

The rules are in decisions [0107](../../docs/decisions/0107-when-spruit-fetches-a-new-token-for-storage.md), [0124](../../docs/decisions/0124-when-storage-refuses-a-token-or-a-token-has-run-out.md), [0126](../../docs/decisions/0126-rare-moments-of-a-token-for-storage.md), [0129](../../docs/decisions/0129-exceptions-for-rare-moments-of-a-shared-token.md), [0132](../../docs/decisions/0132-when-a-fault-stops-the-fetch-of-a-token.md), [0133](../../docs/decisions/0133-more-rare-moments-of-a-token.md), [0142](../../docs/decisions/0142-a-token-that-was-found-good-once.md), [0144](../../docs/decisions/0144-the-token-that-spruit-holds-counts-as-a-request-goes-on.md), [0146](../../docs/decisions/0146-which-token-a-request-to-storage-goes-out-with.md) and [0152](../../docs/decisions/0152-when-the-old-token-runs-out-around-an-early-fetch.md), and in older ones that they name. ITEM-24 in [the specification](../../spec/stream-items.md#requests-to-storage) has most of them as one text. It names those that it doesn't have yet, and says that .NET follows them only in part.

[Decision 0153](../../docs/decisions/0153-which-token-counts-when-spruit-looks-once-more-before-a-try.md) came after the tables, and they don't have it yet: see [the end of this page](#what-the-tables-dont-say-yet).

## How to read a line

Each line is a JSON object. `then` is what the request does. `by` names the points that decide it: `0144.3` is point 3 of decision 0144. A `note` stands where a reader could stumble, or where 0129 allows another answer in a rare moment. All other keys say when the line holds.

**A key that a line leaves out doesn't matter for it:** the line holds for each value that the key can have there. So a line can hold for many combinations, and more than one line can hold for the same one. They then have the same `then`. The tables don't have every combination that can be. If no line holds for one, they say nothing about it.

*For example,* this line says that a request whose limit is over ends with "time is up" after a mistake of Spruit's own, whatever token is held:

```json
{"end": "mistake", "limit_over": true, "then": "time-is-up", "by": ["0144.1", "0126.7"]}
```

A *good* token is one that Spruit holds, that hasn't run out by the machine's clock, and that storage hasn't refused. A token that storage has refused counts as none.

*The second fetch:* a token that has already run out when it comes is fetched once more before a try (0124, point 4). By [decision 0153](../../docs/decisions/0153-which-token-counts-when-spruit-looks-once-more-before-a-try.md) (point 2), a request has one such second fetch for each try, also if it waits for a token several times before that try, and also after a "no". What counts is its own first look at what came, and not whether another request has found that token good (0142, point 3). A fetch after a refusal, or after the end of a runtime, is none.

## Keys of both tables

| Key | Values |
| --- | --- |
| `look` | `first`: the look before the retry strategy is asked about the try. `after-wait`: the look after the wait that the strategy has granted |
| `after_no` | Whether the strategy has said "no" to this try |

## `looks.jsonl`

A request whose limit is over ends before it looks, so the table has none.

| Key | Values |
| --- | --- |
| `token_left` | What is left of the held token: `five-minutes-or-more`, `less`, `run-out`, or `none` if none is held |
| `own_time` | What is left of the request's limit: `more-than-30s`, which holds also without a limit, or `30s-or-less` |
| `pause` | Whether the 30 seconds after the last attempt still run |
| `fetch` | Whether there is a fetch already, and what is known of it: `none`; `under-way`, without one of the next two; `token-came-not-stored`: the credential has given a token, and Spruit hasn't stored it yet; `waits-longer-than-request-has`: the strategy has granted the fetch a wait that ends at the request's limit or after it |
| `held_is_last_look` | Whether the held token is the one that this request's last look for this try was about. `null` if there was no such look, or no token is held |
| `ran_out_then` | Whether that token had run out at that look already. `null` unless `held_is_last_look` is `true` |
| `ever_found_good` | Whether the held token was found good once (0142). `null` if none is held |
| `second_due` | Whether the request is on its way into its second fetch: what its first one brought had run out. The last look is then the one that found this |

`then` is `uses-held`, `begins` (a fetch), `joins` (the one that is under way) or `time-is-up`.

**What can't be, and has no line:** a last look that found the token good, while it was never found good; and a second fetch that is due for a token that hadn't run out.

## `ends.jsonl`

| Key | Values |
| --- | --- |
| `end` | How the fetch has ended for this request (below). If two things have come together, it is the one that counts by the records |
| `limit_over` | Whether the request's own limit is over as it goes on |
| `second_used` | Whether the request has no second fetch left. The fetch that has just ended can have been that one |
| `runtime_lost_before` | Whether the request has lost another fetch with its runtime already, while it waits this time |
| `held` | What Spruit holds as the request goes on: `good`; `run-out`: it was never found good; `run-out-was-good`; or `none` |
| `held_is` | Which one that is: `what-came` with this fetch, `older`, or a `newer` one that another request has brought. `null` if none is held |
| `came_refused` | Whether storage has refused the token that came by now. `null` if the end isn't `token-stored` |
| `language` | `dotnet` or `rust` for a line that holds for that library alone. `both` or no key: for both |

| `end` | What has happened |
| --- | --- |
| `token-stored` | A token came, and Spruit stored it |
| `token-not-stored` | A token came, and the held one stayed, since that was good then and lasts as long or longer |
| `early-without-token` | The fetch was an early one to its end, and brought no token |
| `no-token` | An ordinary fetch brought none for good: the last try has failed, or the strategy refused the fetch or gave up on it. With `limit_over`, Spruit saw that before it acted on the limit (0133, point 3) |
| `wait-too-long` | The strategy granted an ordinary fetch a wait that is too long for this request |
| `strategy-failed` | A call of the strategy failed, and this request is to get the exception or the panic |
| `strategy-failed-for-another` | In Rust alone: the panic goes to another request |
| `runtime-ended` | In Rust alone: the runtime of the fetch has ended |
| `mistake` | A mistake of Spruit's own has stopped the fetch. If the last try that was allowed had failed by then, the end is `no-token` (0133, point 3) |
| `joined-after-the-try` | The request joined after the end of an attempt that was then given up without it |

`then` is one of these:

| `then` | The request |
| --- | --- |
| `uses-held` | Goes on with the token that is held |
| `fetches` | Begins or joins a fetch, and that isn't its second one. If one is under way whose wait is too long for the request, it ends with "time is up", as `looks.jsonl` says |
| `fetches-as-second` | The same, and this uses up its second fetch |
| `looks-anew` | Looks at the held token as at its first look. `looks.jsonl` says what follows |
| `no-token`, `time-is-up`, `at-fault` | Ends with this error. `at-fault` says that Spruit has made a mistake |
| `strategy-failure` | Ends with the strategy's exception or panic |

**What can't be, and has no line:**

- `what-came` is held only after `token-stored`, and only as long as storage hasn't refused it. After that end, no `older` token is held.
- A request joins an early fetch only at its first look, since the look after a wait uses every good token (0107, point 6). So after `early-without-token` and `joined-after-the-try`, `look` is always `first`.
- After these two ends, an older token was found good once: by the request that began the fetch. And before a "no", `second_used` is `false`, since a request that has had its second fetch has seen a token run out, and that made the fetch an ordinary one.

## What the tables don't say yet

[Decision 0153](../../docs/decisions/0153-which-token-counts-when-spruit-looks-once-more-before-a-try.md) settles four moments that the tables leave out, and changes what four lines say. Neither library follows it in full yet. The tables change together with the code.

**Three lines of `ends.jsonl` still go by decision 0152,** and 0153 (point 3) changes them. In all three, the strategy has said "no", a token came, and the held one was good once and has run out. The lines say `fetches`. By 0153, a request that has no second fetch left goes on with the held token. They are:

- the line for `token-stored` with a `newer` token held and `second_used`;
- the line for `token-not-stored` with `second_used`;
- the line for `token-stored` with `came_refused`. It leaves `second_used` out, and stays right for a request that still has its second fetch.

**One more line there goes by decision 0144** (point 3), and 0153 (point 1) changes it for the look after a granted wait. It is the line for `token-stored` with `came_refused`, before a "no", with `second_used` `false` and `run-out` held. It says `fetches`. By 0153, a request goes on after such a wait with a held token that was never found good. At the first look, the line stays right.

**These moments have no line, though 0153 settles them:**

- **A look after a granted wait, before any "no", at a token that has run out,** if that token had run out at this request's last look and was found good in between, or if another request has brought it and it was never found good (point 1).
- **The end of a fetch after a "no", if the request has time, but no second fetch left:** the token that came is still held, another request has found it good, and it has run out as this request goes on (point 3).
- **Whether `second_used` is `true`** after a "no", if the request had its second fetch in the look after a granted wait, before that "no" (point 2).
- **Whether `runtime_lost_before` is `true`** in the look after a granted wait, if the fetch was lost before that wait (point 4).

**If the credential gives the same text again,** that counts as a new token, for the tables too (0133, point 7, and 0142, point 1).
