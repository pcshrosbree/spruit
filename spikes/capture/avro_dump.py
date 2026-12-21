#!/usr/bin/env python3
"""A small Avro object-container-file reader (null and deflate codecs), driven by the schema in
each file's header, for looking at the spike's Event Hubs Capture blobs.

Usage: python avro_dump.py FOLDER  (a fetch_capture.py folder; writes FOLDER/report.json and
prints a table). Run with python3 -I.

Inside a file it bounds every length it reads: a string or bytes value, a block, a block's record
count and a deflate block's expanded size; a malformed file raises ValueError for the faults those
checks cover. Not every fault is checked: the byte size that comes with a negative-count map or
array block is read and not compared with the bytes the block takes. It loads each whole
file into memory and keeps every decoded record of a file, so it limits nothing beyond that: it is
a tool for spike captures, not a reader hardened against hostile input. Blob names from
list.json are turned into paths only inside FOLDER/blobs (blob_path).
"""

import datetime
import json
import pathlib
import struct
import sys
import zlib

MAX_LEN = 64 << 20
MAX_RECORDS = 1 << 20  # records in one block, so a record of zero bytes cannot make the count free


def blob_path(base, name):
    """The local path for blob NAME under BASE (a folder's blobs/), refusing any name that would
    resolve outside BASE, such as an absolute name or one with '..' parts."""
    root = pathlib.Path(base).resolve()
    path = (root / name).resolve()
    if not path.is_relative_to(root) or path == root:
        raise ValueError(f"blob name outside the blob folder: {name!r}")
    return path


class Reader:
    def __init__(self, data):
        self.d, self.i = data, 0

    def read(self, n):
        if n < 0 or n > MAX_LEN or self.i + n > len(self.d):
            raise ValueError(f"bad length {n} at {self.i}")
        b = self.d[self.i : self.i + n]
        self.i += n
        return b

    def long(self):
        shift = acc = 0
        while True:
            if shift > 63:
                raise ValueError("varint too long")
            b = self.read(1)[0]
            acc |= (b & 0x7F) << shift
            shift += 7
            if not b & 0x80:
                return (acc >> 1) ^ -(acc & 1)

    def bytes_(self):
        return self.read(self.long())


def decode(r, schema, names, path=""):
    """Returns (value, type tag) where the tag names the union branch for map values."""
    if isinstance(schema, str):
        if schema in names:
            return decode(r, names[schema], names, path)
        if schema == "null":
            return None
        if schema == "boolean":
            return r.read(1) != b"\x00"
        if schema in ("int", "long"):
            return r.long()
        if schema == "float":
            return struct.unpack("<f", r.read(4))[0]
        if schema == "double":
            return struct.unpack("<d", r.read(8))[0]
        if schema == "bytes":
            return r.bytes_()
        if schema == "string":
            return r.bytes_().decode("utf-8")
        raise ValueError(f"type {schema}")
    if isinstance(schema, list):
        idx = r.long()
        if not 0 <= idx < len(schema):
            raise ValueError(f"union index {idx}")
        branch = schema[idx]
        tag = branch if isinstance(branch, str) else branch.get("type")
        return {"__branch": tag, "v": decode(r, branch, names, path)}
    t = schema["type"]
    if t == "record":
        names[schema["name"]] = schema
        return {f["name"]: decode(r, f["type"], names, path + "." + f["name"]) for f in schema["fields"]}
    if t in ("map", "array"):
        out = {} if t == "map" else []
        while True:
            n = r.long()
            if n == 0:
                return out
            if n < 0:
                n = -n
                r.long()  # block size in bytes, not checked against the bytes the block takes
            if n > MAX_LEN:
                raise ValueError("block count")
            for _ in range(n):
                if t == "map":
                    k = r.bytes_().decode("utf-8")
                    out[k] = decode(r, schema["values"], names, path)
                else:
                    out.append(decode(r, schema["items"], names, path))
    if t == "enum":
        return schema["symbols"][r.long()]
    if t == "fixed":
        return r.read(schema["size"])
    return decode(r, t, names, path)


def read_file(data):
    r = Reader(data)
    if r.read(4) != b"Obj\x01":
        raise ValueError("not an Avro container")
    meta = decode(r, {"type": "map", "values": "bytes"}, {})
    sync = r.read(16)
    schema = json.loads(meta["avro.schema"])
    codec = meta.get("avro.codec", b"null").decode()
    records, blocks = [], 0
    while r.i < len(data):
        count = r.long()
        if not 0 <= count <= MAX_RECORDS:
            raise ValueError(f"block record count {count}")
        block = r.bytes_()
        if codec == "deflate":
            z = zlib.decompressobj(-15)
            block = z.decompress(block, MAX_LEN)
            if z.unconsumed_tail or not z.eof:
                raise ValueError("deflate block too large or truncated")
        elif codec != "null":
            raise ValueError(f"codec {codec}")
        br = Reader(block)
        for _ in range(count):
            records.append(decode(br, schema, {}))
        if br.i != len(block):
            raise ValueError(f"block has {len(block) - br.i} bytes after its {count} records")
        if r.read(16) != sync:
            raise ValueError("sync marker mismatch")
        blocks += 1
    return schema, codec, blocks, records


def parse_time(s):
    for fmt in ("%m/%d/%Y %I:%M:%S %p", "%Y-%m-%dT%H:%M:%S.%f%z", "%Y-%m-%dT%H:%M:%S%z"):
        try:
            t = datetime.datetime.strptime(s, fmt)
            return t if t.tzinfo else t.replace(tzinfo=datetime.timezone.utc)
        except ValueError:
            pass
    return None


def shown(folder, limit=120):
    """FOLDER as one short line: its repr, which escapes line breaks, cut to LIMIT characters and marked when cut."""
    r = repr(str(folder))
    return r if len(r) <= limit else r[: limit - 1] + "…"


def main():
    if len(sys.argv) < 2:
        sys.exit('usage: python3 -I spikes/capture/avro_dump.py "FOLDER"  (the folder fetch_capture.py printed)')
    folder = pathlib.Path(sys.argv[1])
    hint = "give the folder fetch_capture.py printed, before its counts"
    try:  # one read, so nothing can change between a check and the read
        text = (folder / "list.json").read_text()
    except (FileNotFoundError, NotADirectoryError):
        sys.exit(f"avro_dump.py: no list.json in {shown(folder)}; {hint}")
    except OSError as e:  # unreadable, or a name the system refuses, such as an overlong one
        sys.exit(f"avro_dump.py: cannot read list.json in {shown(folder)}: {e.strerror or type(e).__name__}; {hint}")
    listing = {b["name"]: b for b in json.loads(text)}
    report = []
    for name in sorted(listing):
        meta = listing[name]
        path = blob_path(folder / "blobs", name)
        row = {"name": name, "size": meta["size"], "created": meta["created"], "modified": meta["modified"]}
        parts = name.split("/")
        row["hub"], row["partition"] = parts[1], parts[2]
        row["name_time"] = "{}-{}-{}T{}:{}:{}Z".format(*parts[3:8], parts[8].split(".")[0])
        try:
            schema, codec, blocks, recs = read_file(path.read_bytes())
        except Exception as e:  # report and go on
            row["error"] = f"{type(e).__name__}: {e}"
            report.append(row)
            continue
        row.update(codec=codec, blocks=blocks, records=len(recs), fields=[f["name"] for f in schema.get("fields", [])])
        if recs:
            times = [r.get("EnqueuedTimeUtc") for r in recs]
            parsed = [parse_time(t) for t in times if isinstance(t, str)]
            row["enq_raw_first"] = times[0]
            if parsed and all(parsed):
                row["enq_min"], row["enq_max"] = min(parsed).isoformat(), max(parsed).isoformat()
            seqs = [r.get("SequenceNumber") for r in recs]
            row["seq_min"], row["seq_max"] = min(seqs), max(seqs)
            row["offset_sample"] = recs[0].get("Offset")
            ptypes, stypes, bodies = {}, {}, {}
            for rec in recs:
                for k, v in (rec.get("Properties") or {}).items():
                    ptypes.setdefault(k, set()).add(v["__branch"] if isinstance(v, dict) else type(v).__name__)
                for k, v in (rec.get("SystemProperties") or {}).items():
                    stypes.setdefault(k, set()).add(v["__branch"] if isinstance(v, dict) else type(v).__name__)
                body = rec.get("Body")
                bv = body["v"] if isinstance(body, dict) else body
                key = (
                    "null"
                    if bv is None
                    else (
                        "empty" if bv == b"" else ("json" if bv[:1] == b"{" else ("x" if bv[:1] == b"x" else "other"))
                    )
                )
                if key not in bodies:
                    bodies[key] = bv[:60].hex() if isinstance(bv, bytes) else None
            row["prop_types"] = {k: sorted(v) for k, v in sorted(ptypes.items())}
            row["sys_types"] = {k: sorted(v) for k, v in sorted(stypes.items())}
            row["bodies"] = bodies
            sample = {}
            for rec in recs:
                p = rec.get("Properties") or {}
                for k in ("p-long", "p-int", "p-time", "p-uuid", "p-bool"):
                    if k in p and k not in sample:
                        v = p[k]["v"] if isinstance(p[k], dict) else p[k]
                        sample[k] = v.hex() if isinstance(v, bytes) else v
            row["prop_samples"] = sample
        report.append(row)
    (folder / "report.json").write_text(json.dumps(report, indent=1, default=str) + "\n")
    print(f"{'hub':6} {'p':1} {'name time':20} {'created':20} {'recs':>5} {'enq min':20} {'enq max':20} size")
    for row in report:
        c = (row["created"] or "")[:19]
        print(
            f"{row['hub']:6} {row['partition']:1} {row['name_time'][:19]:20} {c:20} "
            f"{row.get('records', 'ERR'):>5} {row.get('enq_min', '-')[:19]:20} {row.get('enq_max', '-')[:19]:20} "
            f"{row['size']}{'  ' + row['error'] if 'error' in row else ''}"
        )
    print("report:", folder / "report.json")


if __name__ == "__main__":
    main()
