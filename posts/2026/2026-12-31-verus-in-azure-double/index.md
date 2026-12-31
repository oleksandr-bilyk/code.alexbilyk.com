---
published: true
---

# Proving the Last Page Is the Last Page with Verus in Azure Double

You ask for six users, three at a time. You get all six, in order, exactly
once. Your program exits. The test passes.

How many HTTP requests did you make?

I'd like the answer to be two. But _every user exactly once_ says
absolutely nothing about a third request that returns no users.

[Azure Double](https://github.com/Azure/double) lets you test an application
against local implementations of Azure APIs. I wrote about
[testing an Entra sign-in locally](../2026-12-19-local-entra-sign-in-with-azure-double/index.md).
This time I wanted to know how to test the thing we use to test our applications.

We [introduced Verus](https://github.com/Azure/double/issues/417), a
[verifier for Rust](https://github.com/verus-lang/verus), into Azure Double.
The useful bit for me was proving when to stop for every input to the
paging function. I still want a test that follows the link we send over
HTTP.

## Add one character

Here's a change we deliberately make to a disposable copy of the
[Microsoft Graph paging code](https://github.com/Azure/double/blob/fe4064984f9595ba1f17976359b7eab62b4cca8a/crates/azure-double/src/graph/range.rs#L46-L64)
in [a test of the verifier](https://github.com/Azure/double/blob/fe4064984f9595ba1f17976359b7eab62b4cca8a/xtask/tests/verus.rs#L194-L200).

```diff
-    if count - start > limit {
+    if count - start >= limit {
```

`count - start` is how many results are left. `limit` is how many fit on
one page. If we take this branch, we return a full page **and the offset
of the next one**. The [Graph handler](https://github.com/Azure/double/blob/fe4064984f9595ba1f17976359b7eab62b4cca8a/crates/azure-double/src/graph.rs#L627-L665)
turns that offset into an `@odata.nextLink` for the client to follow.

Let's follow it.

| Offset | Users returned | Next offset with `>` | Next offset with `>=` |
| --- | --- | --- | --- |
| 0 | A, B, C | 3 | 3 |
| 3 | D, E, F | None | 6 |
| 6 | Nobody | Never requested | None |

At offset 3, exactly three users remain. The page is full. The collection
is also exhausted. Both versions return D, E and F. Only one knows when to
quit.

The [unit test that collects all the positions](https://github.com/Azure/double/blob/fe4064984f9595ba1f17976359b7eab62b4cca8a/crates/azure-double/src/graph/range.rs#L158-L174)
tries 156 combinations of result count and page size and still can't
tell these two implementations apart. Appending an empty list to a list
is a remarkably effective way of leaving it alone. There's also a
[test for an exact fit](https://github.com/Azure/double/blob/fe4064984f9595ba1f17976359b7eab62b4cca8a/crates/azure-double/src/graph/range.rs#L132-L140)
that expects no next offset when three results fit on one page. It
catches the mistake just fine. I'd keep it as an example of what we mean
by "last page."

So why bother with Verus?

## What do you want to be true for every page?

Here's [the whole `page` function](https://github.com/Azure/double/blob/fe4064984f9595ba1f17976359b7eab62b4cca8a/crates/azure-double/src/graph/range.rs#L28-L64):
the Verus contract on top, the Rust algorithm underneath.

```rust
#[cfg_attr(feature = "verus", vstd::prelude::verus_spec(result =>
    ensures
        match result {
            None => start > count,
            Some(page) => start <= count
                && page.start == start
                && page.end == page_end(count as int, start as int, limit.get() as int)
                && page.end - page.start == if limit.get() < count - start {
                    limit.get() as int
                } else {
                    count - start
                }
                && match page.next {
                    Some(next) => start < next && next == page.end && page.end < count,
                    None => page.end == count,
                },
        },
))]
pub(crate) fn page(count: usize, start: usize, limit: NonZeroUsize) -> Option<Page> {
    if start > count {
        return None;
    }
    let limit = limit.get();
    if count - start > limit {
        let end = start + limit;
        Some(Page {
            start,
            end,
            next: Some(end),
        })
    } else {
        Some(Page {
            start,
            end: count,
            next: None,
        })
    }
}
```

The body does the work when a request comes in. It rejects offsets past
the end, then uses `count - start > limit` to decide whether to return a
next offset. The annotation doesn't make that decision. It says what
must be true about the answer, whichever branch the body takes.

Inside `verus_spec`, `result =>` names the return value and `ensures`
introduces what Verus must prove about it. `int` is Verus's mathematical
integer type. `cfg_attr` is ordinary Rust: it only attaches the
annotation when the `verus` feature is on. The ordinary build runs
the same function body without the annotation.

`page.end` is the first position *after* the page. Read the
`Some(next)` line backwards. There must be something left to read.
The next page must start exactly where this one ended. And we must
have made progress.

On our second page, `page.end < count` becomes `6 < 6`. Good luck proving
that.

A property-based test could check that same rule on lots of generated
inputs. Verus doesn't pick inputs to try. It turns the Rust code and the
contract into logical statements for a solver called Z3. In the branch
that returns a next offset, can `start + limit` ever reach or exceed
`count`? With `>` the answer is no. With `>=` we just found an example.

The proof covers every `usize` count and offset and every nonzero page size
(`NonZeroUsize`), not just the exact fits I thought to test.

There's a [second argument in the same file](https://github.com/Azure/double/blob/fe4064984f9595ba1f17976359b7eab62b4cca8a/crates/azure-double/src/graph/range.rs#L79-L111).
Each time we follow an offset, the number of remaining positions gets
smaller. Put this page's positions in front of the remaining ones and
you get exactly the sequence from `start` through `count - 1`. For a
fixed, ordered collection, the walk finishes without skipping or
repeating a position.

_Position_ is doing a lot of work here. Delete A between requests and
D moves from position 3 to position 2. Start the next page at 3 and
you'll get E. The arithmetic is impeccable. You missed D.

Even if nobody deletes A, the handler could encode the wrong offset in
the link. That's where I'd use a real SDK test: let the SDK follow
`@odata.nextLink` until there isn't one, then check that it got all six
users in exactly two requests. Verus never sees that URL.

## Did we prove the code we ship?

The [proof registry](https://github.com/Azure/double/blob/fe4064984f9595ba1f17976359b7eab62b4cca8a/xtask/ci/verus.toml)
lists two executable functions. The other one is the state store's
[`Precondition::check`](https://github.com/Azure/double/blob/fe4064984f9595ba1f17976359b7eab62b4cca8a/crates/azure-double-state/src/lib.rs#L60-L101).
If I want to write over version 7 and the current version is 8, the
check must refuse my write and report **8**. Proving that decision
doesn't prove that two concurrent writers can't lose an update.

Both proofs use the Rust source files the emulator builds. There's no
second implementation of pagination to keep in sync. The
[offline check](https://github.com/Azure/double/blob/fe4064984f9595ba1f17976359b7eab62b4cca8a/docs/local-checks.md#verify-the-verus-proofs)
runs `cargo xtask verus` and checks the result for each named function.
An ordinary build doesn't need the Verus standard library.

One of the more interesting [review findings](https://github.com/Azure/double/pull/818#pullrequestreview-6513387880)
was about Cargo. A binary can show up in Cargo's metadata even though
the default build skips it because a required feature is off. Our checker
could accept that binary as evidence that a file was part of the build.
Neither proof depended on such a binary, but we
[fixed the checker](https://github.com/Azure/double/pull/942).
You can get a perfectly good proof of code you don't run.

## How much did we pay for the proof?

We didn't ship `>=`. We did pay for proving that the last page has no
next offset.

In the [CI run after the Graph change merged](https://github.com/Azure/double/actions/runs/51924609691),
the Verus job took **8 minutes 17 seconds**. The Graph proof package took
**0.924 seconds** after the first package had built the shared dependencies.
Testing the checker itself, including deliberately breaking code, took
**355.6 seconds**.

How much longer did we wait for CI? Zero. Another job finished later.
On the [pull request run](https://github.com/Azure/double/actions/runs/51912505462)
we waited an extra **3 minutes 44 seconds**. I
[wrote down both measurements](https://github.com/Azure/double/issues/417#issuecomment-8096696675)
because I could make a pretty convincing argument for or against formal
verification by showing you just one of them.

If you're trying Verus, take a function you already have good tests for.
Pick a rule that should hold for every input, not just the ones in
those tests. Then break the function by one character and see if the
contract tells you why the change is wrong.

I would have been quite happy with "every user exactly once, in order."
And I'd have made three requests.
