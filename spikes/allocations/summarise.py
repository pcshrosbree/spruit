"""Prints what the runs of measure.py found, as Markdown tables.

Usage: python3 summarise.py OUT_FOLDER
"""

import pathlib
import re
import sys

FILES = [f"{b}-{c}-{k}" for b in ("200b", "64k", "200k") for c in ("few", "many") for k in ("null", "deflate")]
FILES += ["mixed-null", "mixed-deflate"]
STEPS = ["header", "schema", "construct", "first-block", "later-blocks", "resolve", "end"]


def table(title, heads, rows):
    print(f"\n### {title}\n")
    print("|", " | ".join(heads), "|")
    print("|", " | ".join(["---"] + ["---:"] * (len(heads) - 1)), "|")
    for row in rows:
        print("|", " | ".join(f"{cell:,}" if isinstance(cell, int) else str(cell) for cell in row), "|")


def number(text, pattern):
    found = re.search(pattern + r" (-?\d+)", text)
    if not found:
        raise ValueError(f"no {pattern!r}")
    return int(found[1])


def public_read(out, runtime, name):
    """The bytes for each event with a new batch for each file, as the public read has it."""
    text = (out / f"{runtime}-fresh-{name}.txt").read_text()
    return round(sum(number(text, f"step {step}") for step in STEPS) / number(text, "events"))


def bytes_rows(out, runtime):
    """All from the last pass, but for the spread."""
    for name in FILES:
        text = (out / f"{runtime}-bytes-{name}.txt").read_text()
        events = number(text, "events")
        steps = {step: number(text, f"step {step}") for step in STEPS}
        yield [
            name,
            events,
            round(sum(steps.values()) / events),
            public_read(out, runtime, name),
            steps["header"] + steps["schema"] + steps["construct"],
            number(text, "unexplained resolve"),
            number(text, "unexplained read"),
            number(text, "most") - number(text, "second half: least"),
        ]


def ledger_rows(out, runtime, names):
    places = {}
    for name in names:
        text = (out / f"{runtime}-bytes-{name}.txt").read_text()
        events = number(text, "events")
        for place, count, size in re.findall(r"ledger (.+): count (\d+) .* bytes (\d+)", text):
            places.setdefault(place, {})[name] = (int(count) / events, int(size) / events)
    for place, found in places.items():
        cells = [found.get(name, (0, 0)) for name in names]
        yield [place, *(cell for count, size in cells for cell in (f"{count:g}", f"{size:.0f}"))]


def gc_rows(out, runtime):
    for name in FILES:
        text = (out / f"{runtime}-gc-{name}.txt").read_text()
        allocated = number(text, "allocated")
        looked, every = map(int, re.search(r"looked at (\d+) of (\d+)", text).groups())
        yield [
            name,
            number(text, "events"),
            allocated // 10**6,
            *(f"{number(text, f'gen{i}') * 10**9 / allocated:.1f}" for i in range(3)),
            f"{looked} of {every}",
            f"{number(text, 'without the file') / looked / 10**6:.2f}",
            number(text, "after") - number(text, "collection: before"),
        ]


def rust_rows(out, kind):
    steps = [
        "first pass, first block",
        "first pass, later blocks",
        "first pass, resolve",
        "open",
        "first block",
        "later blocks",
        "resolve",
    ]
    for name in FILES:
        text = (out / f"rust-{kind}-{name}.txt").read_text()
        cells = []
        for step in steps:
            found = re.search(rf"^step {step} calls (\d+) bytes (\d+)$", text, re.MULTILINE)
            cells.append(f"{int(found[1]):,} / {int(found[2]):,}")
        yield [name, *cells, number(text, "most in use besides the file")]


def main():
    out = pathlib.Path(sys.argv[1])
    two = ["200b-few-null", "200b-many-null"]
    for runtime in ("net10.0", "net11.0"):
        heads = [
            "File",
            "Events",
            "Bytes per event",
            "In the public read",
            "Opening, per file",
            "Resolving, not in the ledger, per file",
        ]
        heads += ["Reading, not in the ledger, per file", "Spread, second half of the passes"]
        table(f"{runtime}: bytes in one pass over the file", heads, bytes_rows(out, runtime))
        heads = ["Place", *(f"{name}: {what}" for name in two for what in ("count", "bytes"))]
        table(f"{runtime}: the ledger, for each event", heads, ledger_rows(out, runtime, two))
        heads = ["File", "Events", "MB allocated", "Gen 0 per GB", "Gen 1 per GB", "Gen 2 per GB"]
        heads += ["Looked at", "MB kept, mean", "Live heap's growth, bytes"]
        table(f"{runtime}: collections", heads, gc_rows(out, runtime))
    heads = [
        "File",
        "First file, first block",
        "First file, later blocks",
        "First file, resolve",
        "Open",
        "First block",
        "Later blocks",
    ]
    heads += ["Resolve", "Most bytes in use"]
    kinds = {
        "calls": "one batch used again",
        "fresh": "a new batch for each block",
        "keep": "all batches of a file kept",
    }
    for kind, what in kinds.items():
        table(f"Rust: requests / bytes asked for, {what}", heads, rust_rows(out, kind))


if __name__ == "__main__":
    main()
