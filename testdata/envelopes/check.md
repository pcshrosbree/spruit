# Lists of events for the check of lost and repeated events

> *111 small lists of events of one partition, with what the check has to give for each event. A function in Python works that out from the rules. The tests of .NET and of Rust play all of them.*

**The rules are on [the page on the check](../../spec/check.md),** CHECK-1 to CHECK-9. [`event_checker.py`](../../spikes/capture-cases/event_checker.py) follows them in Python, and [`check_checker_lists.py`](../../spikes/capture-cases/check_checker_lists.py) holds each list against it. If a library and a list disagree, the page decides, and not the list. Never change a line by hand: mend the function or the page, and run [`make_checker_lists.py`](../../spikes/capture-cases/make_checker_lists.py) again.

## A line

[`check.jsonl`](check.jsonl) has one list in each line, as an object in JSON. Each list begins with a new check.

| Key | Meaning |
| --- | --- |
| `holes` | The most holes that the check keeps for a run, in place of 16. A library's test needs a way to set it |
| `runs` | The most runs that it keeps, in place of 100. A library's test needs a way to set this too. It is always enough for an event's own run and those that the event names |
| `steps` | The events, in order. Each step has `event`, what comes, and `gives`, what the check says to it |
| `counts` | What the check has counted at the end: the events of each answer, and in `forgotten` how many runs it has forgotten. The page calls the answers `ordinary`, `cloud-event` and `failed` results of ENV-3 |

## An event

`event` is a text, or an object for an event of ours:

- `"ordinary"`, `"cloud-event"` and `"failed"` are the other three results of [ENV-3](../../spec/envelopes.md#what-a-reader-makes-of-an-event). For `"failed"`, a test can take any reason.
- An object has these keys:

  | Key | In the event | Meaning |
  | --- | --- | --- |
  | `run` | `spruitrun` | The run, as a small number. A test gives each number a name of its own |
  | `number` | `spruitnumber` | The event's number |
  | `confirmed` | `spruitconfirmed` | Its confirmed number |
  | `earlier` | `spruitended` | Only at number 1, and only if the event has a statement: the runs that it names, in its order. Each has its `run`, up to where it was `confirmed`, its `last` number, and in `unknown` the uncertain numbers, as pairs of a first and a last one |
  | `more` | `spruitended` | Beside `earlier`: whether the statement says that there were more runs |
  | `closing` | `spruitclosing` | Only for a closing event, and always `true` |

**The numbers can be as great as the format allows,** 9,223,372,036,854,775,807. A test has to read them as whole numbers of 64 bits.

## What the check gives

`gives` has the `answer` and the `findings`, in their order. The answer is `"new"`, `"came-before"` or `"cannot-tell"` for an event of ours, and the event's own text for any other. Each finding has `find`, its kind:

| `find` | Other keys |
| --- | --- |
| `"missing"` | The `run`, and the numbers `from` and `to`. `"or-failed":true` stands there if an event has failed before, and is left out otherwise |
| `"given-up"`, `"not-checked"` | The `run`, and the numbers `from` and `to` |
| `"more-runs"` | The `run` whose event says that there were more. On the page it is one kind of *not checked* |
| `"failed"` | None. On the page it is *can't tell*. Its place and its reason are those of the event |

## What the lists don't show

- **That the rules are right.** The function and the way with marks have one author. A third function, written by another author from the page alone, gave the same for all lists here and for 5,000 more. If the page is wrong, all three are.
- **What becomes of an event before the check.** An event whose numbers break the format is `"failed"` here. That a library gets there is for [the cases of the format](README.md).
- **The real limits,** but for a few lists written by hand. The others have 1 to 3 holes and 2 to 4 runs.
- **The place of an event, the reason why it failed, and what a finding says as text.**
- **The list of delivered events** (CHECK-11 to CHECK-15). It has [cases of its own](delivered.md). These lists give only what an event says of its number, and not its content. So an event that comes again stands here with its answer alone.
- **What an event costs** (CHECK-10).
- **A restart.** To the check, it is a new list.

## How the lists are chosen

Some are written by hand, for moments in which somebody could go wrong: the page's example, the 17th hole, the 101st run, the most that one event can name, and the greatest numbers. Eight more show, row by row, what the page's table says of a sender who means harm. The others are drawn from a fixed seed. Of 40,000 drawn ones, the script keeps up to three for each rule that `check_checker_lists.py --break` breaks, the shortest that notice it. There are 48 such rules, and each is noticed.

The check also works out each list a second time, in another way: not with ranges and one number for what was reported, but with a mark for each single number. Both have to give the same. Lists with great numbers are left out there.
