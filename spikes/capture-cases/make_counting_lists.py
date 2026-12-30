"""Write the lists of steps for the object that counts events: some by hand, the others drawn from a fixed seed. For each rule that check_counting_lists.py breaks,
the shortest drawn lists that notice it stay, with and without misuse. Usage: python3 spikes/capture-cases/make_counting_lists.py [--check] [OUT]
With --check, it writes nothing and says whether the file is what it would write."""

import json
import pathlib
import random
import sys

import event_counter
from check_counting_lists import LISTS, answer, broken, by_history, is_misuse

SEED, DRAWN, KEPT = 1, 60_000, 3


def add(answers="fits", source="a"):
    return {"add": answers, "source": source}


BEGIN, END = {"begin": None}, {"end": None}


def batch(n, send="ok", source="a"):
    return [BEGIN, *[add(source=source)] * n, {"send": send}]


def by_hand():
    """Mistakes that somebody could well make: the greatest number, and the steps."""
    ok, fails, cancelled = {"close": "ok"}, {"close": "fails"}, {"close": "cancelled-before"}
    yield 9, batch(2) + batch(1)
    # A batch that is never sent between two that are.
    yield 9, [*batch(2), BEGIN, add(), add(), END, *batch(1)]
    yield 9, [*batch(2), *batch(2, "cancelled-before"), *batch(1)]
    # A refused event in the middle of a batch, and one that finds no room.
    yield 9, [BEGIN, add(), add("refused"), add(), add("no-room"), add(), {"send": "ok"}, *batch(1)]
    # The first event of a new run is lost, so the run after it names both.
    yield 9, batch(2) + batch(1, "fails") + batch(2, "fails") + batch(1)
    # Eight, nine and ten runs in a row to be named, and what the batch after that says.
    for runs in (8, 9, 10):
        yield 9, [step for _ in range(runs) for step in batch(1, "fails")] + batch(1) + batch(1, "fails") + batch(1)
    # A closing event names eight of nine and is confirmed. The run after it names only the closed one, and says nothing of more.
    yield 9, [*[step for _ in range(9) for step in batch(1, "fails")], ok, *batch(1)]
    # Two events whose fate nobody knows, behind three that are confirmed.
    yield 9, [*batch(3), *batch(2, "fails"), *batch(1)]
    yield 9, [*batch(3), *batch(2, "pending"), END, *batch(1)]
    # The source of a batch that was given up is that of the closing event. A batch that was never sent leaves nothing to close.
    yield 9, [*batch(1, source="a"), *batch(1, "pending", source="b"), END, {"stale": "ok"}, ok]
    yield 9, [*batch(1, source="a"), *batch(1, "cancelled-before", source="b"), ok]
    yield 9, [*batch(1, "cancelled-before"), ok, *batch(1)]
    # A batch that is over is still there, and the next one has begun: at the end of a block in C#, for example.
    for first in ([BEGIN, add("throws")], batch(1), batch(1, "fails"), [*batch(1, "pending"), END]):
        yield 9, [*first, BEGIN, add(), {"old": "end"}, add(), {"send": "ok"}, *batch(1)]
    yield 9, [*batch(1), *batch(1, "pending"), {"old": "end"}, {"late": "ok"}, *batch(1)]
    yield 9, [*batch(1), BEGIN, add(), {"old": "add"}, {"old": "send"}, {"send": "ok"}, *batch(1)]
    # The lost batch is used on after its send.
    yield 9, [BEGIN, add("throws"), {"send": "ok"}, add(), {"send": "ok"}, *batch(1)]
    # The batch behind a full run is never sent, so the closing event is the first one to name that run.
    yield 1, [*batch(1, source="a"), *batch(1, "cancelled-before", source="b"), ok]
    # A send that was pending ends well, and its source counts.
    yield 9, [*batch(1, source="a"), *batch(1, "pending", source="b"), {"late": "ok"}, ok]
    # So does its confirmation: the closed run after it names only its own.
    yield 9, [*batch(1, "fails"), *batch(1, "pending"), {"late": "ok"}, ok, *batch(1)]
    # An old batch is ended and an old send ends, all while the next one is being sent.
    yield (
        9,
        [*batch(2, "pending"), END, *batch(1, "pending"), {"old": "end"}, {"stale": "ok"}, {"late": "ok"}, *batch(1)],
    )
    # Two batches were given up, and their sends end in two ways.
    for one, two in (("ok", "fails"), ("fails", "ok")):
        yield 9, [*batch(2, "pending"), END, *batch(1, "pending"), END, {"stale": one}, {"stale": two}, *batch(1)]
    # An answer that comes too late, and one that comes in time.
    for late in ("ok", "fails"):
        yield 9, [*batch(2), *batch(1, "pending"), END, {"stale": late}, *batch(1)]
        yield 9, [*batch(2), *batch(1, "pending"), {"late": late}, END, *batch(1)]
    # The send of a batch that was given up ends when the next batch is open, when it is being sent, or when it is confirmed.
    for stale in ({"stale": "ok"}, {"stale": "fails"}):
        yield 9, [*batch(2), *batch(1, "pending"), END, *batch(2, "pending"), stale, {"late": "ok"}, *batch(1)]
        yield 9, [*batch(2), *batch(1, "pending"), END, *batch(2, "pending"), stale, {"late": "fails"}, *batch(1)]
        yield 9, [*batch(1, "pending"), END, BEGIN, add(), stale, add(), {"send": "ok"}, *batch(1)]
        yield 9, [*batch(1, "pending"), END, *batch(1), stale, *batch(1), ok, *batch(1)]
    yield (
        9,
        [
            *batch(1, "pending"),
            END,
            *batch(1, "pending"),
            END,
            *batch(1, "pending"),
            {"stale": "ok"},
            {"stale": "ok"},
            {"late": "ok"},
            *batch(1),
        ],
    )
    # The closing event: twice, after a failure, after nothing, and with nothing new since.
    yield 9, [ok, *batch(2), ok, ok, *batch(1), ok]
    yield 9, [*batch(2), fails, fails, ok, *batch(1)]
    yield 9, [*batch(2), cancelled, ok, *batch(1)]
    yield 9, [*batch(2, "fails"), ok, *batch(1)]
    yield 9, [*batch(1), ok, BEGIN, add(source="b"), END, ok, *batch(1, source="b"), ok]
    # Its source: the last event of the last batch that went out.
    yield 9, [BEGIN, add(source="a"), add(source="b"), {"send": "ok"}, BEGIN, add(source="a"), END, ok]
    yield 9, [*batch(1, source="a"), *batch(1, "fails", source="b"), ok]
    # The greatest number: in a batch, at its end, and for a closing event.
    yield 3, [BEGIN, add(), add(), add(), add(), add("throws"), {"send": "ok"}, *batch(1)]
    yield 3, batch(2) + batch(2) + batch(1)
    yield 3, [*batch(3), ok, *batch(1)]
    yield 3, [*batch(3), *batch(1, "fails"), *batch(1)]
    yield 3, [*batch(2), ok, *batch(1)]
    yield 1, batch(1) + batch(1) + batch(1, "fails") + batch(1)
    # The program's function throws during an add: the batch is over, and the next one can begin at once or after the end of this one.
    yield 9, [*batch(1), BEGIN, add(), add("throws"), add(), {"send": "ok"}, END, *batch(1)]
    yield 9, [*batch(1), BEGIN, add(), add("throws"), *batch(1)]
    yield (
        9,
        [
            *batch(1),
            BEGIN,
            add(),
            add("throws"),
            add("refused"),
            add("no-room"),
            {"send": "cancelled-before"},
            ok,
            *batch(1),
        ],
    )
    # A batch that is over is ended once more, as at the end of a block in C#.
    yield 9, [*batch(2), END, *batch(1), END, END, ok, END]
    yield 9, [*batch(2, "fails"), END, *batch(1, "cancelled-before"), END, *batch(1)]
    # An event with a mistake, when there is no number left.
    yield 2, [BEGIN, add(), add(), add("refused"), add("no-room"), add("throws"), add(), {"send": "ok"}, *batch(1)]
    # Batches without an event.
    yield 9, [*batch(0), ok, *batch(1), *batch(0, "fails"), *batch(1), BEGIN, add("refused"), {"send": "ok"}, *batch(1)]
    # Misuse: each call at a moment when it throws.
    yield 9, [BEGIN, BEGIN, add(), ok, {"send": "ok"}, {"send": "ok"}, add(), END, *batch(1)]
    yield (
        9,
        [
            BEGIN,
            END,
            add(),
            {"send": "ok"},
            END,
            *batch(1, "pending"),
            BEGIN,
            add(),
            {"send": "ok"},
            ok,
            {"late": "ok"},
            *batch(1),
        ],
    )


def drawn(rng):
    limit, steps = rng.choice((1, 2, 3, 9, 9, 9)), []
    careful = rng.random() < 0.7  # a program that doesn't call out of turn
    state, given_up, begun = "none", 0, 0
    for _ in range(rng.randrange(2, 16)):
        if careful:
            calls = {
                "none": ("begin",) * 6 + ("close", "close", "end"),
                "open": ("add", "add", "add", "send", "send", "end"),
                "pending": ("late", "end"),
            }[state]
        else:
            calls = ("begin", "add", "add", "send", "end", "late", "close", "old")
        # A call needs its batch, and an answer its send.
        calls = [
            call
            for call in calls
            if begun >= {"add": 1, "send": 1, "end": 1, "old": 2}.get(call, 0)
            and (call != "late" or state == "pending")
        ]
        call = "stale" if given_up and rng.random() < 0.3 else rng.choice(calls)
        if call == "add":
            steps.append(add(rng.choice(("fits",) * 6 + ("no-room", "refused", "throws")), rng.choice("ab")))
        elif call == "send":
            how = rng.choice(("ok", "ok", "ok", "fails", "fails", "cancelled-before", "pending"))
            steps.append({"send": how})
        else:
            steps.append(
                {
                    call: {
                        "late": rng.choice(("ok", "fails")),
                        "stale": rng.choice(("ok", "fails")),
                        "old": rng.choice(("end", "end", "add", "send")),
                        "close": rng.choice(("ok", "ok", "fails", "cancelled-before")),
                    }.get(call)
                }
            )
        # What the program knows of its batch, from what the calls give.
        one = event_counter.Counter(limit)
        for step in steps:
            (name, value), *more = step.items()
            getattr(one, name)(
                *([value, dict(more)["source"]] if name == "add" else [] if name in ("begin", "end") else [value])
            )
        begun += call == "begin" and state == "none"
        given_up += (call == "end" and state == "pending") - (call == "stale")
        state = "none" if one.batch is None else "pending" if one.pending else "open"
    return limit, steps


def main():
    arguments = [argument for argument in sys.argv[1:] if argument != "--check"]
    out = pathlib.Path(arguments[0]) if arguments else LISTS
    rng, rules = random.Random(SEED), list(broken())
    kept = {(name, misuse): [] for name, _ in rules for misuse in (False, True)}
    seen = set()
    for n in range(DRAWN):
        limit, steps = drawn(rng)
        key = json.dumps([limit, steps])
        if key in seen:
            continue
        seen.add(key)
        gives = answer(event_counter, limit, steps)
        if by_history(limit, steps) != gives:
            sys.exit(f"the function and the history differ: {key}")
        misuse = is_misuse(gives, limit, steps)
        for name, module in rules:
            place = kept[name, misuse]
            if len(place) == KEPT and place[-1][0] <= len(steps):
                continue
            try:
                differs = answer(module, limit, steps) != gives
            except Exception:  # a broken rule that only crashes shows nothing
                continue
            if differs:
                place.append((len(steps), n, limit, steps))
                place.sort(key=lambda one: one[:2])
                del place[KEPT:]
    lists = [
        *by_hand(),
        *(
            (limit, steps)
            for _, _, limit, steps in sorted((one for place in kept.values() for one in place), key=lambda one: one[:2])
        ),
    ]
    lines = []
    for limit, steps in lists:
        gives = answer(event_counter, limit, steps)
        line = {"limit": limit} | ({"misuse": True} if is_misuse(gives, limit, steps) else {})
        line["steps"] = [{"do": step, "gives": give} for step, give in zip(steps, gives, strict=True)]
        lines.append(json.dumps(line, separators=(",", ":")))
    lines = list(dict.fromkeys(lines))
    text = "\n".join(lines) + "\n"
    if "--check" in sys.argv:
        if out.read_bytes() != text.encode():
            sys.exit(f"{out.name} is not what this script makes")
    else:
        out.write_text(text, encoding="utf-8", newline="\n")
    print(
        f"{out.name}: {len(lines)} lists, {sum('misuse' in line for line in lines)} with misuse, {out.stat().st_size} bytes"
    )


if __name__ == "__main__":
    main()
