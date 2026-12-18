#!/usr/bin/env python3
"""Look up a sequence number's enqueued time in a fetch_capture.py folder.
Usage: seq_time.py FOLDER HUB PARTITION SEQ [SEQ...]"""

import datetime
import pathlib
import sys

sys.path.insert(0, str(pathlib.Path(__file__).parent))
import avro_dump  # noqa: E402

folder, hub, part = pathlib.Path(sys.argv[1]), sys.argv[2], sys.argv[3]
want = {int(s) for s in sys.argv[4:]}
EPOCH = datetime.datetime(1970, 1, 1, tzinfo=datetime.timezone.utc)
for p in sorted((folder / "blobs").glob(f"*/{hub}/{part}/**/*.avro")):
    _, _, _, recs = avro_dump.read_file(p.read_bytes())
    for rec in recs:
        if rec["SequenceNumber"] in want:
            x = rec["SystemProperties"]["x-opt-enqueued-time"]
            t = EPOCH + datetime.timedelta(milliseconds=x["v"] if isinstance(x, dict) else x)
            print(
                f"{hub} p{part} seq {rec['SequenceNumber']}: enqueued {t.isoformat(timespec='milliseconds')} "
                f"(blob {p.relative_to(folder / 'blobs')})"
            )
