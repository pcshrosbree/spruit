# Lists of steps for the object that counts events

> *291 small lists of calls to the object that numbers the events of one partition, with what each call has to give. A function in Python works that out from the rules. The tests of both languages are to play these lists, and Rust leaves out those that its compiler refuses. No library plays them yet.*

**The rules are on [the page on counting](../../spec/counting.md),** COUNT-1 to COUNT-12. [`event_counter.py`](../../spikes/capture-cases/event_counter.py) builds them in Python, and [`check_counting_lists.py`](../../spikes/capture-cases/check_counting_lists.py) holds each list against it. If a library and a list disagree, the page decides, and not the list. Never change a line by hand: mend the function or the page, and run [`make_counting_lists.py`](../../spikes/capture-cases/make_counting_lists.py) again.

## A line

[`counting.jsonl`](counting.jsonl) has one list in each line, as an object in JSON:

| Key | Meaning |
| --- | --- |
| `limit` | The number that takes the place of the greatest one, so that a run is full after a few events. A library's test needs a way to set it |
| `misuse` | `true` if the list has a call that Rust's compiler refuses. Otherwise the key isn't there. **Rust leaves these lists out,** and .NET plays them all |
| `steps` | The steps, in order. Each has `do`, what the program does, and `gives`, what follows |

**Each list begins with a new object.** `add`, `send`, `end` and `late` are about the newest batch, the last one for which `begin` gave `"open"`, also when it is over. A step that gives `"throws"` changes nothing, but for an `add` whose own function threw.

| `do` | What the program does | `gives` |
| --- | --- | --- |
| `{"begin":null}` | Begins a batch | `"open"`, or `"throws"` |
| `{"add":"fits","source":"a"}` | Adds an event with this `source`. The value says what the add function answers, if it is called: `"fits"`, `"no-room"`, or `"throws"` for an exception or a panic. With `"refused"`, the event itself has a mistake, and the object has to find it. *For example,* its `type` is empty | The event's fields, or `"no-room"`, `"refused"` or `"throws"` |
| `{"send":"ok"}` | Sends the batch. The value says how the send function ends, if it is called: `"ok"`, `"fails"`, or `"pending"` if it hasn't ended yet. With `"cancelled-before"`, the send is cancelled before the function is called | `"confirmed"`, `"not-known"`, `"pending"`, `"not-called"` or `"throws"` |
| `{"late":"ok"}`, `"fails"` | The send function that is pending ends now | `"confirmed"` or `"not-known"` |
| `{"end":null}` | Ends the batch, as at the end of a `using` block in C#. In Rust, the future of a pending send is dropped, or the batch goes out of scope. If the batch was sent or ended already, Rust has nothing to do | `"not-known"` if its send was pending, otherwise `"ended"` |
| `{"stale":"ok"}`, `"fails"` | A batch was ended while its send was pending, and only now does that send function end. The next batch may be open or being sent by then. If there are several such sends, it is the oldest one. In Rust, its future is gone, so there is nothing to do | `"too-late"`: it changes nothing. The call that sent the batch tells the program *not known*, also at `"ok"` (COUNT-6) |
| `{"old":"end"}`, `"add"`, `"send"` | The same calls on the batch before the newest one. It is over. *For example,* its add function threw, and the program began the next batch inside the old one's `using` block. `add` is with an event that fits. All three need the old batch itself, so Rust can't play them | `"ended"` for `end`, also while the newest batch is being sent (COUNT-12). Otherwise `"throws"`. The newest batch isn't touched |
| `{"close":"ok"}`, `"fails"`, `"cancelled-before"` | Ends the run with a closing event. The value says how its send ends, or that it is cancelled before the call | The event's fields, `"not-called"` or `"throws"` |

## How a test plays a list

- **Not every `gives` comes back from a call.** `"ended"`, `"too-late"`, and `"not-known"` at `end` say what has happened to the batch. Ending a batch returns nothing, so a test sees it only in the steps that follow, if the list has any.

- **How often the program's functions are called.** The add function is called once for an event without a mistake, if the batch is open, isn't being sent and has a number left. The send function is called once for each batch that gives `"confirmed"`, `"not-known"` or `"pending"` at `send`, and once for each closing event that goes out. In every other step, neither is called. So a test counts the calls for each step.
- **`"not-called"`** means that the send function wasn't called, and that the call ends without an error, or as cancelled for `"cancelled-before"`.
- **`"fails"`** is any end but a good one: an exception, a panic, or a cancellation that the function itself reports. A test can take one kind, and should try each somewhere.
- **`"pending"`:** a test needs a send function that it can hold and let go. In both languages, a `send` that gives `"pending"` is over only once that function has been called. If `{"send":"pending"}` gives `"throws"` or `"not-called"`, the function isn't called, so a test doesn't wait for it. In .NET, keep the task of the call. At `late`, let the function go and wait for the task. At `end`, end the batch while the function is held. At `stale`, let the oldest one go whose batch was ended, and wait until its end has been dealt with. In Rust, drive the future until the function has been called. At `late`, let the function go and drive the future to its end. At `end`, drop the future.
- **`"throws"`** means that the call throws in .NET. A list without `misuse` has it only where the add function threw, and where the program then uses the batch that was lost. In Rust, both are panics. A test catches the panic from calling `send` on a lost batch or from polling the future it returns, also at `"cancelled-before"`. A batch that is lost still borrows the object there, so a test drops it before the next `begin` or `close`, unless a `send` has used it up already.

## The fields of an event

| Key | In the event | Meaning |
| --- | --- | --- |
| `run` | `spruitrun` | The run, as 1, 2, 3 and so on in the order in which they begin, since its real name is drawn |
| `number` | `spruitnumber` | The event's number |
| `confirmed` | `spruitconfirmed` | Up to where the run was confirmed before this batch |
| `earlier` | `spruitended` | Only at number 1: the earlier runs that it names, the one that ended first at the front. Each has its `run`, up to where it was `confirmed`, its `last` number, and in `unknown` the first and the last number whose fate isn't known, or `null` if there is none |
| `more` | `spruitended` | Only at number 1: whether there were more than the 8 that it names |
| `closing` | `spruitclosing` | Only for a closing event, and always `true`. In the event it is the text `true`. Its `type` is `spruit.run.closed`, its content type `application/json` and its body `{}`, and it has no key |
| `source` | `source` | Here only for a closing event. Any other event has the `source` of its `add` |
| `batch` | None | Only for a closing event: whether its send was `"confirmed"` or `"not-known"` |

An event with number 1 always has `earlier` and `more` in the list. If there is nothing to name, they are `[]` and `false`, and the event has no `spruitended`.

**How a test gets from a run's name to its number.** Here, a closing event counts as a batch of one event. Only a batch that would begin a new run draws a name. If its send function is never called, it begins no run, and the next batch has the same `run` in the list. But the library draws another name for that one (COUNT-5). So:

1. *If the list's `run` has a name already,* the event has to have that name.
2. *If not,* the event has to have a name that no run has yet, and all events of its batch the same one.
3. *Once the send function is called* for that batch, the run has this name for good, however the send ends. If it is never called, a name that was drawn for this batch no longer stands for the list's `run`. The test can keep it aside, and check that the next batch that begins a run draws another. The name of a run that was open before stays.

The names in `spruitended` are always of runs that have one.

## What the lists don't show

- **That the rules are right.** Three functions were written apart from each other from the same page, and agree. If the page is wrong, all three are. Only two of them know the steps `stale` and `old`, and in one of these the end of an old batch was brought up to today's COUNT-12 by hand.
- **A batch that is ended when its send has just ended well,** but before anybody has looked. By COUNT-6 it is confirmed.
- **Calls at the same time:** a call from within the add function or the send function, or from two threads at once (COUNT-6 and COUNT-12).
- **In Rust, what its compiler refuses.** Six of the broken rules below are noticed only by lists with `misuse`: two batches at once, a closing event beside an open batch, and the four about an old batch. Others may show less in Rust than in Python, where a step has nothing to do.
- **A closing event that is given up while its send is pending** (COUNT-6).
- **The partition's id,** and that the object gives it back for each send (COUNT-1).
- **Which mistakes the object refuses,** and how the fields are written. [The cases for the format](README.md) show that.
- **That a run's name is random,** or that two objects have two names.
- **What the error says** when a call throws or panics, and what the program gets of an error that its own function threw.
- **A request to cancel after the call.** By COUNT-6 it decides nothing by itself.
- **Numbers near the real greatest one.** `limit` is 9 at most here, so an overflow doesn't show.
- **How much the object remembers.** COUNT-1 allows it 8 earlier runs. The function in Python keeps them all.

## How the lists are chosen

Some are written by hand, for places where somebody could go wrong. The others are drawn from a fixed seed. Of 60,000 drawn ones, the script keeps up to three for each rule that `check_counting_lists.py --break` breaks, the shortest that notice it, and up to three more with misuse. There are 60 such rules, and each is noticed.

The check also works out each list a second time, in another way: not with counters, but from the history of what was sent and how that ended. Both have to give the same.
