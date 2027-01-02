# Lists for requests that fail at single blocks

> *460 small lists for requests that fail at single blocks of a file, with the stream that has to come. In 68 of them, only files without a block are to fail. The form is that of `failed-requests.jsonl`, with one other key. Rust runs these lists, and .NET doesn't yet.*

The lists are in [`failed-blocks.jsonl`](failed-blocks.jsonl), and [the README](README.md) says what a line means. The rules are those of [record 0130](../../docs/decisions/0130-more-exact-rules-for-reading-files-from-storage.md), points 8 to 11, and [record 0134](../../docs/decisions/0134-asking-again-before-spruit-says-that-an-event-is-missing.md). [`block_reader.py`](../../spikes/capture-cases/block_reader.py) works the streams out by them, also by point 6 of record 0134, which the specification doesn't have yet, and [`make_block_lists.py`](../../spikes/capture-cases/make_block_lists.py) chooses the lists.

**`block_fails` says what the requests for a file with blocks do,** and `fails` says it for a file without a block, as in `failed-requests.jsonl`. A file never has both. Either key is left out if every request for that file works. The entries of `fails` are those of a first block in the table below: `[0]`, or up to four failures and then an answer. A request that fails doesn't show the file's `fault`.

**`block_fails` has one entry for each block of the file.** An entry says what happens each time that a request gets as far as that block, one time after the other:

| Entry | Meaning |
| --- | --- |
| `null` | It comes each time |
| `[0]` | It never comes |
| `[0,null]` | It fails once, and then comes each time |
| `[0,0,null]`, `[0,0,0,null]`, `[0,0,0,0,null]` | It fails two, three or four times, and then comes each time. Only a file's first block has these, and a file without a block |

- **A request gets as far as a block** if it asks for that block's last byte, and everything that it asks for before that block has come. Look at the block's entry before you give out any of its bytes for this request. Go through the blocks in their order, and stop at the first one that fails. A request for the header alone of a file with blocks moves no entry on. For a file without a block, each request moves `fails` on, one for its header too.
- **An entry moves on each time,** whether the reader needs the block or not. A block that fails ends the request, and the blocks behind it keep their entries. *For example,* two blocks have `[0,null]` each, and each request asks for both. The first time, the first block fails. The second time, it comes, and the second block fails. The third time, both come.
- **A request that fails at a block brings none of the bytes that it asked for in that block.** It takes away nothing that came before, neither from this request nor from an earlier one.
- **How many blocks a request asks for is the reader's own matter.** If a request brings a block that the search needs and fails at the next one, that failure counts as soon as the search needs the next one (record 0130, point 8). If the search never needs it, the failure doesn't keep the search from its end. But the entry has moved on, and if the stream needs the block, the reader asks for it once more (record 0134, point 6).
- **A failure is one that another try could have helped,** and the tries within that request are over, as in `failed-requests.jsonl`.
- **A `fault` stands behind the last block.** A request that fails at the last block doesn't show it. If a test makes a fault with bytes of its own, such as one more block with a wrong marker, no entry is about those bytes: a request that gets as far as them always works there, and `block_fails` has no entry for that block. An empty last block stands for the end of the file. So a list can say that only the end fails.
- **An item doesn't give the event's offset,** as in the other lists. The event is the one in the file, with the offset that stands there, also if the checkpoint names another one. The items alone don't show a library that gives the wrong one, so a test compares the offset besides.
- **Each request ends where a block or the file ends,** or behind the header. So a test lets the reader ask for whole files, or for whole blocks. A reader can also learn from a part of a block with which number a file begins, and that part would use up no entry. On a few lists, its stream would be another one, and record 0134, point 5, allows that too.
- **Play the lists without fetching ahead:** in the search, in the read and in the search for a new start, no request goes out before the reader needs the first byte that it asks for. A request that was sent ahead and failed would use up an entry, and record 0130, point 11, lets the reader ask for that part afresh. So the stream could be another one.
- **There is no `time_over`** in these lists.
- **The error** is `request-failed` with the file, as in `failed-requests.jsonl`. The lists don't say which of several failed requests of one file it is about.

**What has come once comes each time, and only a file's first block, or a file without one, fails more than once before it comes.** Otherwise it could matter what a reader remembers: one that has forgotten a block asks for it again, and can then meet a failure that another reader doesn't. Record 0134, point 5, leaves that open, so such a list can be unfair to one of them. Not each one is, but these lists do without them all. Tests of a library can have such failures.

**Each list gives the same stream for every reader that the check tries,** whatever it forgets. A reader can forget a file, or not, before each new look at it, between choosing it and searching it, before step 1 asks for it again, before the way forward, after each answer in step 4 (also for the look back that follows), and before the stream. But it can't undo a failure so: if the search of the chosen file needs the block that has failed, step 1 follows (record 0134, point 2). And a file that has failed in its one more turn isn't asked again in the search (the same point), whatever the reader has forgotten of it. Its second look at a checkpoint can begin at the last file again. And if a request that begins before a failed block brings that block back, it can count as the file's one more turn, or not. The check tries every mixture of the choices named here three times: with requests for one block throughout, for two, and for the whole file. It doesn't try a reader that changes the size on the way. For the broken rules below, it takes 24 kinds of reader. They differ in three things:

- *What has come in the search:* a reader keeps it, forgets it before the way forward, forgets the blocks before each new look at a file, or forgets even with which event a file begins.
- *For the stream:* it keeps what it has, or opens the file anew.
- *The size of a request:* one block, two, or the whole file.

A list on which two of the readers tried differ is left out, since record 0134, point 5, allows such differences. If another reader that follows the records gives something else on a list, look at the list first: it may have to go.

**What the lists can't show.** [`check_block_lists.py`](../../spikes/capture-cases/check_block_lists.py) with `--break` breaks 41 rules, one at a time. All but one are noticed for some kind of reader, and most for all 24. These aren't:

| Rule | Not noticed if it is broken by a reader that |
| --- | --- |
| A request that fails brings nothing, not even the blocks before the one that fails | asks for one block at a time |
| A failure behind the block that was needed does not count | asks for one block at a time |
| A file that has shown enough still waits: for its rest | forgets what has come in the search, and asks for the whole file |
| A file that has shown enough still waits: from its beginning | forgets what has come in the search, and asks for the whole file |
| A part that nobody asked for gets no second request, if the file had failed at its beginning | forgets what has come in the search, and asks for the whole file |
| Step 3: a failure on the way forward is final | forgets what has come in the search, and asks for the whole file |
| A request of the read, or for a new start, is sent once more: a block of it had come | asks for one block at a time |
| An old failure in the file of the start ends the stream, behind what came before it | is of any kind |
| An old failure in the file of the start hides what came before it | asks for one block at a time, or keeps what it has for the stream (but one that forgets even how a file begins, and asks for the whole file, is noticed) |

Four rows are about a reader that forgets what has come and asks for the whole file. If a later block fails only once and the search has met that failure, the block comes when the file is opened again. These lists show no difference for such a reader.

**So each language needs tests of its own for these rows,** and above all for record 0134, point 6: in the file of the start, a request of the search that fails behind the start must not end the read. None of these lists can show that. Such a failure comes only from a request for more than one block. A reader that asks for one block at a time meets it in the read itself, which then ends rightly. So the readers differ on every list that would show it.
