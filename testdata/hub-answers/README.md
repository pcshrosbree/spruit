# Answers of the hub over HTTPS

> *What Spruit reads out of the hub's answer to the question how far a partition goes. Each case has the question, the body of the answer, and what has to come of it: numbers, offset and time, "never had an event", or that the answer is not valid. All answers are made up. The good ones have the form that Microsoft shows, and most of the others depart from it in one point. The tests of both libraries run these cases.*

They show [ITEM-26](../../spec/stream-items.md#the-hubs-answer-over-https) and [decision 0077](../../docs/decisions/0077-how-the-reader-asks-the-hub.md), point 7. The expected results were written by hand. [`check_hub_answer_cases.py`](../../spikes/capture-cases/check_hub_answer_cases.py) works them out again from the bodies, and `just spikes-cases-check` runs it.

## `range.json`

It is a list of cases:

| Key | Meaning |
| --- | --- |
| `name`, `description` | What the case is about |
| `asked` | The question: its `hub`, `group` and `partition` |
| `body` | The body of an answer with the status 200, as a text. A test hands it over as UTF-8 bytes |
| `result` | What the reader makes of it (below) |

`result` is one of these:

- **An object** with the `oldest` and the `newest` sequence number, and the newest event's `offset` and `time`. The numbers are signed 64-bit integers, so a test must not read them as floating-point numbers. The time has three digits after the second.
- **`"never-had-an-event"`.**
- **`null`:** the answer is not valid.

## What the cases do not cover

- **Why an answer is not valid.** A case says only that it is not. Some bodies have a fault that a reader can notice at more than one place.
- **The limit on an answer's size,** and an answer that arrives in pieces or whose transfer breaks off. In `cut-short`, the XML ends too early, and the transfer was whole.
- **Bytes that are not UTF-8.** A body is a text here, so it cannot have any.
- **Two rare kinds of XML that each library may take or refuse:** an attribute `xml:space` with an unknown value, and a name with a character that only newer editions of XML 1.0 allow there. ITEM-26 names both.
- **Any other status than 200,** and what the reader does without a valid answer (decision 0077, points 4 to 6).
- **The same question over AMQP.** Its answer has another form.
