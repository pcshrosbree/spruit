# Answers of storage

> *What Spruit reads out of the headers of an answer of Azure Storage: how long storage asks to wait before another try, and which error code it names. Each case has the headers and what has to come of them. Nothing here is a real answer. The tests of the .NET library run these cases. The Rust library does not read these headers yet.*

They show [ITEM-24](../../spec/stream-items.md#requests-to-storage) and [decision 0120](../../docs/decisions/0120-how-spruit-reads-storages-answers.md), points 8 to 11. The expected values were written by hand. [`check_answer_cases.py`](../../spikes/capture-cases/check_answer_cases.py) works them out again from the headers, and `just spikes-cases-check` runs it.

Each file is a list of cases with a `name` and a `description`.

## `waits.json`

| Key | Meaning |
| --- | --- |
| `now` | The date and time at which the answer is read, in UTC and with milliseconds |
| `status` | The HTTP status of the answer. Only after some of them may there be another try (ITEM-24), and only then does a wait count |
| `headers` | The headers that matter here, each as a name and a value, in the order in which they come. One can come twice |
| `wait` | How long storage asks to wait, in milliseconds and more than 0, or `null` if there is no wait that counts |

## `codes.json`

| Key | Meaning |
| --- | --- |
| `status` | The HTTP status of the answer |
| `header` | The value of the header `x-ms-error-code`, or `null` if there is none |
| `code` | The code that Spruit's error names, or `null` if it names none |

Spruit keeps the HTTP status in every case, also if it leaves the code out. Every code that Spruit knows has a case. A code that is added gets one too.

## What the cases do not cover

- **What follows from the wait.** The [retry cases](../retry/README.md) show that, with `requested_wait`.
- **Spaces before or after a value.** HTTP takes them away before Spruit sees it.
- **What a page of a listing has to look like,** and an answer with too many headers (decision 0120, points 1 to 7 and 12). Those rules and their cases come with the code that they change.
