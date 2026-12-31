# From a sample to production

> *A sample shows one thing and leaves out the rest. This page says what else a program needs when people rely on it: what to do about faults, restarts, load, security and operations. Where Spruit doesn't help with something yet, the page says so.*

> **Status:** Spruit has no release, and its API can still change. Today it reads one Capture file, from a local disk or from bytes that the program has. What a program can't use yet is marked as planned.

Each sample's page has a short list, "Before you use this in production", with what matters most for that sample. What several samples have in common is explained here. [Act on events safely](act-safely.md) goes with this page. Read it if your program pays, sends or counts something for an event. Unless a point names a language, it holds for C#, F# and Rust.

## Faults and files

- **Decide what a damaged file means for you.** Spruit gives the good events before the first fault, and the read ends there. Of a block that can't be decoded, no event comes out. A program can stop, get another copy, or set the file aside and go on with the next. If it goes on, it has to [hold back what depends on the missing events](act-safely.md#rejected-events). It has to report the fault in any case. Otherwise the missing events go unnoticed. [Keep the good events of a damaged file](keep-good-events.md) shows what the error tells you.
- **Try again only if something can have changed.** A fault in the file's bytes comes back each time. A fault of the disk or of a network drive can pass. Spruit doesn't try again by itself when it reads a file from a disk, and a new try begins at the first event. Limit the number of tries. [Tell errors apart](tell-errors-apart.md) shows which case is which.
- **Check that the file is complete before you read it.** A file that was cut off exactly between two blocks looks whole, and no error comes. Compare its length with that of the original. Then keep it unchanged while it is read, and in Rust as long as the `LocalCaptureFile` is used.
- **Plan for an event that your own code can't process.** Catch the error that such an event causes, or look at the result, inside the loop. Let every other error through, such as a stop or a database that fails. [Rejected events](act-safely.md#rejected-events) says when the program may go on, and what to do first.
- **Limit the time.** In .NET, the asynchronous call waits at most five minutes for each step of the disk, unless you set another limit. The plain call in .NET and the call in Rust wait as long as the disk does. Nothing limits the time for a whole file. See [Read in an asynchronous program](read-on-another-thread.md).

## Restarts and repeated events

- **After a restart, the events of the file come again, from the first one.** Spruit has no saved position for a single file. The planned [checkpoints](../../../design/coordination.md#checkpoints) that let a program resume are for reading a partition. If you need one, save in your program which files it has finished.
- **So make your code safe to repeat.** See [which work is safe to repeat](act-safely.md#what-is-safe-to-repeat), and how to recognise a repeat.
- **Save the result of a file together with a note that the file is finished.** Do it in one step, for example in one transaction, and only if the file is complete and has been read to its end without a fault. Give each file an id for the note that all its copies share and no other file has. The name on the disk may not be enough. Let the database refuse a second note for the same file, and take back the result that came with it. Then a restart or a second copy of the program doesn't count a file twice. What you do outside that transaction, such as a payment, needs a protection of its own.

## Stopping, load and several copies

- **Stop between two events.** Finish the current event. In .NET, give the asynchronous call a `CancellationToken`, and check it before you handle each event too: the call can still give events from a block that it has read. With the plain call, and in Rust, check a flag of your own before each event. It can't interrupt a wait for the disk. Stopping early leaves later faults in the file unseen.
- **Don't collect all events of a file.** Spruit decodes one block at a time, and a loop that is slow only makes the reading slower. A list of all events needs memory for all of them.
- **Limit the memory of the process,** if files can come from somebody else. A small file can be made so that it needs far more memory than its size, and the program can't set Spruit's own limits yet. The [security model](../../../design/security-model.md#capture-files) has measurements.
- **Set a limit for everything that can grow:** the keys that you keep, queues, open requests, tries, batches and kept history. A sender often chooses names and ids, so a table with an entry for each can grow without end. Decide what happens at the limit: wait, refuse, or stop with an error. Never drop anything without a word.
- **Limit how many files are read at once.** Each read holds a thread, and the memory for one block and its events. In .NET, `Parallel.ForEachAsync` takes such a limit. In Rust, a tokio semaphore does it.
- **Share the files out yourself.** Two copies of a program that read the same file both get all its events. The planned [coordinator](../../../design/coordination.md) shares out groups of partitions, and not files.

## Security

- **Give the program only the rights that it needs.** To read a file from a disk, it needs the right to read that file, and no secret. If your program fetches the files from Azure itself, see [how to use Spruit safely](../../../../SECURITY.md#using-spruit-safely).
- **Check a path that comes from somebody else.** Spruit follows links, and doesn't keep a read inside a folder. An error can show the path, in .NET also with the folder that a relative path was found in, so keep secrets out of it. See [Paths on a disk](../../../design/security-model.md#paths-on-a-disk).
- **Let nobody but Capture, and what copies its files, write where they are stored.** A Capture file has no signature, so whoever can write there can make up events.
- **Treat an event as input from outside.** The sender chooses the body and the properties. Check them before you use them in a query, a path or a page.
- **Keep private data out of logs.** Spruit's errors about a file hold no body and no property, but they can hold the file's name and sequence numbers. What your own code logs of an event is up to you. See [what the security model says of logs](../../../design/security-model.md#logs-metrics-and-traces).

## Operations

- **Count and log it yourself.** Spruit gives no logs, metrics or traces yet. What is [planned](../../../design/telemetry.md) is for reading a partition. Useful numbers are the files read, the events, the faults, and the time of the newest event.
- **Notice when nothing happens.** A program that waits for a file gives no error. Keep track of which files you expect, and raise an alarm if one is overdue. Watch the age of the newest event that you have handled, and of the oldest work that isn't finished. With checkpoints (*planned*), watch the age of the last one stored too.
- **Tell a quiet source from a stuck program.** That no events come can be right, for example at night. A check that only asks whether the program runs can't tell the two apart. Compare with what should have come.
- **Keep values that differ for each event out of a metric's labels,** such as an id or a sequence number. Each new value begins a series of its own, and the monitoring gets slow or expensive. A log is the place for them, if they aren't private.
- **Report failure to whatever started the program,** for example with an exit code other than 0. What it has printed or written until then may be incomplete.

## Upgrades and the way back

- **Expect the old and the new version to run at the same time** during an upgrade. Both have to cope with the same notes and results.
- **Expect events in a new form before your program knows it,** and events in the old form long afterwards, since Capture's files keep them. Treat a form that you don't know as [a rejected event](act-safely.md#rejected-events).
- **Try the way back.** After a rollback, the older version meets what the newer one has saved. Save a version number with it, and let the program stop at one that it doesn't know. Add new fields first, and keep the old ones for as long as you may want to go back.

## Settings and tests

- **Take paths and limits from the program's settings,** and check them when it starts.
- **Test your code with a small file of invented events,** as in [Test your own handler](test-your-handler.md). Add a damaged file, an event that your code can't process, and a stop in the middle.
- **Build from one fixed commit** as long as there is no release, and read what has changed before you take a newer one.
