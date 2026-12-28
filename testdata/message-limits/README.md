# Messages with very many entries

> *Messages with as many properties or annotations as Spruit takes, and with one more. A case says how its message is built, and not its bytes, since most have more than 160 KB. The tests of both libraries run them. All messages are made up.*

They show [EVENT-22](../../spec/event-model.md#what-cannot-be-kept). [`make_message_limits.py`](../../spikes/capture-cases/make_message_limits.py) makes `cases.json`, and with `--check` it compares.

`limit` is the limit of the cases, for each of the two maps. A test sets it, and does not rely on the default. `cases` is the list:

| Key | Meaning |
| --- | --- |
| `name`, `description`, `wrong_reader` | What the case is called, what it shows, and which mistake it catches |
| `sections` | The message's sections in their order, each an object with one key |
| `length`, `sha256` | The number of bytes of the finished message, and their hash. Compare both before you use the message |
| `counted` | How many entries of each map count toward the limit |
| `result` | `event`; `unreadable`, for a gap item in the event's place; or an `error` with its name |

**How to build a message.** Each section is `00 53`, its code and its value:

| Section | Code | Value |
| --- | --- | --- |
| `annotations`, `application-properties` | `72`, `74` | A map in its long form, `d1`: four bytes for the size, which includes the count, four for the count of keys and values together, then the entries in their order |
| `data` | `75` | The bytes, given in hexadecimal digits, in the short form of a binary value, `a0` |
| `footer` | `78` | `raw`: the whole value in hexadecimal digits |

An entry has a `key` and a `value`, each with its AMQP type:

| Type | Bytes |
| --- | --- |
| `string`, `symbol` | The short form, `a1` or `a3`, with one byte for the length |
| `long` | `55` and one byte. All numbers here fit into it |
| `null` | `40` |
| `raw` | The whole value in hexadecimal digits |
| `list-of-nulls` | A list in its long form, `d0`, with four bytes for the size and four for the count, and as many times `40` as the number says |

**An entry with `repeat`** stands for that many entries. Behind the text of its key comes the place, from 0 on, with five digits: `p00000`, `p00001` and so on.

**The three of the hub:** if the result is `event` or `unreadable`, the sequence number is 7, the offset is `100`, and the enqueued time is 2026-12-27T21:56:40.292Z.
