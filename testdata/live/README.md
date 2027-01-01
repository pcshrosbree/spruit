# Live cases

> *Reads of one partition from the hub, and reads that can use both Capture's files and the hub. Each case says what the hub holds, what happens there, and which stream has to come out. The events are invented, and the expected streams are written by hand from the specification. The tests of both libraries read each message of these cases. In both, an internal reader runs the whole streams of those that need the hub alone. Another reader runs those that read files first: in .NET all but two (both sources hold the event at the start's offset there, where .NET's read still goes on in the hub), and three of those that read the hub first, which give the same stream but for the reason of a switch; in Rust those that start at the earliest event, at or after a sequence number or an offset, or from the event of a checkpoint, without the eleven in which a live read looks into the files. Neither library runs every case yet, and the tests of each say which ones they leave out, and why.*

The cases in [`testdata/partition/`](../partition/README.md) read files only. These need a hub, or something that stands in for one in a test. The cases need no Azure, and no test has to wait for real time: it moves its own clock.

## A case

Each folder is a case:

| File | What it holds |
| --- | --- |
| `case.json` | What the program asks for, what the hub holds at the beginning, and what happens then |
| `events.json` | The events, in a form for people. Written by hand |
| `messages.jsonl` | The same events as the hub sends them: one line for each, with its number and the whole message in hexadecimal digits |
| `blobs/` | The Capture files, if the case has any |
| `expected.jsonl` | The stream that the reader has to give, written as in [the stream cases](../stream/README.md#a-case). Written by hand |

[`make_live_cases.py`](../../spikes/capture-cases/make_live_cases.py) makes `messages.jsonl` and `blobs/` from `events.json`. It also works the stream out again, with a small model of a hub and a reader, and compares it with `expected.jsonl`. The model gets each event of the hub from the finished message, through [`read_messages.py`](../../spikes/capture-cases/read_messages.py), and those of the files from `events.json`. After a change to an `events.json`, run it and commit what it makes. With `--check` it changes nothing, and reports what is out of date.

### `case.json`

`about`, `rules`, `wrong_reader`, `open`, `include_offset`, `start` and `first_checkpoint` mean what they mean in [a partition case](../partition/README.md#a-case). A `start` here is one of `earliest`, `newest`, `at_sequence_number`, `after_sequence_number`, `at_offset`, `after_offset` and `at_time`, or from a checkpoint, `after_event`, `at_event` or `after_undelivered_event`. For `newest`, the hub's events take the place of the files'. At a start at or after an offset, the reader looks for the event in the hub first, whatever `read` says, unless the hub can't be asked for that offset ([decision 0184](../../docs/decisions/0184-an-offset-that-the-hub-cannot-be-asked-for.md)). If it finds the event only in the files, that one counts. If both hold it, `read` says where the stream begins. New are:

| Key | Meaning |
| --- | --- |
| `read` | `live-first`: the read goes live as early as it can, with no limit on how far it may lie behind. It begins in the files only if the hub lacks its first event. `files-first`: it begins in the files if they hold its first event, and otherwise in the hub. When the files run out, it tries to go live at once, since it accepts no lag ([decision 0053](../../docs/decisions/0053-which-source-a-read-uses.md)) |
| `files` | The files that the listing gives at the beginning, in their order. A read that is `files-first` always has it. Without this key, the program has said that the hub has no Capture ([decision 0063](../../docs/decisions/0063-a-hub-without-capture.md)) |
| `hub` | What the hub holds at the beginning. `holds` has the numbers of the oldest and the newest event, or is `null` if none is left. `last_given` is the last number that the hub has given to an event of this partition, whether the event is still there or not, and −1 if there never was one. With `brings`, no receiver gets an event above that number yet, although the hub holds it, and its answers go by it. That lasts until a step with `arrives`. With `at_first`, an object with a `holds` and a `last_given` of its own, the hub is as that says until the stream has given its first event, and from then on as the other keys say. `last_given` can then be lower than before, as when the hub's answers are old |
| `steps` | What happens, in order. Each step is an object with one key, or with `ages_out` beside `arrives` or `link_breaks`. Beside `arrives`, there can also be `loses` and `brings` |
| `lines_at_rest` | How many lines of `expected.jsonl` there are each time the reader rests: before the first step, and after each step. A read that has ended by itself rests no more |
| `unread` | Present when the error is `offset-not-found`, as in [a partition case](../partition/README.md#a-case) |
| `other_number` | Present when the error is `offset-not-found` and the start has a number: the number of the first event that the reader met with that offset and another number, which the error has to give, or `null` if it met none. It can be an event of the hub |
| `other_event` | Present when the read ends with `position-mismatch`: the `seq`, `offset` and `enqueued` of the hub's event under the checkpoint's number. The error has to give it, the checkpoint's event, and `live` as the origin, and nothing of their contents. At a start at the earliest event, it is the hub's first event, if the files' first one has the same number and another time. At a start at a number or at a time, it is the hub's newest event, if its number is below one in the files. At a number, it can also be the hub's newest event if that is another one under the number that is compared, or its first one from there on, if that is another one under the number of the files' first one from there on. At a time, it can also be the hub's event that shows another history: its newest one, or its first one at that time or later ([decision 0165](../../docs/decisions/0165-events-that-are-gone-at-a-start-at-a-time.md)). It is absent if the partition never had an event at the hub, and the error has to say that. At a resume whose files go on with an event of an older hub, it is that event of the files, and the error gives `files` as the origin ([decision 0177](../../docs/decisions/0177-a-resume-in-the-files-and-the-hub.md)). In a live read that has lost its place, it is the first event in the files that shows that the numbers have begun again, and the error also gives the last event that the program has had, and `files` as the origin. It is the same if the files have another event under the number of that last one: then it is this event of the files. Or it is the hub's next event, if that has a lower number than the files' next one and is much later. The error then gives both of these, each with its origin (ITEM-18, "A lost place"). The error then gives the sequence number, offset, enqueued time and origin of each of the two. If Capture has stalled, `other_event` identifies the hub event that first revealed the disagreement. The error gives the sequence number, offset and enqueued time of that event and the reference at that check, names `live` as the disagreeing origin and omits both events' contents |

| Step | What happens |
| --- | --- |
| `arrives` | The next events come to the hub, up to this number. At a start at a number, the hub's answers may not have reached as far as the files yet, so that the reader asks again. Then the test's clock moves on to the reader's next question, and no further. The hub answers that one by what it holds after the step. The test sets the answer time longer than all these waits together |
| `ages_out` | The hub removes its oldest events, up to this number |
| `arrives` and `ages_out` | Both happen before the open receiver gives any of the new events. First these come, up to the number of `arrives`. Then the hub removes its oldest events, up to the number of `ages_out`. So the receiver never gives those that came and went. The order of the two keys in the file doesn't count |
| `arrives` and `loses` | As with `ages_out`, but the hub loses this one event alone, and keeps the older ones, as after compaction. No receiver gets it from now on, and no answer names it. It is never the newest event. If no new event comes, `arrives` has the last number again |
| `arrives` and `brings` | The hub holds the events up to the number of `arrives`, and its answers go by them. But every receiver, the open one and each new one, gets only those up to the number of `brings` so far, as when it is slow. The next step with `arrives` ends that, unless it has a `brings` of its own. All that a step says happens at once, before any receiver gives anything and before the hub answers: first the new events come, then the hub removes or loses what the step names, and then the new `brings` holds, or none. So an event that a receiver didn't bring yet can be gone too. A receiver with nothing more to give up to that number waits. An event can be lost before any receiver has got it, and so the reader can know its number from an answer alone |
| `link_breaks` | The open receiver ends, without a reason from the hub. While no receiver is open, the next events come to the hub, up to this number. It is never lower than the last number that the hub had given before, and the same if none come. The hub loses nothing, unless the step has `ages_out` as well. Then the test's clock moves over the reader's wait before its next try, until a receiver is open again, and no further. The first try to open succeeds |
| `link_breaks` and `ages_out` | As above. Once the events of `link_breaks` have come, and before a receiver is open again, the hub removes its oldest events, up to the number of `ages_out` |
| `file_comes` | Capture has written this file. By now, the reader has checked the hub: it does that as soon as the files that it has listed have run out. The listing has the new file from now on, behind the others. Then the test's clock moves on until the reader has listed the files to the end once, and no further. No other time runs out meanwhile: the test sets the silence times and the answer time longer than the wait between two listings. If the read is live, only the listing changes: it has the new file from now on, the clock stands still, and the reader need not list the files |
| `time_runs_out`: `silence-of-the-live-link` | Nothing comes for that time, and nothing changes at the hub. The test moves its clock from one wait of the reader to the next, until the time is over and the reader has done what it does then. If the reader opens a new receiver, that includes the answer time. The hub answers each question at once |
| `time_runs_out`: `answer-time` | One of four things lasts for that time. At the end of the files, a check has opened the hub, and its receiver brings nothing: then the reader asks the hub for its newest event ([decision 0192](../../docs/decisions/0192-the-reader-asks-the-hub-if-a-check-brings-nothing.md)). After `link_breaks`, the new receiver brings nothing. After `silence-of-the-files`, the receiver that is open brings nothing: the first one, and with a second such step the next one ([decision 0187](../../docs/decisions/0187-before-a-switch-after-a-stall-calls-events-lost.md)). Or, at a start, the hub's answers don't reach as far as the files, and the reader asks again. The test lets one answer time pass, and then lets the reader finish what follows. The hub answers each question at once, and nothing changes there |
| `time_runs_out`: `silence-of-the-files` | That time runs while the reader waits at the end of the files, once it knows that the hub has held a later event than they do. An event that has come since its last check, it finds with the next one. If it knows of no later event, the test lets that time go by all the same, and the stream has no new line. Checks that bring nothing meanwhile end as after `answer-time`, and the silence stands still during them. No file comes, and nothing changes at the hub. The test moves its clock from one wait of the reader to the next, up to the end of this time, and each time it lets the reader finish what it does then. Before the end, the stream has no new line. The wait between two listings is shorter than this time. At the end, the reader checks the hub once more. That answers at once, unless the hub holds nothing any more. Then the receiver brings nothing, and the next step says what happens. Whether the reader lists the files again before that is its own matter |

### `events.json`

- **`events`:** each event once, with a `note`, its `seq`, `offset`, `enqueued` time in whole milliseconds, `properties` (texts only) and its `body` in hexadecimal digits. The files and the hub take theirs from this one list, so an event is the same in both, but for its `message`.
- **`message`,** in an event: present if its message is not an ordinary one (below).
- **`other_events`:** present if the hub has another event under a number. Then the hub has this one, and not the one in `events`.
- **`files`:** for each Capture file its blocks, each a list of numbers. A file that comes only with a step stands behind the others.

If a number is missing between two events that the hub holds, or between two in a file, the hub has left it out. A number below them can also be one that the hub has removed.

`message` has either a `damage`, alone or with a `number`, or one or more of these:

| Key | Meaning |
| --- | --- |
| `annotations` | More annotations, behind the hub's own: a list of pairs, each a name and a value |
| `properties` | The application properties, as such a list. `properties` beside `message` is then empty |
| `fields` | The values of the properties section, in AMQP's order |
| `number` | The sequence number in the message, if it isn't `seq`. `seq` then says only where the message stands: behind which one the hub gives it, and which number a step or `holds` means |

A name or a value is an object with one key, its AMQP type: `string`, `symbol`, `long`, `null`, `binary` (hexadecimal digits), `boolean` (the byte, so 2 is neither true nor false) or `char` (the number). `string_hex` and `symbol_hex` give the bytes of a text, which can then be wrong. `raw` gives the whole encoded value.

`damage` says what is wrong. With the last four, the message can be read, and at least one of its number, time and offset cannot be used. With all others, a part of the message is missing, too many, of the wrong type or in the wrong place, and the reader does not read on behind the fault ([EVENT-20](../../spec/event-model.md#what-cannot-be-kept)):

| `damage` | What is wrong in the message |
| --- | --- |
| `value-past-the-end` | The value of the only property claims more bytes than there are |
| `unknown-type` | The value of the only property has a type that AMQP does not have |
| `second-annotations` | The annotations are there twice |
| `sections-out-of-order` | The properties section stands behind the application properties |
| `section-of-the-wrong-type` | The application properties are a list with a key and its value, and no map |
| `key-without-a-value` | The map of the application properties counts three: a key, its value, and a key |
| `bytes-left-over` | The map of the application properties counts two, and a key stands behind them |
| `fault-in-the-annotations` | An annotation behind the hub's own claims more bytes than there are |
| `count-too-high-in-the-annotations` | The map of the annotations counts one entry more than it has |
| `count-too-low-in-the-annotations` | The map of the annotations counts one entry less than it has |
| `fault-in-the-footer` | A value in the footer, behind the body, claims more bytes than there are |
| `fault-before-the-number` | The properties section stands before the annotations |
| `fault-before-the-time` | An annotation between the offset and the enqueued time claims more bytes than there are |
| `offset-twice-before-the-fault` | The offset is there twice. An annotation behind the second one claims more bytes than there are |
| `offset-not-utf8` | The offset is a string whose bytes are not UTF-8 |
| `no-time` | The enqueued time is missing |
| `number-twice` | The number is there twice |
| `time-and-offset-twice` | The offset is there twice, and behind that the time is too |

### `messages.jsonl`

Each message is whole: all its sections one after another, without the frames in which AMQP carries them. The digits are lowercase. A message has the message annotations, the application properties if the event has any, and one data section. The annotations are those that a hub without a second region sent in our runs, in the same order and with the same AMQP types. An event with a `message` differs from that as `events.json` says. Nobody has seen such a message from a hub: they are made up ([decision 0113](../../docs/decisions/0113-a-live-message-that-is-wrong-inside.md)).

## Running a case

1. Give the reader a hub that behaves as [the table below](#what-the-hub-does) says, and the files as in [a partition case](../partition/README.md#running-a-case). Open the read as `case.json` asks.
2. Take each item as soon as there is one, and write it as a line of the canonical form. What the lines leave out, such as that no batch is empty, [is checked apart](../../spec/stream-items.md#comparison).
3. When the reader rests, compare the number of lines with `lines_at_rest`, and then do the next step. So a reader that holds an item back until something else happens fails. After the last step, when it rests again and the number is right, cancel the read. The cancellation is not part of the case: `expected.jsonl` has an `end` line only if the read ends by itself.
4. Compare the lines as in [the stream cases](../stream/README.md#running-a-case).
5. If the library gives checkpoints, compare the one right before the first event with `first_checkpoint`, or the one at the end if no event comes. If the case has `other_event`, check the error too. If the read ends with `offset-not-found`, check the files in `unread` as in [a partition case](../partition/README.md#running-a-case). If the start has a number, also check `other_number`, and that the error gives nothing else of the event with that number.
6. Check that no receiver is still open once the read has ended.

**The reader rests** when the program's request for the next item is open, and the reader has at least one call open at a stand-in, and every such call can be answered only by a step: a receiver with nothing more to give, or a wait on the test's clock, such as the one before the reader lists the files again. Read this from the calls that are open, and not from what threads do. The hub, the storage and the clock of the test share one small counter for it. This is exact for a reader that does one thing at a time. If a reader has several tasks, one can be ready to go on while another waits at a stand-in. A test in Rust can run such a reader on a runtime with one thread, let it do all that it can, and look at the calls only then. .NET has no such means for this library: after each wait, it goes on in the thread pool. There, a reader with several tasks has to report each of them to the counter. If a test does take a step too early, `lines_at_rest` shows it, as long as the reader still had a line to give. Only the steps `file_comes`, `time_runs_out` and `link_breaks` move the clock, and `arrives` while a start at a number still asks the hub, each as far as its row says. Without them, a reader that waits for the clock alone gets nothing more. In a case without `time_runs_out`, the test sets the silence time of the live link and the answer time so long that neither runs out. If a reader never rests, the test fails by its own time limit.

**Run each case twice:** once with a hub that hands over one event at a time, and once with one that hands over all it has. The stream has to be the same.

A case does not say by which place the reader opens a receiver, nor how often. In the cases that begin at the newest event, the reader has to learn which event that is, so it asks the hub. At the earliest event, if there are files, it has to learn whether the hub holds an event with a lower number. If the first events of both have the same number, it compares their times (decisions [0062](../../docs/decisions/0062-another-event-under-the-same-number.md) and [0098](../../docs/decisions/0098-when-only-the-offset-differs.md), point 6). At a sequence number, if there are files, it compares the number with the first event of each origin that holds one. A gap item comes if the number is lower than all of these. It also comes if the first event comes from the hub with a greater number, and the hub's oldest number is no lower than the wanted one by then ([decision 0161](../../docs/decisions/0161-a-second-question-to-the-hub-at-a-start-at-a-number.md)). There is one exception: when the reader looked for the start, the hub's oldest number was already that of the files' first event behind the wanted number, or a higher one. Then that number alone brings no gap item, unless the files hold no event below the wanted number ([decision 0164](../../docs/decisions/0164-a-start-at-a-number-in-the-files-and-the-hub.md), point 4). At a time, if there are files, it goes by the events right before and at that time in both origins, and in some cases needs nothing from the hub ([ITEM-19](../../spec/stream-items.md#starts-and-resumes), "A time T"). In `at-the-next-number` and `at-a-number-further-ahead`, a reader that opens a receiver right at the wanted number is refused, and has to ask too. One that opens at the newest event and passes it over is not refused, and that is what decision 0161 asks for.

## What the hub does

"Measured" means that we saw it in [one run](../../spikes/results/hub-run.md), on one Standard namespace. It is no promise of the service. "Assumed" means that no run shows it.

A receiver stays open from step to step unless `link_breaks` ends it, and goes on right behind the last event that it gave. If events arrive, it gives them. The answers to a question follow what the hub holds at that moment. A refusal ends the opening, with the condition in the table.

**A stand-in fails the test if it is asked for a place that this table does not cover,** and does not guess.

| The receiver opens | Events are held | None is left | There never was one |
| --- | --- | --- | --- |
| At the beginning, which is after the offset −1 or after the number −1 | The oldest one held comes first. Measured | It waits. Measured for the offset, assumed for the number | It waits. Measured for the number, assumed for the offset |
| From a number up to `last_given` | The first event held that has this number or a greater one. Measured | It waits. Measured | Can't be |
| After a number up to `last_given` | The first event held that has a greater number. If there is none, it waits. Measured | It waits, and gets the next event that comes. Measured after the last number | Can't be, but for −1 (above) |
| From or after a number greater than `last_given` | Refused, with the condition `com.microsoft:argument-error`. Measured from the next number, and from and after one 1,000 beyond the last. Assumed for all others | Refused. Assumed | Refused. Measured from 0, assumed for all others |
| From or after the offset of an event | As from or after that event's number. From it: measured once, in [spike C](../../spikes/results/spike-c.md#a-start-at-a-position-the-hub-no-longer-keeps), with one client that does not show what it asks for. After it: assumed. If the hub holds two events with that offset, the first of them counts: assumed | The same. Assumed | Can't be |
| After an enqueued time | The first event held with a later time. Measured. The hub left out events with exactly that time, so a reader that wants them asks for a time before it. If the hub's clock went back between two events, the same holds: assumed | It waits. Assumed | It waits. Assumed |
| After the newest event, by the hub's own filter for that | The next event that comes. Assumed | The same. Assumed | The same. Assumed |

| Asked for its oldest and newest event, the hub answers | |
| --- | --- |
| Events are held | The numbers of both, and the offset and the time of the newest. Measured |
| None is left | The number of the last one for both, with its offset and time. Measured |
| There never was one | −1 for both numbers, the offset `-1`, and no time. Over AMQP, "no time" is a timestamp of 0. Measured |

The answer over AMQP also says whether the partition is empty. In [another run](../../spikes/results/renewal-run.md#isempty-was-true-while-events-were-left) that was true while events could still be read, so no case rests on it.

**Only one case needs a receiver to open** at a number that is missing between two events that the hub still holds: `at-a-number-in-a-hole-of-files-and-hub`. No run shows what the hub does there. The case assumes that it goes on with the next event. Nor does one need a start at an offset that never belonged to an event of the hub. The run has some of those.

## What the cases do not cover

- **How each AMQP type is converted** ([EVENT-9](../../spec/event-model.md#property-values)), but for those that the cases on wrong values have.
- **An unreadable message whose event the files give afterwards** ([ITEM-18](../../spec/stream-items.md#gap-items), "An unreadable event").
- **An event that the reader remembers from a check at a switch,** and that it then reports from the hub as unreadable. An event that the search for an offset has found in the hub is in the cases.
- **Which event an error names,** when the number, the time or the offset cannot be used.
- **A wrong value inside a body,** which stays as it is.
- **What the log and the metrics say,** such as how often a dropped value is counted, and a program that stops at a gap item. Here every program goes on.
- **The checkpoint after a gap item,** but for the one before the first event. An unreadable event changes none.
- **A read that goes from live to files** because the link is silent, or because the hub refuses the place; files there that have another event under the number of the hub's next one, or that can't be read; a lag other than zero; and a check that gets no answer.
- **More about Capture that has stalled:** a file that comes just before the time runs out, or after the switch; a hub that gives no useful answer, or refuses the place, at the switch; a receiver that breaks there; and a last listing that fails.
- **Where the receiver opens at a switch.** Eighteen cases fail if the reader goes live immediately after the last event in the files without checking that the hub holds it: `caught-up-and-the-hub-lacks-the-event`, `caught-up-and-the-hub-has-another-event`, `caught-up-and-only-the-offset-differs`, `caught-up-and-only-the-offset-differs-and-the-hub-is-ahead`, `at-an-offset-and-a-check-finds-another-event`, `a-file-comes-with-the-remembered-event`, `a-file-comes-behind-the-remembered-event`, `a-file-has-another-event-under-the-remembered-number`, `the-files-fall-silent-and-an-event-comes-after-a-mismatch`, `the-files-fall-silent-and-the-hub-lacks-the-event`, `the-files-fall-silent-and-the-hub-has-another-event`, `resume-and-the-files-fall-silent-before-the-hub`, `the-files-end-and-the-hub-has-lost-every-later-event`, `the-files-end-and-the-hub-names-their-last-event`, `the-hub-loses-the-event-that-it-has-shown-at-the-start`, `the-files-fall-silent-and-the-hub-holds-nothing`, `the-files-fall-silent-and-an-event-comes-while-the-switch-waits` and `the-files-fall-silent-and-a-file-comes-while-the-switch-waits`. After the new file, the one that starts at an offset and the two whose names begin with `a-file-comes` also fail for a reader that stays in the files, but not for one that goes live without a second check. In the last three, the hub has removed its events before the reader checks it again, and in the three before them, already before its first check. `the-files-fall-silent-and-the-hub-lacks-the-event`, `the-files-fall-silent-and-the-hub-has-another-event` and `resume-and-the-files-fall-silent-before-the-hub` don't show whether the reader checks the hub again at the end: the hub hasn't changed, so a reader that goes by its first answer gives the same stream. In all others that go live after `caught-up`, a reader that opens right behind the last event of the files gives the same stream. So a library's own test should look at that place too ([ITEM-18](../../spec/stream-items.md#gap-items)).
- **After a break:** a hub that has another event under the number of the last one; one that refuses the place or stays away; one that brings nothing, and names a lower number or gives no answer; how long the reader tries, and what the retry strategy hears; a break right after a switch at which only the offset differed; and a second break. In four of the twenty-one cases here, the hub gives the last event again, so a reader that doesn't check that gives the same stream. A library's own test should look at that place too ([ITEM-25](../../spec/stream-items.md#the-connection-to-the-hub)).
- **A hub that gives no useful answer** at a jump in the numbers.
- **A hub that removes events between its answer and its first event,** when the files' event comes out first. A library's own test has to look at that.
- **A hub that has another event under the number of its newest one,** when the reader opens it at a start. No step changes what the hub has given. A library's own test has to look at that.
- **A resume in a read that has files** and goes on *at* an event; one whose hub brings nothing, refuses the place, or has confirmed the checkpoint's event and lost it; and one with a file that can't be read. When a gap item is due, a restart right behind it is not in the cases either. A library's own test has to look at those.
- **More about events that the reader remembers:** one whose time or offset can't be used, but for the hub's first one at a start at the earliest event; two events that the hub itself shows under one number, also behind a gap item without a next event; what a hub had named before it disagreed, once it agrees again, or in an answer that a look has refuted; a refused place while an event is remembered; an event that only the hub's newest number has shown, and that a later file lacks or has with another time, since that hangs on how often a reader asks the hub; two events of one kind from several lost places or switches; and a second event of the files from a later look. A library's own test has to look at those ([decision 0191](../../docs/decisions/0191-more-events-are-remembered.md)).
- **A slow program,** and how much may wait in memory.
- **A wrong or late answer** about the newest event.
- **A start at a time** in a read that is live first and has files, one in a read with files that hears nothing from the hub, one whose hub names less after a silence than it had named before, one whose question to the hub fails or gets no answer, and one at which an earlier answer alone shows the loss. Nor one after which the hub refuses the last event of the files: it ends before them, and they also hold the event right in front of their first one. Nor one whose hub's clock went back, so that its newest event is before that time although it has come as far as the files.
- **A probable match at a start at or after an offset.** Three at a resume and three at a switch are in the cases ([ITEM-18](../../spec/stream-items.md#gap-items)).
