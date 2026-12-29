# 0087. When a file read is refused, and how long a success counts

> *In .NET, a step that hangs on a dead drive can stay behind after its loop has ended. While 16 or more of them hang in a process, Spruit starts no new asynchronous read of a path. And once a hub has had a token for storage, or has found its storage account, a later failure of that kind can be tried again, as long as the hub is open.*

- **Status:** Superseded in part by [0090](0090-corrections-to-how-spruit-waits-and-tries-again.md) and [0133](0133-more-rare-moments-of-a-token.md)
- **Date:** 2026-12-25
- **Deciders:** Peter Shrosbree
- **Adds to:** [0085](0085-how-long-spruit-waits-for-storage.md), which left both points open
- **Issue:** [#106](https://github.com/pcshrosbree/spruit/issues/106)

## Context

[Decision 0085](0085-how-long-spruit-waits-for-storage.md) ends an asynchronous loop over a path when a step takes too long or the program cancels. The step that hangs stays behind, and beyond a fixed number of these, new reads fail at once (point 16). The number stayed open.

It also says that Spruit does not try again to get a token, or to find the storage account's name, until that has worked once (point 11). How long a success counts stayed open.

**What a step that hangs costs.** On Linux and macOS it always holds a thread, and on Linux a .NET program cannot stop it. On Windows it holds one at least while a file is opened or checked. A read also holds its buffer, which is as large as the largest block of the file so far. By the default limits, 16 of them can hold up to about 2 GiB. With ordinary files it is a few MB. This rests on .NET's source and on a trial on Linux. Nobody has tried Windows or a real network drive.

## Decision

### Too many steps that hang, in .NET

1. **A step counts** when its loop has ended without it, because the time was up or the program cancelled, and the system has not given it back. A step is opening the file, checking it, or one read. It stops counting when the system gives it back, even if its file is still to be closed.
2. **The count is one for the whole process.** Only the asynchronous reads of a path add to it, and only they are refused. The reads of a program's own stream wait for their step (decision 0085, point 17), and the plain reads have no limit, so neither leaves a step behind.
3. **While 16 or more such steps hang, a new loop over a path fails** with an `IOException`, before it opens the file. The error comes when the loop asks for its first item, and not from the call that gives the loop. The message says how many steps have not come back at that moment, and that Spruit starts no new read until fewer than 16 are left:

   ```text
   System.IO.IOException: 16 earlier file operations have not come back from the system. Spruit starts no new read until fewer than 16 are left.
   ```

4. **If the program has cancelled already, the loop ends with that,** and not with the refusal. A loop that is refused opens nothing and leaves nothing behind.
5. **A loop that has opened its file goes on,** and so does one that is opening it. So 16 is no hard bound. If 200 loops run when a drive dies, 200 steps can stay behind.

### How long a success counts

6. **As long as the hub is open, and for all its reads.** Once one read of a hub has had a token for storage, a later failure to get one can be tried again, in any read of that hub. The same holds for the storage account's name once it has been found. Each of the two counts by itself, and a token for the live hub counts for neither. The retry strategy and the limit decide as always (decisions 0085 and [0086](0086-a-program-can-bring-its-own-retry-strategy.md)).
7. **A hub that is made anew starts afresh,** also with the same credential. Two hubs that are open side by side share nothing in this.

## Consequences

- **One dead drive also stops new reads from a healthy one,** while 16 steps hang on it.
- **A drive that is only slow can cause a refusal too,** if a program cancels 16 loops at once, for example a server whose requests are dropped. As soon as fewer than 16 are left, new loops start again.
- **A program with a dead drive can get a clearer error than a `TimeoutException`.** If a new asynchronous loop over a path asks for its first item while 16 or more steps still hang, it gets the `IOException` of point 3, unless the program has cancelled already.
- **With the default strategy, a read that starts in a long run can get over a short outage of the token service,** for example when a coordinator gives the program one more partition.
- **If somebody takes the sign-in away while the hub is open, the error can come late,** by up to the limit of decision 0085, since Spruit cannot tell that from an outage.
- **Making the hub anew is the way to a fresh start.**

**Not settled here:**

- **On which threads the steps run.** The plan is one thread for each loop. In the trial, 100 steps that hung then delayed other work by 10 ms at most. On .NET's shared threads it was 58 seconds with 32 processors and 84 with 4, in one run each. The price is that a program which reads 200 files side by side has 200 threads for it. The documentation will say so.
- **Closing the file.** It can hang too. Whether closing is itself a step that counts, whether the loop waits for it, and for how long, is settled with the code.
- **The exact words of the message.**

## Alternatives considered

- **To refuse at 100.** Healthy drives stay usable for longer. But much more memory can be held, up to about 12.5 GiB by the default limits, and the clear word comes later.
- **At most 16 steps at once, whether they hang or not.** That is a hard bound. But a program that reads 200 healthy files side by side would be slowed down or refused.
- **To count each drive by itself.** A healthy drive would stay usable. But Spruit would have to tell drives apart.
- **A success that counts for one read only.** A read that starts in an outage of a minute would fail, and in a run that ends all partitions.
- **A success that counts as long as the process runs,** by account and credential. Spruit would have to keep a list outside its hubs, and a new hub would be no fresh start.
