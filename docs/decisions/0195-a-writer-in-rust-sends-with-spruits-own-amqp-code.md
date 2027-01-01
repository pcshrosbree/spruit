# 0195. A writer in Rust sends with Spruit's own AMQP code

> *When Spruit gets a writer for Rust, it sends with code of its own, on the AMQP code under the live reader, and not through Microsoft's client. So it sees the hub's own answer to a send, whenever one comes. In .NET, Microsoft's client does the sending, as decided before. Neither writer is built, and the readers come first.*

- **Status:** Accepted
- **Date:** 2027-01-01
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0125](0125-spruit-can-send-events-and-number-them.md), for Rust: that it is open what sends (points 20 and 21)
- **Adds to:** [0160](0160-rust-speaks-amqp-itself.md), which left the writer to a later decision
- **Issue:** none

## Context

**A writer that numbers events has to know what became of each send.** By 0125, point 11, a send ends as *stored*, as *refused before it got a number*, or as *not known*. The numbers of the next events rest on that, and so does what a reader calls missing. If a lost batch counted as stored, the sender would never hear of the loss.

0125 left open what a writer in Rust sends with: Microsoft's client for Rust, or an AMQP sender of Spruit's own. The choice was to wait for Rust's live reader, since the sender would stand on the same code. That reader has now [read from a real hub](../../spikes/results/rust-second-read-run.md).

**Microsoft's client can't stand in one program with Spruit's reader of Capture files today,** from its version 0.16.0 on. 0125, point 20, has the reason.

## Decision

1. **A writer in Rust sends with code of Spruit's own.** It stands on the AMQP code of record 0160, and uses the reader's ways to connect, to sign in, to renew a token, and to wait between tries.
2. **Only the hub's *accepted* counts as stored.** If the answer to a try is lost, nobody can ask the hub about it later. So the batch is sent again as it was, or the send ends as *not known* (0125, points 10 and 11). If the hub refuses a batch and Spruit doesn't try again, the send is *not known* too, since an earlier try may have been stored. What the hub's other answers mean is settled with the writer's design.
3. **The four conditions of 0160, point 3, hold for the sender too:**
   - Its design is reviewed for correctness and for security before it is written.
   - A fuzz target covers what the hub sends to a sender.
   - Every command that Spruit writes is compared in tests with what an AMQP library writes for the same values, the form of a batch included.
   - A run against a real hub comes before Spruit says that its Rust writer works.
4. **Two more, since a writer can do more harm than a reader:**
   - **What waits to be sent is bounded.** The size of a batch, and the number of batches without an answer, have fixed limits (0125, point 9). A hub that allows no send, or never answers, can't make the writer's memory grow. The program waits instead.
   - **A send goes only where it belongs:** to the hub that the program named, and to the partition that the writer chose by 0125, point 8. That holds after a break and on a new connection too. Another try carries the same batch to the same partition (0125, point 10).
5. **The order of work doesn't change.** Nothing of it begins before the main path of reading is done in both languages, and .NET's writer comes first. The first release waits for .NET's writer alone.
6. **In .NET, nothing changes:** Microsoft's client does the sending.

## Consequences

- **The writer sees each answer that comes as the hub gave it,** and each try is its own.
- **One set of rules** for connections, tokens, waits and errors serves reading and sending in Rust, and a program gets one AMQP code for both.
- **A mistake in it is Spruit's alone, and weighs more than one in a reader:** it can store wrong events. Points 3 and 4 are there for that.
- **It is more code to keep.** By a guess, a quarter to a third of what the receiver's connection has. Nobody has measured it.
- **The two languages send in different ways.** The format, the rules for counting and the shared cases hold them together.
- **Until there is a writer,** a Rust program can number its events with Envelopes and send them with a client of its own.

**Not settled here:**

- **The form of a batch.** We have found no page of Microsoft's for Event Hubs that describes it. A run has to show that the hub takes ours, and how large one may be.
- **What a busy hub answers to a send.**
- **Whether a program that reads and sends shares one connection.** At first, the writer has its own.
- **When a writer in Rust is released.**

## Alternatives considered

- **Microsoft's client for Rust.** Others use it too and can find its faults, and both languages would send through Microsoft's clients. But our writer would learn of a send only what the client tells it. A program would have two connections, with two ways to sign in and to try again, and a second AMQP library. And today it can't be used beside Spruit's reader of Capture files.
- **To decide later.** Nothing waits for the decision. But the reader's code is being built now, and it helps to know that a sender will stand on it.
