# Counting: how an object numbers the events of one partition

> *A program that sends numbered events by itself lets an object do the counting. This page says which number each event gets, what each end of a send does to the numbers, and what the first event of a new run says about the runs before it.*

> **Status:** specified, and built in .NET and in Rust. The rules rest on [decision 0140](../docs/decisions/0140-envelopes-counts-the-events-that-it-writes.md), points 1 to 8, and on [decision 0125](../docs/decisions/0125-spruit-can-send-events-and-number-them.md), points 7 and 9 to 13. How a number stands in an event is on [the page on the format](envelopes.md). The shared lists of steps are in [`testdata/envelopes/counting.jsonl`](../testdata/envelopes/counting.md). What a reader makes of the numbers is on [the page on the check](check.md).

## Terms

- **Object:** what counts for one partition. It is the writer of its runs.
- **Run:** a stretch of numbers from 1, with a random name of 128 bits. A run is **open** from the first call of the send function for one of its batches until it ends.
- **Batch:** the events that go out together. A batch is **open** from its beginning until it is **over**: ended, sent, or lost by COUNT-7.
- **Add function, send function:** the program's. The first puts one event into the client's own batch and says whether there was room. The second sends that batch, or a closing event.
- **Called:** the object has called the send function for this batch or closing event. Everything on this page hangs on it: before the call, nothing has gone out and nothing counts.
- **Greatest number:** 9,223,372,036,854,775,807 ([ENV-1](envelopes.md#the-fields)).

## What the object remembers

- **COUNT-1. The partition's id, and five things that change.** The object is made with the id, which never changes, and gives it back for each send. Apart from the batch and the calls in progress, it remembers these five beside it and nothing else:

  | It remembers | At the start |
  | --- | --- |
  | The open run, if there is one: its name, and the last number that was confirmed | None |
  | The earlier runs that the next new run has to name, 8 at most, in the order in which they ended | None |
  | Whether there were more than these 8 | No |
  | Whether the last thing for which the send function was called was a batch or a closing event, or that there was none | None |
  | The `source` of the last event in the last batch for which it was called | None |

  None of it is saved. A new object knows nothing of the runs of another one.

## Numbers

- **COUNT-2. Which run a batch belongs to.** If there is an open run, the batch belongs to it, and its first event gets the next number. Otherwise the batch begins a new run, and its first event gets the number 1.
- **COUNT-3. What each event says.** Within a batch, each event that is added gets the number after the one before. All events of a batch have the same `spruitconfirmed`: the number before the batch's first one, so 0 in a new run's first batch. The event with number 1, and no other, has `spruitended` if there are earlier runs to name (COUNT-8).
- **COUNT-4. What uses no number.** Within the same batch, the next event then gets the same number and the fields that go with it, if a number remains:
  - an event that is refused by [ENV-8](envelopes.md#what-a-sender-writes). The add function isn't called for it;
  - an event for which the add function says that there was no room;
  - an event after the one with the greatest number. There is no room for it, and the add function isn't called.

  After the first two, the batch goes on, and a later event can still be added if a number remains. If an event is to be refused and there is no number left either, it is refused: its mistake would stay in the next batch too.
- **COUNT-5. The numbers are used by the call, and by nothing else.** If a batch is over before its send function was called, nothing has changed: the object remembers what it did before the batch began, and the next batch gives the same numbers again. So it is if
  - the batch is ended without a send;
  - it is sent without an event in it. The send function isn't called;
  - the send is cancelled before the call.

  The program throws the client's batch away: its events have numbers that the next batch gives again. In the last two cases too, the batch is over: it can't be sent again, and the next one can begin. If the batch would have begun a new run, that run's name is forgotten, and the next batch draws another.

## How a send ends

- **COUNT-6. The send function is called once for a batch,** and there are two ends:

  | End | When | What it does |
  | --- | --- | --- |
  | **Confirmed** | Before the batch is ended: in .NET, the send function has returned a task, and that task has completed successfully; in Rust, its future has yielded `Ok` | The batch's last number is the run's last confirmed one. If it was the run's first batch, the object forgets the earlier runs, and that there were more. The run stays open, but not if that number is the greatest one: then the run is full, and it ends (COUNT-8) |
  | **Not known** | Every other end after the call: an error, an exception or a panic, a cancellation that the function reports, or a batch that is ended while its send is pending | The run ends, and is added to the earlier runs (COUNT-8) |

  - **Whichever comes first decides,** the end of the send or the end of the batch. What the send function says after the batch was ended doesn't count, also if the next batch is already being sent.
  - **A request to cancel decides nothing by itself** after the call. If the function ends well before the batch is ended, the batch is confirmed all the same.
  - **If the program waits for the send to finish, it learns which it was:** nothing went out (COUNT-5), *confirmed* or *not known*. So a program can tell a cancellation before the call from one after it. If the batch was ended while its send was pending, the answer is *not known*, also if the send function ends well after that. In which form the call says it is for each language: for .NET, [decision 0158](../docs/decisions/0158-how-a-send-in-dotnet-tells-what-became-of-its-events.md) has it, and for Rust [decision 0168](../docs/decisions/0168-how-a-send-in-rust-tells-what-became-of-its-events.md).
  - **A program tries again inside the send function,** as often as it likes. After *not known*, it doesn't send the client's batch once more: the run has ended.
  - **In Rust, dropping the send's future before the function is called changes no numbers.** Dropping it while the function is pending means *not known*. Both rules apply to closing events too.
- **COUNT-7. If the add function throws or panics,** the object can't know whether the event is in the client's batch. The batch is then over without a send: it takes no more events and can't be sent, COUNT-5 holds, and the next batch can begin at once. The program throws the client's batch away too. It doesn't have to end the object's batch first. In Rust, its mutable borrow has to end, as with every batch.

## What a new run says about earlier ones

- **COUNT-8. Every run that has ended is named,** also one that was closed. A run is added to the earlier runs when it ends, with these values, which `spruitended` gives in the form of [ENV-4](envelopes.md#what-a-reader-makes-of-an-event):

  | How it ended | Confirmed up to | Last number | Not known |
  | --- | --- | --- | --- |
  | A batch was *not known* | The number before the batch's first one | The batch's last one | All numbers of the batch, as one range |
  | A closing event was confirmed | The closing event's number | The same | None |
  | A closing event was *not known* | The number before it | The closing event's number | That number |
  | It was full (COUNT-6) | The greatest number | The same | None |

  - **Eight at most.** If there would be nine, the one that ended first is left out, and the new run's first event says that there were more. It keeps saying so until a first event is confirmed.
  - **They are named again until a first event is confirmed.** If the first batch of a new run is *not known*, its run is added behind those that it named. The next run names the latest eight of them, and still says that there were more, if there were.

## The closing event

- **COUNT-9. When there is one.** A program can end the run with one more call. If COUNT-12 allows the call and it isn't cancelled before the send function is called, it sends one closing event, with two exceptions: the send function was never called, or the last thing for which it was called was a closing event, however that one ended. In both, the call sends nothing and changes nothing.
- **COUNT-10. What it is.** It is an event of the form that [ENV-7](envelopes.md#what-a-sender-writes) gives. It gets its run, its number and its `spruitconfirmed` as the only event of a batch would. So after a run that ended as *not known*, or was full, it is the first event of a new run, with number 1, and names the earlier ones. Its `source` is the one that COUNT-1 remembers. It has no key.
- **COUNT-11. What it does.** COUNT-6 decides between *confirmed* and *not known*, and the following rules alone say what happens to the runs. If the closing event has number 1 and is confirmed, the object first forgets the earlier runs, and that there were more. With either end, this run is then over, and is added to the earlier runs by COUNT-8. If the call is cancelled before the send function is called, nothing has changed.

## Calls that are refused

- **COUNT-12. One batch at a time, and one call at a time.** Such a call changes nothing, and fails at once:
  - to begin a batch, or to send a closing event, while a batch is open or a closing event is being sent;
  - to add an event to a batch, or to send it, after it was sent or ended, or while it is being sent, or after its add function threw or panicked;
  - any call while another call on the object runs, also from within the add function, but for the two below. Two threads that take turns do no harm.

  **To end a batch is the one call that may come while another runs,** in two cases:
  - **during the batch's own send** (COUNT-6). From then on, that send is no running call any more: the next batch or the closing event can begin at once. When the send function ends later, it changes nothing in the object, and it doesn't let go of another call that is running by then;
  - **if the batch is already over** ([decision 0147](../docs/decisions/0147-ending-a-batch-that-is-over-does-nothing.md)). The call then does nothing, whatever else runs: a program ends a batch that it has sent as a matter of course.

  In .NET, the refused calls throw. In Rust, the compiler refuses most of them before the program runs. One it can't see: a program can catch the panic of its add function and then use the lost batch. Adding to it or sending it panics.

## An example

The object is new. `run 1`, `run 2` and so on stand for the random names.

| Step | The event's run and number | `spruitconfirmed` | It names |
| --- | --- | --- | --- |
| A batch with three events. It is confirmed | Run 1: 1, 2, 3 | 0 | Nothing |
| A batch with two events. It is never sent | Run 1: 4, 5 | 3 | |
| A batch with two events. Its send fails | Run 1: 4, 5 | 3 | |
| A batch with one event. Its send fails | Run 2: 1 | 0 | Run 1: confirmed up to 3, last number 5, not known 4 to 5 |
| A batch with one event. It is confirmed | Run 3: 1 | 0 | Run 1 as before, and run 2: confirmed up to 0, last number 1, not known 1 |
| The closing event. It is confirmed | Run 3: 2 | 1 | |
| A batch with one event | Run 4: 1 | 0 | Run 3: confirmed up to 2, last number 2 |
