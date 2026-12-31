# 0173. How a program uses the check for repeats and losses, and how it compares events

> *The check for missing and repeated events gets a package of its own, `Spruit.EventCheck` and `spruit-event-check`. It wraps a read, and leaves an event out only if this read has already delivered the very same one. It compares events by a hash with a secret key, over one written form that .NET and Rust share. This part isn't built.*

- **Status:** Accepted
- **Date:** 2026-12-30
- **Deciders:** Peter Shrosbree; points 5 to 7 by delegation
- **Adds to:** [0125](0125-spruit-can-send-events-and-number-them.md) (points 16 and 20), [0136](0136-only-the-same-event-is-left-out-as-a-repeat.md) (points 1 to 3) and [0140](0140-envelopes-counts-the-events-that-it-writes.md) (point 9)
- **Issue:** none

## Context

**This is the one place where Spruit takes an event away from a program.** The first step of the check is built inside `Spruit.Envelopes` and `spruit-envelopes`, and only counts and reports. With the list of delivered events that [record 0136](0136-only-the-same-event-is-left-out-as-a-repeat.md) decided, the check leaves a repeat out.

Two things follow from that:

- **If the check isn't sure, the event is delivered.** A repeat that comes twice is a nuisance. An honest event that vanishes is a loss, and nobody would see it.
- **"The same" has to be exact.** If two different events could look the same to the check, the second one would vanish.

The earlier records leave open how a program uses the check, what its parts are called, which hash Rust uses, and what form of an event the hash is taken over.

## Decision

1. **The check is a package of its own,** `Spruit.EventCheck` and `spruit-event-check`. It takes the place of the placeholder *Continuity* in 0125 and 0140. Spruit already uses that word for the hub's own numbers.
2. **The check wraps a read.** A program calls `WithEventCheck()` or `with_event_check()` on a read of every item. It gets the same items, but for a repeat that is left out, and each finding before the event that brought it. This is one of the two ways of 0125, point 16. The other one, a function that gets each finding, comes later.

   **Each start of a read makes a new check, and the check ends with the read.** *For example,* a program gets event 5, fails on it, and begins the read again before 5. An old check would know event 5 and leave it out, and the program would never deal with it. In .NET, a program can go twice through the object that it got for a read. The second time is a new start, with a new check.
3. **If the system gives no random bits, the read through the check fails before the first event,** with an error that says why. The hash and the tables need a secret key. No weaker source takes its place, and the check never works without its list.
4. **The hash is HMAC-SHA-256 in both languages,** cut to 16 bytes, with a key of 32 random bytes that each check draws for itself. .NET has it in its own library. Rust takes it from the crates `hmac` and `sha2`.
5. **There is one written form of an event as bytes, for both languages.** It has the run and the number, the partition key, the fields of the properties section, the application properties, the annotations and the body. Each part stands there with its length or its count, and each value with its kind. [CHECK-14](../../spec/check.md#the-list-of-delivered-events) has it byte by byte. Shared cases hold both libraries to it: an event, its bytes, and its hash for a fixed key.
6. **At first, the content comes from Spruit's own reader alone.** Two events are compared only if the reader says of each that no value was dropped, and if every text in it can be written in UTF-8. Otherwise the event is delivered.
7. **The list has room for 16,384 events, and a program can't change that yet.** The setting that 0136 names in point 2 comes later.
8. **The other names,** the same in both languages, but for .NET's type parameter:

   | What it names | Name |
   | --- | --- |
   | What comes out: an item of the read, or a finding | `CheckedItem<TEvent>`, `CheckedItem` |
   | A finding | `Finding` |
   | The hub had these events, and they haven't arrived | `Missing` |
   | The sender never learned whether the hub has them, and they haven't arrived | `GivenUp` |
   | Nothing is known about these numbers | `NotChecked` |
   | The event names only some of the earlier runs that ended | `MoreRuns` |
   | Another event with this number was delivered before | `NumberUsedTwice` |
   | An event's fields are damaged, so its number can't be trusted. It has the event's sequence number | `FailedEvent` |
   | From one number to another | `NumberRange` |
   | How many events were checked, left out, not compared | `CheckCounts` |

   The kinds of finding are a closed set, as the kinds of item are ([record 0061](0061-the-stream-item-is-a-closed-type.md)).

## Consequences

- **A program that only numbers events, or only reads their fields, gets neither the check nor the new crates.** In Rust, `hmac` and `sha2` bring nine crates that our lock file doesn't have yet. All are under MIT or Apache-2.0, at our choice.
- **One review and one set of cases cover the form in both languages.** Changing it is a change in both at once. No stored data depends on it, since neither the key nor a hash ever leaves the check.
- **A program that reads with another client can't use the check at first.** The first step alone, as an object to which any program gives its events, would be safe, since it leaves nothing out. It can come later without breaking a program.
- **A repeat can be delivered again** if the read has begun again since, if 16,384 other events that can be compared were delivered in between, or if one of the two can't be compared or has failed.
- **The documentation says what a stranger can do.** Whoever may send to the hub can cause false findings, several hundred with one event, and can hide a real loss. So they can stop a program that stops at a finding, and a program that logs each finding needs a limit of its own. They can't make the check leave out an event that this read hasn't delivered.

## Not settled here

- **Whether the program's saved place can move on past an event that is left out.** Until then, 0125, point 18, holds as it stands: a checkpoint always names an event that the program got. So a repeat behind it is read again after a restart. If the checkpoint names the first copy, the new check delivers the second. If the place moved by itself while the program is still at work on the first copy, and the program stopped, the event would be lost.
- **What a batch looks like** in which one event is left out, or a finding stands before one in the middle.
- **The function for findings** of 0125, point 16.

## Alternatives considered

- **The check stays in Envelopes.** That is one package fewer. But Envelopes would then need Spruit's core package, and today it needs no other package of Spruit's.
- **An object to which the program gives each event.** It could work with every client. But a program that uses an old one for a new read can lose events, and only the documentation would tell it so.
- **Without random bits, the check works without its list.** A program that doesn't look at the counts would miss that repeats are being delivered.
- **SipHash with 128 bits in Rust, written by us.** It needs no new crate. But we would have to keep cryptographic code right, in the one place where a fault loses events.
- **Each language has a written form of its own.** The hashes never meet, so it would work. But each form would need its own proof that two different events never have the same bytes, and shared cases couldn't show the bytes.
- **The setting for the length at once.** It is one more thing for a program to choose, before anybody has measured what the list costs.
