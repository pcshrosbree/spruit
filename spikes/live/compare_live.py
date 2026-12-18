#!/usr/bin/env python3
"""Spike A: three-way comparison for quiet partition 0: as sent, as delivered live, as Capture stored it.

Usage: python compare_live.py CAPTURE-FOLDER LIVE-FOLDER START END [EXCLUDED-SEQ...]
  START, END     the window probe_live.py was asked for (ISO 8601 UTC, inclusive)
  EXCLUDED-SEQ   sequence numbers left out of the live read on purpose (probe_live.py's SKIP-SEQ),
                 such as the Python-sent decimal128 event azure-eventhub 5.15.1 cannot receive
                 (Azure/azure-sdk-for-python#50470)

"As sent" is what probe_once.py and probe_header.py set, by construction. "Live" is
LIVE-FOLDER/live-quiet0.jsonl from probe_live.py. "Capture" is a fetch_capture.py folder fetched
after the window's blobs were written. Coverage is measured against the requested window: every
Capture record enqueued in it is expected live unless excluded on purpose, and records missing
before the first live event, after the last, or between are listed apart. Writes
LIVE-FOLDER/THREE-WAY.md and prints it.

The Capture side is whatever quiet/0 blobs are in CAPTURE-FOLDER/blobs, found by a glob; list.json
is not consulted, so a blob missing from the folder is not detected and its events are simply not
expected. Fetch the folder after the window's blobs exist, and check its blob count first.
"""

import base64
import datetime
import json
import pathlib
import sys

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent.parent / "capture"))
import avro_dump  # noqa: E402

folder = pathlib.Path(sys.argv[1])
OUT = pathlib.Path(sys.argv[2])
START = datetime.datetime.fromisoformat(sys.argv[3].replace("Z", "+00:00"))
END = datetime.datetime.fromisoformat(sys.argv[4].replace("Z", "+00:00"))
EXCLUDED = sorted(int(s) for s in sys.argv[5:])
EPOCH = datetime.datetime(1970, 1, 1, tzinfo=datetime.timezone.utc)
live_all = {r["seq"]: r for r in (json.loads(line) for line in (OUT / "live-quiet0.jsonl").read_text().splitlines())}
# Only live rows enqueued inside the window take part; any others are listed and left out.
live = {s: r for s, r in live_all.items() if START <= datetime.datetime.fromisoformat(r["enqueued"]) <= END}
live_out = sorted(set(live_all) - set(live))
cap = {}
for p in sorted((folder / "blobs").glob("*/quiet/0/**/*.avro")):
    for r in avro_dump.read_file(p.read_bytes())[3]:
        cap[r["SequenceNumber"]] = r


def cap_time(rec):
    x = rec["SystemProperties"]["x-opt-enqueued-time"]
    return EPOCH + datetime.timedelta(milliseconds=x["v"] if isinstance(x, dict) else x)


window = sorted(s for s, rec in cap.items() if START <= cap_time(rec) <= END)
capw = {s: cap[s] for s in window}  # the Capture records the totals and comparisons use

SENT = {  # what the probe scripts set, by spruit-probe name
    "ulong-above-signed-max": "ulong 9223372036854775813",
    "float32": "float 1.25",
    "decimal128": "decimal128 12.5",
    "symbol": "symbol sym",
    "null": "null",
    "list": "list [1, 'a']",
    "map": "map {'k': 1}",
    "byte": "byte -5",
    "ushort": "ushort 65000",
    "uint": "uint 4000000000",
}


def capv(v):
    if isinstance(v, dict) and "__branch" in v:
        x = v["v"]
        return f"{v['__branch']}:{x.hex() if isinstance(x, bytes) else x!r}"
    return repr(v)


def livev(t):
    kind, val = t
    if kind == "bytes":
        return f"bytes:{val.lower()}"
    if kind in ("list", "dict"):
        return f"{kind}:{json.dumps(val)[:60]}"
    return f"{kind}:{val!r}"


def kname(k):
    """A live map key as text: the SDK decodes some keys as bytes."""
    return bytes.fromhex(k[1]).decode() if k[0] == "bytes" else str(k[1])


def lprops(r, section="application_properties"):
    return {kname(k): v for k, v in r[section]}


missing = [s for s in window if s not in live and s not in EXCLUDED]
lead = [s for s in missing if not live or s < min(live)]
trail = [s for s in missing if live and s > max(live)]
inner = [s for s in missing if s not in lead and s not in trail]
outside = sorted(s for s in live if s not in window)
lines = ["# Three-way comparison, quiet partition 0 (sent / live / Capture)", ""]
lines += [
    f"Window {START.isoformat()} to {END.isoformat()}: Capture records {len(window)}"
    f"{f' (seq {window[0]}..{window[-1]})' if window else ''}; live events {len(live)}"
    f"{f' (seq {min(live)}..{max(live)})' if live else ''}; left out of the live read on purpose: "
    f"{[s for s in EXCLUDED if s in window]}; in Capture but not in the live read: before the first live "
    f"event {lead}, after the last {trail}, between {inner}; live events not in the window's Capture "
    f"records: {outside}; live rows enqueued outside the window, left out: {live_out}.",
    "",
]
lines += [
    "## Application property values (probe 1)",
    "",
    "| Probe | Sent | Live (SDK type:value) | Capture (Avro branch:value) |",
    "|---|---|---|---|",
]
excluded = []
for seq in sorted(cap):
    props = cap[seq].get("Properties") or {}
    name = props.get("spruit-probe")
    name = name["v"] if isinstance(name, dict) else name
    if name not in SENT:
        continue
    if seq not in window:  # another run of the probe, outside the requested window
        excluded.append((name, seq))
        continue
    lv = livev(lprops(live[seq])["p-value"]) if seq in live else "not in the live read"
    lines.append(f"| {name} (seq {seq}) | {SENT[name]} | {lv} | {capv(props.get('p-value'))} |")
if excluded:
    lines += ["", f"Probe events in Capture outside the live window, not compared: {excluded}"]
lines += ["", "## Other sections (probes 1 and 2): live, then Capture `SystemProperties`", ""]
for seq in sorted(capw):
    props = capw[seq].get("Properties") or {}
    name = props.get("spruit-probe")
    name = name["v"] if isinstance(name, dict) else name
    if (
        name
        not in ("amqp-properties", "header", "footer", "delivery-annotations", "annotation-types", "properties-rest")
        or seq not in live
    ):
        continue
    r = live[seq]
    lp = {k: livev(v) for k, v in (r["properties"] or {}).items() if v[0] != "None"}
    hd = {k: livev(v) for k, v in (r["header"] or {}).items() if v[0] != "None"}
    an = {kname(k): livev(v) for k, v in r["annotations"]}
    ft = {kname(k): livev(v) for k, v in r["footer"]}
    da = {kname(k): livev(v) for k, v in r["delivery_annotations"]}
    sp = {k: capv(v) for k, v in (capw[seq].get("SystemProperties") or {}).items()}
    lines.append(f"- **{name}** (seq {seq})")
    lines.append(f"  - live properties section: {lp}")
    lines.append(f"  - live header: {hd}")
    lines.append(f"  - live annotations: {an}")
    lines.append(f"  - live footer: {ft}; delivery annotations: {da}")
    lines.append(f"  - Capture SystemProperties: {sp}")
lines += ["", "## Every event: hub-assigned fields and bodies, live against Capture", ""]
diff_off = diff_time = diff_body = 0
matched = [s for s in sorted(live) if s in capw]
for seq, r in sorted(live.items()):
    c = capw.get(seq)
    if c is None:
        lines.append(f"- seq {seq}: not in the window's Capture records")
        continue
    cap_t = cap_time(c).isoformat(timespec="milliseconds")
    if r["offset"] != c["Offset"]:
        diff_off += 1
    if r["enqueued"] != cap_t:
        diff_time += 1
    body = c["Body"]["v"] if isinstance(c["Body"], dict) else c["Body"]
    if r["body_type"].endswith("DATA"):
        same = base64.b16decode(r["body"][1]) == body if r["body"][0] == "bytes" else False
        if not same:
            diff_body += 1
            lines.append(f"- seq {seq}: data body differs")
lines.append(
    f"Live events in the window compared with Capture: {len(matched)}; not in the window's Capture records: "
    f"{len(live) - len(matched)}. Among those compared: offsets differing: {diff_off}; "
    f"millisecond enqueued times differing: {diff_time}; "
    f"data bodies differing: {diff_body} (value and sequence bodies: see below)."
)
vs = [(s, live[s]) for s in matched if not live[s]["body_type"].endswith("DATA")][:4]
for s, r in vs:
    body = capw[s]["Body"]["v"] if isinstance(capw[s]["Body"], dict) else capw[s]["Body"]
    lines.append(f"- seq {s} {r['body_type']}: live {livev(r['body'])}; Capture bytes {body.hex()}")
text = "\n".join(lines) + "\n"
(OUT / "THREE-WAY.md").write_text(text)
print(text)
