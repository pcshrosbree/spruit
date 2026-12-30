# Answers of storage

> *What Spruit reads out of an answer of Azure Storage. From the headers: how long storage asks to wait before another try, which error code it names, and which id it gave the request. From the body: the files that a page of a listing names. From both: whether an answer to a request for a part of a file brings that part. And from the status and the headers, whether an entry of a listing is a folder, and what follows for a file that is listed without a length or with the length 0. Each case has the answer and what has to come of it. Nothing here is a real answer. The tests of both libraries, .NET and Rust, run these cases, but for the ones on a file's length. Only .NET's run those so far. After an answer that broke off, Rust asks for all bytes again, so its test of the parts doesn't compare `counts` there.*

They show [ITEM-24](../../spec/stream-items.md#requests-to-storage) and [decision 0120](../../docs/decisions/0120-how-spruit-reads-storages-answers.md), points 1 to 5 and 8 to 11, [decision 0121](../../docs/decisions/0121-four-odd-kinds-of-page-in-storages-list-of-files.md), and [decision 0122](../../docs/decisions/0122-control-characters-in-a-name-format-and-how-spruit-knows-a-folder.md), points 3 to 5, 7 and 8. The answers to a request for a part show [decision 0111](../../docs/decisions/0111-when-storage-gives-wrong-answers-or-lists-without-an-end.md), points 1 to 3, and [decision 0127](../../docs/decisions/0127-what-an-answer-to-a-request-for-a-part-of-a-file-means.md), points 1 to 5, 8 and 9, too. The ids show [decision 0072](../../docs/decisions/0072-the-storage-library.md), point 11. The expected values were written by hand. [`check_answer_cases.py`](../../spikes/capture-cases/check_answer_cases.py) works them out again from the headers, and for a part from the body too, and [`check_page_cases.py`](../../spikes/capture-cases/check_page_cases.py) from the pages. `just spikes-cases-check` runs both.

Each file is a list of cases with a `name` and a `description`.

## `waits.json`

| Key | Meaning |
| --- | --- |
| `now` | The date and time at which the answer is read, in UTC and with milliseconds |
| `status` | The HTTP status of the answer. Only after some of them may there be another try (ITEM-24), and only then does a wait count |
| `headers` | The headers that matter here, each as a name and a value, in the order in which they come. One can come twice |
| `wait` | How long storage asks to wait, in milliseconds and more than 0, or `null` if there is no wait that counts |

## `codes.json`

| Key | Meaning |
| --- | --- |
| `status` | The HTTP status of the answer |
| `header` | The value of the header `x-ms-error-code`, or `null` if there is none |
| `code` | The code that Spruit's error names, or `null` if it names none |

Spruit keeps the HTTP status in every case, also if it leaves the code out. Every code that Spruit knows has a case. A code that is added gets one too.

## `ids.json`

| Key | Meaning |
| --- | --- |
| `headers` | The headers, as in `waits.json` |
| `id` | The id that the error names, or `null` if it names none |

## `pages.json`

| Key | Meaning |
| --- | --- |
| `page` | The body of the answer, as text. A test writes it in UTF-8 |
| `status` | The HTTP status of the answer. Without this key, it is 200 |
| `files` | The files in their order, each with `name`, `length`, `etag` and `archived`, or `null` if the page is unreadable or the status brings none. A length or an ETag is `null` if the page has none |
| `next` | The marker of the next page, or `null` if this is the last one, or if `files` is `null` |

The request asks with no marker. `archived` is `true` for the tier `Archive` alone.

## `parts.json`

Spruit asks for a part of a file that a listing has named, on the condition that the file still has the listed ETag.

| Key | Meaning |
| --- | --- |
| `listed` | The file's `etag` and `length` in the listing. The ETag stands without quotes there |
| `asked` | The range that the request asks for, in the form of the header `Range`, without zeros before a number. The request can also send it as `x-ms-range` |
| `status`, `headers` | The answer's HTTP status, and its headers as in `waits.json` |
| `body` | The bytes that come, in hexadecimal digits. After them, the connection closes. A valid `Content-Length` names at least as many bytes. If it names more, the end of the answer has not come. Otherwise the answer is over. With an invalid one, no byte counts |
| `result` | What the answer means (below) |
| `counts` | How many bytes of this answer count, from the beginning of the range |

| `result` | Meaning |
| --- | --- |
| `part` | It is the whole part |
| `broken-off` | Bytes are missing, or the end of the answer is, or the answer counts as one that broke off before its first byte. If all bytes have come and only the end is missing, the last byte does not count. If there is another try, it asks for the bytes that do not count yet. Rust still asks for all bytes of the part again |
| `tried-again` | There may be another try |
| `file-changed`, `file-gone`, `file-in-archive-tier` | The errors of [ITEM-22](../../spec/stream-items.md#what-is-not-an-item) |
| `not-what-was-asked-for` | The answer says success, and is not what was asked for. Somebody has to act |
| `refused` | Any other answer that is no success. Somebody has to act |

## `folders.json`

Spruit asks for the properties of an entry that could be a folder.

| Key | Meaning |
| --- | --- |
| `status`, `headers` | The answer's HTTP status, and its headers as in `waits.json`. It has no body |
| `result` | What the answer means: `folder`, `file`, or one of the errors `file-gone`, `not-what-was-asked-for`, `refused` and `tried-again`, as in `parts.json` |

Here, every 404 means `file-gone`. In `parts.json`, only the one with the code `BlobNotFound` does. Which entries Spruit asks about is in the [cases for names](../names/README.md#folders).

## `page-lengths.json`

Spruit asks for a page of a listing. The page is always the same whole one, without a file.

| Key | Meaning |
| --- | --- |
| `status`, `headers` | The answer's HTTP status, and its headers as in `waits.json`. A test's server may add `Connection: close` to them |
| `page` | The body of the answer, as text. A test writes it in UTF-8. Then the connection closes |
| `result` | `page` if the answer brings the page, or `broken-off` if it counts as one that broke off before its first byte. Then there may be another try |

## `lengths.json`

A listing has named a file without a length, or with the length 0. Spruit has asked for the entry's properties, and the answer has the status 200 and says that it is no folder.

| Key | Meaning |
| --- | --- |
| `listed` | The file's `etag` and `length` in the listing. `length` is `null` if there is none |
| `headers` | The answer's headers, as in `waits.json`. It has no body |
| `result` | What follows: `read`, `file-changed`, `damaged` or `somebody-has-to-act` |
| `length` | The length by which Spruit reads the file, or `null` if it doesn't read it |

## What the cases do not cover

- **What follows from the wait.** The [retry cases](../retry/README.md) show that, with `requested_wait`.
- **Spaces before or after a value.** HTTP takes them away before Spruit sees it.
- **The six things in a page that each implementation may take or refuse** (ITEM-24).
- **An answer to a request for a part in which `Content-Range` comes twice.**
- **A try for a part that Spruit gives up.**
- **What the next try for a part asks for,** after that or after an answer that broke off. Each case is about one answer.
- **An answer to a request for a part with the header `Transfer-Encoding`.** Its `Content-Length` says nothing then.
- **An answer with too many headers** (decision 0120, point 12). The bound differs between the languages.
