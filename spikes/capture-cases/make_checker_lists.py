"""Write the lists of events for the check of lost and repeated events: some by hand, the others drawn from a fixed seed. For each rule that
check_checker_lists.py breaks, the shortest drawn lists that notice it stay. Usage: python3 spikes/capture-cases/make_checker_lists.py [--check] [OUT]
With --check, it writes nothing and says whether the file is what it would write."""

import json
import pathlib
import random
import sys

import event_checker
from check_checker_lists import GREATEST, LISTS, broken, by_marks

SEED, DRAWN, KEPT = 1, 40_000, 3


def ours(run, number, confirmed=0, earlier=None, more=False, closing=False):
    event = {"run": run, "number": number, "confirmed": confirmed}
    if earlier is not None:
        event |= {"earlier": earlier, "more": more}
    return event | ({"closing": True} if closing else {})


def ended(run, confirmed, last, *unknown):
    return {"run": run, "confirmed": confirmed, "last": last, "unknown": [list(stretch) for stretch in unknown]}


def by_hand():
    """Moments in which somebody could well go wrong, with the real limits unless the list is about them."""
    three = [ours(1, 1), ours(1, 2), ours(1, 3)]
    tells = ours(2, 1, earlier=[ended(1, 6, 8, (7, 8))])
    # The example of the page, before and after its restart.
    yield 16, 100, [*three, ours(1, 5, 3), ours(1, 6, 5), ours(1, 5, 3), tells, ours(1, 7, 6), tells]
    yield 16, 100, [ours(2, 4, 3)]
    # Events that say nothing to the check, and one that fails before a loss.
    yield 16, 100, ["ordinary", *three, "cloud-event", "ordinary", ours(1, 5, 4)]
    yield 16, 100, [*three, "failed", ours(1, 6, 5), ours(2, 1, earlier=[ended(1, 6, 7, (7, 7))]), "failed"]
    # From the first failed event on, every missing says so.
    yield 16, 100, ["failed", ours(1, 1), ours(1, 3, 2), ours(1, 5, 4)]
    # A whole batch comes twice, at once and after the next one.
    yield 16, 100, [*three, *three, ours(1, 4, 3), *three, ours(1, 5, 4)]
    # The end of a closed run is lost, and the closing event with it. Then the closing event comes late.
    yield (
        16,
        100,
        [*three, ours(2, 1, earlier=[ended(1, 5, 5)]), ours(1, 5, 4, closing=True), ours(1, 5, 4, closing=True)],
    )
    # A closing event that is a run's first.
    yield 16, 100, [ours(1, 1), ours(2, 1, earlier=[ended(1, 0, 2, (1, 2))], closing=True)]
    # Two new runs name the same old one: one that the check holds, and one that it doesn't.
    for before in (three, []):
        yield (
            16,
            100,
            [
                *before,
                ours(2, 1, earlier=[ended(1, 3, 5, (4, 5))]),
                ours(3, 1, earlier=[ended(1, 3, 5, (4, 5)), ended(2, 0, 1, (1, 1))]),
                ours(1, 4, 3),
            ],
        )
    # The most that one event can name, after a start in the middle.
    eight = [ended(run, 1, 4, (2, 2), (4, 4)) for run in range(1, 9)]
    yield 16, 100, [*(ours(run, 1) for run in range(1, 9, 2)), ours(9, 1, earlier=eight, more=True), ours(9, 2, 1)]
    # The statement of a run that was taken in above number 1 comes late, and then again.
    late = ours(2, 1, earlier=[ended(1, 3, 3)], more=True)
    yield 16, 100, [ours(1, 1), ours(2, 3, 2), late, late, ours(1, 2)]
    # The 17th hole: nothing of the lowest one was reported, and all of it.
    holes = [ours(1, number) for number in range(1, 34, 2)]
    yield 16, 100, [*holes, ours(1, 35), ours(1, 2), ours(1, 4), ours(1, 36, 35)]
    yield 16, 100, [*holes, ours(1, 34, 2), ours(1, 36, 2), ours(1, 2), ours(1, 4)]
    # The 101st run: the closed one goes, and then the one furthest back.
    many = [ours(run, 1, closing=run == 50) for run in range(1, 101)]
    yield 16, 100, [*many, ours(1, 1), ours(101, 1), ours(50, 1), ours(2, 2, 1), ours(1, 2, 1)]
    # The greatest numbers. No check can spread these holes out.
    far = GREATEST - 1
    yield 16, 100, [ours(1, 1), ours(1, GREATEST, far), ours(1, far, far - 1), ours(1, 2, 1), ours(1, GREATEST, far)]
    yield (
        16,
        100,
        [
            ours(1, 1),
            ours(2, 1, earlier=[ended(1, 5, GREATEST, (6, 10), (20, far)), ended(3, GREATEST, GREATEST)]),
            ours(1, GREATEST, far),
            ours(3, GREATEST, far),
        ],
    )
    yield 1, 100, [ours(1, 1), ours(1, far), ours(1, GREATEST), ours(1, 3), ours(1, 2), ours(1, 5)]


def by_harm():
    """What a sender who means harm can do: one list for each row of the page's table, in its order. The events of run 1 are honest where nothing else is said."""
    three = [ours(1, 1), ours(1, 2), ours(1, 3)]
    # Twelve events with nine made-up runs each. Number 4 is lost, and is only not checked.
    flood = [ours(first, 1, earlier=[ended(first + n, 1, 1) for n in range(1, 9)]) for first in range(2, 2 + 9 * 12, 9)]
    yield 16, 100, [*three, *flood, ours(1, 5, 4)]
    # A false event with a high number and a high confirmed number. Number 4 is lost. It stands in the false finding, and no other comes.
    yield 16, 100, [*three, ours(1, 50, 49), ours(1, 5, 4), ours(1, 6, 5)]
    # A false statement about run 1. Number 4 is lost.
    yield 16, 100, [*three, ours(2, 1, earlier=[ended(1, 40, 50, (41, 50))]), ours(1, 5, 4), ours(1, 6, 5)]
    # The false event has the number that the honest sender gives next.
    yield 16, 100, [*three, ours(1, 4), ours(1, 4, 3), ours(1, 5, 4)]
    # The false event has the number of one that is lost. So it is if two copies of a process share a run.
    yield 16, 100, [*three, ours(1, 4), ours(1, 5, 4)]
    # Seventeen false events with scattered numbers. Number 5 is lost.
    yield 16, 100, [*three, *(ours(1, number) for number in range(20, 54, 2)), ours(1, 4, 3), ours(1, 6, 5)]
    # A false event with number 1 comes before the honest one, whose statement is passed over.
    yield 16, 100, [*three, ours(2, 1), ours(2, 1, earlier=[ended(1, 4, 4)]), ours(2, 2, 1)]
    # Events that fail, and then a loss.
    yield 16, 100, [*three, "failed", "failed", ours(1, 5, 4)]


def drawn(rng):
    holes, runs, most = rng.choice((1, 1, 2, 2, 3)), rng.choice((2, 3, 3, 4)), rng.choice((3, 5, 9))
    names, events = range(1, rng.choice((3, 4, 6))), []
    for _ in range(rng.randrange(2, 11)):
        dice = rng.random()
        if dice < 0.06:
            events.append(rng.choice(("ordinary", "cloud-event", "failed", "failed")))
        elif dice < 0.2 and events:
            events.append(rng.choice(events))
        else:
            run, number = rng.choice(names), rng.choice((1, rng.randint(1, most)))
            earlier = None
            if number == 1 and rng.random() < 0.6:
                others = [name for name in names if name != run]
                earlier = []
                for name in rng.sample(others, min(len(others), rng.randint(1, min(2, runs - 1)))):
                    last = rng.randint(1, most)
                    confirmed = rng.randint(0, last)
                    unsure = [n for n in range(confirmed + 1, last + 1) if n == confirmed + 1 or rng.random() < 0.5]
                    stretches = [[n, n] for n in unsure if n - 1 not in unsure]
                    for stretch in stretches:
                        while stretch[1] + 1 in unsure:
                            stretch[1] += 1
                    earlier.append(ended(name, confirmed, last, *stretches))
            closing = rng.random() < 0.12
            more = earlier is not None and rng.random() < 0.2
            events.append(ours(run, number, rng.randint(0, number - 1), earlier, more, closing))
    return holes, runs, events


def main():
    arguments = [argument for argument in sys.argv[1:] if argument != "--check"]
    out = pathlib.Path(arguments[0]) if arguments else LISTS
    rng, rules = random.Random(SEED), list(broken())
    kept, seen = {name: [] for name, _ in rules}, set()
    for n in range(DRAWN):
        one = drawn(rng)
        key = json.dumps(one)
        if key in seen:
            continue
        seen.add(key)
        gives = event_checker.play(*one)
        if by_marks(*one) != gives:
            sys.exit(f"the function and the marks differ: {key}")
        for name, module in rules:
            place = kept[name]
            if len(place) == KEPT and place[-1][0] <= len(one[2]):
                continue
            try:
                differs = module.play(*one) != gives
            except Exception:  # a broken rule that only crashes shows nothing
                continue
            if differs:
                place.append((len(one[2]), n, one))
                place.sort(key=lambda each: each[:2])
                del place[KEPT:]
    chosen = sorted((each for place in kept.values() for each in place), key=lambda each: each[:2])
    lines = []
    for holes, runs, events in [*by_hand(), *by_harm(), *(one for _, _, one in chosen)]:
        gives, counts = event_checker.play(holes, runs, events)
        steps = [{"event": event, "gives": give} for event, give in zip(events, gives, strict=True)]
        line = {"holes": holes, "runs": runs, "steps": steps, "counts": counts}
        lines.append(json.dumps(line, separators=(",", ":")))
    lines = list(dict.fromkeys(lines))
    text = "\n".join(lines) + "\n"
    if "--check" in sys.argv:
        if out.read_bytes() != text.encode():
            sys.exit(f"{out.name} is not what this script makes")
    else:
        out.write_text(text, encoding="utf-8", newline="\n")
    print(f"{out.name}: {len(lines)} lists, {out.stat().st_size} bytes")


if __name__ == "__main__":
    main()
