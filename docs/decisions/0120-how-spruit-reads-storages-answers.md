# 0120. How Spruit reads storage's answers

> *Four rules make both libraries read the same thing out of an answer of Azure Storage. They say what a page of a list of files has to look like, which error codes Spruit knows, how it reads a wait that storage asks for, and what happens if an answer has far too many headers. If a page could hide a file, the read ends with an error. It is never taken for a shorter list.*

- **Status:** Superseded in part by [0121](0121-four-odd-kinds-of-page-in-storages-list-of-files.md), [0122](0122-control-characters-in-a-name-format-and-how-spruit-knows-a-folder.md), [0133](0133-more-rare-moments-of-a-token.md) and [0146](0146-which-token-a-request-to-storage-goes-out-with.md)
- **Date:** 2026-12-27
- **Deciders:** Peter Shrosbree
- **Adds to:** [0072](0072-the-storage-library.md) (points 3 and 11), [0085](0085-how-long-spruit-waits-for-storage.md) (point 10), [0093](0093-more-exact-rules-for-waiting-and-trying-again.md) (what is tried again) and [0104](0104-rare-moments-of-a-storage-request.md) (point 8)
- **Issue:** none

## Context

**Older records leave these four things open.** 0104 says that an answer which can't be read as one whole page of the list is an error. It doesn't say what a whole page is. 0072 speaks of the error codes that Spruit knows, and names none. 0085 has Spruit keep to a longer wait that storage names, but not how it reads one. And no record speaks of an answer with more headers than Spruit takes.

**The libraries under Spruit pass over what they don't expect,** and say nothing. If a file's entry stands in the wrong place, the file is missing from the list. Its events would then be missing too, with no word about it. So Spruit looks at a page before such a library reads it.

**Azure writes none of the odd pages below,** as far as we know. A proxy, a fault or a stranger that answers in its place can.

## Decision

### A page of the list of files

1. **A page is whole if all of this holds:**
   - It is one XML document in UTF-8, without a document type.
   - Its outermost element is `EnumerationResults`. Right in it stand one `Blobs`, and at most one `NextMarker`. An empty `NextMarker`, or none, means that this is the last page.
   - `Blobs` holds `Blob` elements and nothing else, or is empty.
   - Right in each `Blob` stand one `Name`, which is not empty, and one `Properties`. Right in `Properties` stand at most one each of `Etag`, `Content-Length` and `AccessTier`. The order doesn't matter. A length is a whole number and not below zero.
   - `NextMarker`, `Name` and those three hold text and no other element.
   - Outside such texts and outside unknown elements (point 3), only white space stands between the elements. Comments and processing instructions are allowed.

   The limits on a page's size stay as they are (0072, point 10).
2. **A `Blobs`, a `Blob` or a `NextMarker` in any other place makes the page unreadable,** also inside an element that Spruit doesn't know. It could be a file, or the way to the next page.
3. **Everything else that Spruit doesn't know is passed over,** with all that is in it. That includes the other names of point 1 in a wrong place, such as an `Etag` right in a `Blob`: no file can be missed by that. Points 2 and 4 go first.

   This rests on two things. Spruit doesn't ask storage for the files' metadata, whose keys anybody can choose. And it doesn't ask for the names up to a delimiter, such as `/`: storage would then put `BlobPrefix` elements right into `Blobs`. Whoever makes Spruit ask for either has to look at points 1 to 3 again.
4. **A page with XML namespaces is unreadable.** That is so for every `xmlns`, also an empty or an unused one, and for every element or attribute with a prefix, such as `xml:lang`. **So is a page with more than 16 levels of elements.** `EnumerationResults` is the first level, and unknown elements count too.
5. **A character that XML 1.0 [doesn't allow](https://www.w3.org/TR/xml/#charsets) makes the page unreadable,** wherever it stands, also if it is written as a number, such as `&#1;`. Storage [writes a name with U+FFFE or U+FFFF](https://learn.microsoft.com/rest/api/storageservices/list-blobs) in percent form, with `Encoded="true"` at `Name`. Such a name is decoded once. Spruit looks at no other attribute. Spaces at the ends of a name belong to it.
6. **For an unreadable page, 0104 holds:** the request fails at once, somebody has to act, and the page never counts as an empty list.
7. **Three things are left to each library.** It may refuse or take them, and no file is missed either way, since a refused page ends the read:
   - other XML that isn't well-formed, such as two dashes in a comment;
   - white space between the elements that is written as a number (`&#32;`);
   - a name that is nothing but white space. Rust's library doesn't hand on such a text. It is never the name of a Capture file, since these end in `.avro`.

### Error codes

8. **Spruit knows these codes of storage,** from the header `x-ms-error-code`, letter by letter:

   | About | Codes |
   | --- | --- |
   | What isn't there | `BlobNotFound`, `ContainerNotFound`, `ContainerBeingDeleted`, `ResourceNotFound` |
   | Rights | `AuthenticationFailed`, `AuthorizationFailure`, `AuthorizationPermissionMismatch`, `InsufficientAccountPermissions`, `InvalidAuthenticationInfo`, `NoAuthenticationInformation` |
   | The account or container is switched off | `AccountIsDisabled`, `ContainerDisabled` |
   | The service | `InternalError`, `OperationTimedOut`, `ServerBusy` |

   Any other code is left out of the error, since it is text that Spruit doesn't control. The HTTP status is there whenever there was an answer (0072). Adding a code needs no new record.

### A wait that storage asks for

9. **Spruit looks for a wait in this order, and the first that makes sense counts:**
   1. the header `retry-after-ms`, in milliseconds;
   2. the header `x-ms-retry-after-ms`, in milliseconds;
   3. the header `Retry-After`, in whole seconds;
   4. the header `Retry-After` as a moment, in the first of [HTTP's three forms](https://www.rfc-editor.org/rfc/rfc9110#section-5.6.7), such as `Sun, 27 Dec 2026 10:00:00 GMT`. The wait then lasts until that moment, by the time of day that Spruit is given.

   **This departs from HTTP's rules,** which say that whoever reads such a moment must accept all three forms. Whoever writes one must use the first. A moment in one of the two old forms makes no sense to Spruit, so it waits as its retry strategy says.
10. **A number makes sense if it has digits from 0 to 9 and nothing else:** no sign, no space, no fraction. More than 922,337,203,685 seconds or 922,337,203,685,477 milliseconds count as that many, the longest wait that .NET can hold. Zero, or a moment that has passed, makes sense too, and means that storage asks for no wait. A header that makes no sense counts as absent, and so does one that comes more than once.
11. **Spruit reads this only from an answer after which there may be another try.** What follows from the wait stays as ITEM-24 has it.

### Too many headers

12. **Each library takes only so many headers of an answer.** In .NET that is 64 KB; in Rust it is the bound of the HTTP client. **An answer with more counts as one that has broken off, in both languages.** So it may be tried again, like any other of that kind. This changes .NET, which has ended the request at once.

## Consequences

- **A page that both languages take gives the same files in both.** By point 7, one of them can refuse a page that the other takes, if storage never writes such a page.
- **If Azure adds an element to its list, Spruit goes on,** unless it stands right in `Blobs`, or has a `Blobs`, a `Blob` or a `NextMarker` in it, or brings a namespace. Then every read of files ends with an error until there is a new version of Spruit. That is the price for never missing a file without a word.
- **If an answer always has too many headers, a program hears of it only when its limit is over,** by default after five minutes, and the error says that the answer broke off.
- **Shared cases for the pages, the codes and the waits are to come,** with the rules in the [specification](../../spec/stream-items.md) (ITEM-24).

## Alternatives considered

- **Refuse every known name in a wrong place,** also an `Etag` right in a `Blob`. An odd answer would be noticed sooner. But it is one more way in which an addition of Azure's could stop every read, and no file is missed without it.
- **Pass over an unknown element whatever is in it.** One exception less. But if storage ever put files into a new element, they would be missing without a word.
- **Take pages with namespaces or with many levels.** Nothing forbids them. But the two languages' libraries treat them in different ways, and very deep pages can end a program by using up its stack.
- **Take any page that the library below can read.** The least code. But that library passes over what stands in a wrong place, and files would be missing without a word.
- **Read all three of HTTP's forms for a moment.** It would keep to HTTP's rules. But no server may write the two old forms any more, and it would be code that nobody needs.
- **Have both languages refuse exactly the same broken XML.** It would close point 7. But the two have different XML readers, and one of them would need checks of our own for it.
- **For too many headers, end the request at once in .NET, and try again in Rust.** .NET's error would come at once and say more. But after a fault that passes, Rust would go on where .NET has ended.
- **For too many headers, end the request at once in both.** Rust's HTTP client doesn't tell such an answer from one that isn't HTTP. It would take another library or code of our own.
- **Show every error code.** More help for whoever reads the error. But anybody who answers in storage's place could then write a text of their own into a program's log.

## References

- [List Blobs](https://learn.microsoft.com/rest/api/storageservices/list-blobs), Microsoft's page on the list.
- Microsoft's pages on the error codes: [those of all storage services](https://learn.microsoft.com/rest/api/storageservices/common-rest-api-error-codes), [those for blobs](https://learn.microsoft.com/rest/api/storageservices/blob-service-error-codes), and [the 403 errors](https://learn.microsoft.com/troubleshoot/azure/azure-storage/blobs/authentication/storage-troubleshoot-403-errors), for `AuthorizationFailure` and `AuthorizationPermissionMismatch`. [Our own run](../../spikes/results/data-lake-run.md#what-a-network-rule-answers) got both.
