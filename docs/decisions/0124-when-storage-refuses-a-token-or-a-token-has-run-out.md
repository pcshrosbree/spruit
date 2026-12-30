# 0124. What Spruit does when storage refuses a token, or a token has already run out

> *In Rust, Spruit sends a request to storage once for each try, also if storage refuses the token. In .NET, signing in can take a second request. So a program with a credential for another tenant can work in .NET and not in Rust. And in both languages, a token that has already run out when it comes is fetched once more, unless Spruit still holds a valid one. If the next one has run out too, Spruit sends it all the same, and storage decides. If storage has refused the token with the status 401, Spruit drops it, and asks the credential again for the next request.*

- **Status:** Superseded in part by [0127](0127-what-an-answer-to-a-request-for-a-part-of-a-file-means.md), [0130](0130-more-exact-rules-for-reading-files-from-storage.md), [0133](0133-more-rare-moments-of-a-token.md), [0144](0144-the-token-that-spruit-holds-counts-as-a-request-goes-on.md), [0146](0146-which-token-a-request-to-storage-goes-out-with.md), [0152](0152-when-the-old-token-runs-out-around-an-early-fetch.md) and [0153](0153-which-token-counts-when-spruit-looks-once-more-before-a-try.md)
- **Date:** 2026-12-27
- **Deciders:** Peter Shrosbree
- **Adds to:** [0072](0072-the-storage-library.md) (point 5), [0090](0090-corrections-to-how-spruit-waits-and-tries-again.md) (point 5) and [0107](0107-when-spruit-fetches-a-new-token-for-storage.md) (what it leaves open about a token that has already run out)
- **Supersedes in part,** for Rust, what these say of a second request or a token in the middle of a try: [0085](0085-how-long-spruit-waits-for-storage.md) (point 9), 0090 (point 6), [0093](0093-more-exact-rules-for-waiting-and-trying-again.md) (points 2 and 3) and 0107 (the sentence behind point 8)
- **Issue:** none

No program can read files from storage with Spruit yet, so "Spruit does" means the design.

## Context

**Storage can refuse a token and name the tenant to sign in to.** It answers with the status 401, and Microsoft [documents that answer](https://learn.microsoft.com/rest/api/storageservices/authorize-with-azure-active-directory#bearer-challenge). *For example,* a program signs in with a credential for tenant X, and the storage account belongs to tenant Y.

- **In .NET,** the storage library asks the credential again, for tenant Y, and sends the request a second time. We ran that against a server of our own. Older records have a rule for it: this second request belongs to the same try.
- **In Rust,** the library doesn't ask again, and the interface for credentials has no field for a tenant. We read that in its source.

**A token can look as if it had run out when it comes.** The machine's clock can be fast, or the credential can hand out an old token from its own store. Record 0107 leaves open what happens then.

## Decision

1. **In Rust, Spruit never sends storage a second request inside a try.** After any 401, the request ends as after every other answer that isn't tried again: with "refused", the status 401, and storage's error code if Spruit knows it. What the answer demands makes no difference.
2. **In .NET, it stays as it is:** the second request that signing in can need belongs to the same try.
3. **The documentation says that in Rust the credential has to be made for the storage account's tenant.**
4. **A token that has already run out when it comes, by the machine's clock, is fetched once more,** in both languages, before the try goes out, if Spruit holds no valid one. If the next one has run out too, Spruit sends the request with it all the same, and storage decides. If storage refuses it, point 1 holds in Rust and point 2 in .NET.
   - This second fetch is the one of 0090, point 5, for a token that runs out during a wait. For the retry strategy it is a request of its own. If it brings no token, the request that needed it fails with "no token".
   - If the token that Spruit holds is still valid, a token that has already run out never takes its place. The valid one stays in use, and the attempt counts as one that brought nothing (0107, points 2 and 4). A token that Spruit has dropped by point 5 is no longer held, so it doesn't count here.
5. **After a request has ended with "refused" and the status 401, Spruit drops the token that it holds for storage,** in both languages. The next request that needs a token fetches one, as if there had been none.
   - It drops the token only if that is still the one with which this request went out first. Another request can have brought a newer one meanwhile, and that one stays. In .NET, the token of a second request is never the one that Spruit holds.
   - After a 403 the token stays. That is our choice: such an answer is mostly about rights, which a new token seldom changes.
   - If the second request in .NET succeeds, the token stays too. So the next request can need two again, as today.
   - The credential can give the same token again. Spruit uses it then.

## Consequences

- **The two languages differ here, as a stated choice.** A program that works in .NET can need another setting in Rust.
- **If Spruit holds no valid token and only the machine's clock is fast, a read works,** at the price of one more fetch. If the token really has run out, one request is pointless.
- **If Spruit holds a valid token, a renewal can come later than it could have.** A second fetch at once might have brought a good token. Instead, Spruit goes on with one that has little time left, and tries again after the pause.
- **If Azure's interface for Rust gets a field for the tenant one day,** Rust can do what .NET does. That would be a new decision.
- **Point 5 helps only if the credential has a better token.** Several of Azure's own credentials for Rust keep their token and give the same one until it has about five minutes left. We read that in their source.
- **The specification follows** (ITEM-24).

## Alternatives considered

- **In Rust, ask the credential once more without the tenant, and send the request again.** It takes more code, and one more call and one more request after each such refusal. It doesn't help in the example above, since the credential doesn't learn the tenant.
- **Take the second request out of .NET too.** The languages would agree. But a program that can sign in to both tenants would stop working, for no gain of its own.
- **Treat a token that has run out as missing.** No request would be pointless. But with a clock that is far too fast, no read would ever work, although storage would take the token.
- **Fetch once more also if the token that Spruit holds is still valid.** It would be one rule for every case. But Spruit would give up a token that ends later for one that has ended, by the same clock.
- **Never take a token that ends sooner than the valid one that Spruit holds.** It is one plain comparison, and covers point 4 too. But it goes further than this gap: Spruit would also refuse a valid new token if it ends sooner than the one that it holds, and 0107, point 5, takes it.
- **Keep a refused token until it has less than five minutes left,** as .NET's code does so far. No code. But until then, new reads of the same hub would go on failing as long as storage refuses that token, also if the credential has a better one.
- **Drop it in Rust alone.** Nothing changes in .NET. But the languages would differ without a need.
