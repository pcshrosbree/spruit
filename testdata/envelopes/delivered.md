# Cases for the list of delivered events

> *Two files for the part of the check that leaves a repeat out. `form.json` has events, each with its form as bytes and its hash. `delivered.jsonl` has small lists of events of one partition, with what becomes of each. The tests of Rust play all of them. .NET doesn't have the list yet.*

**The rules are on [the page on the check](../../spec/check.md#the-list-of-delivered-events),** CHECK-11 to CHECK-14. [`make_delivered_cases.py`](../../spikes/capture-cases/make_delivered_cases.py) makes both files from two functions in Python: [`event_form.py`](../../spikes/capture-cases/event_form.py) writes an event as bytes, and [`delivered_events.py`](../../spikes/capture-cases/delivered_events.py) follows the rules for the list. If a library and a case disagree, the page decides, and not the case. Never change a case by hand: mend the function or the page, and run the script again.

## `form.json`

`key` is the secret key for all cases, in hexadecimal. A library's test needs a way to give it. Outside of tests, no program can.

| Member of a case | Meaning |
| --- | --- |
| `name`, `about` | A unique name, and what the case shows |
| `event` | The event in the [canonical form](../../spec/event-model.md#canonical-form), without the hub's own fields. Beside it stand the `run`, 32 digits, and the `number` that its sender gave it |
| `compared` | `false` if the event can't be compared. It then has no form and no hash. Left out otherwise |
| `bytes` | Its form, in hexadecimal |
| `length` | In place of `bytes`, if the form is long: how many bytes it has |
| `hash` | The 16 bytes that the list keeps, in hexadecimal |

**The `run` and the `number` stand beside the content,** and the cases leave out the properties that carry them in a real event. To the form, those are application properties like all others.

## `delivered.jsonl`

It has one list in each line. Each list begins with a new check. The form is that of [`check.jsonl`](check.md), with these differences:

| Key | Meaning |
| --- | --- |
| `events` | How many events the list has room for, in place of 16,384. A library's test needs a way to set it |
| `content`, in an event of ours | A small number that stands for all that is in the event but its run and number. Two events with the same run, number and `content` are the same. A test makes a body of it, for example |
| `dropped`, in an event of ours | `true` if a value of the event was dropped, so that it can't be compared. Left out otherwise |
| `delivered`, in `gives` | Whether the event reaches the program. `false` only for a repeat |
| `"number-used-twice"`, as `find` | *Two events with one number*, with the `run` and the `number` |
| `repeats`, in `counts` | How many events were left out |
| `not-compared`, in `counts` | How many events were counted as *not compared* |

## What the cases don't show

- **That the rules are right.** Both functions and both proofs below have one author.
- **Half of a surrogate pair,** which JSON can't carry to every library. The .NET tests have that case themselves. A text in Rust can't hold one.
- **An event about which nobody says whether a value was dropped.** It can't be compared either. Each library shows it in its own tests.
- **The real length of the list,** what a secret key is for, what happens without random bits, and what an event costs (CHECK-15).
- **A read that begins again.** To the check, it is a new list.

## How the cases are chosen

The events are written by hand. The script reads each form back into its event, so no other event can have the same bytes. No two cases have the same ones either, but for two that differ only in the order of their names.

Some of the lists are written by hand, the page's second example among them, with room for 4 events in place of 16,384. The others are drawn from a fixed seed: of 20,000, the script keeps up to three of the shortest for each rule that it breaks. There are 19 such rules, and with `--break` the script shows that each is noticed. It also works out each list a second time, from the plain history of its events, and both have to give the same.
