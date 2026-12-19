#!/usr/bin/env python3
"""Download every blob in the Capture container, read-only, into a new folder.

Usage: python fetch_capture.py OUT-PARENT

Creates OUT-PARENT/<UTC stamp>/ holding list.json (each blob's name, size, creation and
last-modified times) and blobs/ (every blob under its own name), and prints the folder. The other
tools in this folder read such a folder.

Settings come from the environment: SPRUIT_STORAGE (the storage account's blob endpoint, such as
https://ACCOUNT.blob.core.windows.net), SPRUIT_CONTAINER (the Capture container), and either all of
SPRUIT_TENANT, SPRUIT_CLIENT and SPRUIT_CERT (a service principal and a PEM file holding its
certificate and private key) or none of them (the Azure CLI's sign-in), as the live probes take
them. The identity needs only read access to the container, such as Storage Blob Data Reader. No
account keys are used.

Blob names start with the namespace name, so keep the downloaded folder private. OUT-PARENT must be
outside the checkout; links are followed before the check.
"""

import datetime
import json
import os
import pathlib
import sys

from azure.storage.blob import ContainerClient

sys.path.insert(0, str(pathlib.Path(__file__).parent))
sys.path.insert(1, str(pathlib.Path(__file__).parent.parent / "live"))
from avro_dump import blob_path  # noqa: E402
from spike_env import credential  # noqa: E402


def iso(t):
    return t.astimezone(datetime.timezone.utc).isoformat(timespec="seconds") if t else None


CHECKOUT = pathlib.Path(__file__).resolve().parent.parent.parent  # spikes/capture/ under the repository


def check_output_parent(parent):
    path = parent.resolve()
    # samefile also catches another spelling of the checkout, as on a case-insensitive file system.
    if path.is_relative_to(CHECKOUT) or any(p.exists() and p.samefile(CHECKOUT) for p in (path, *path.parents)):
        raise SystemExit(
            f"{parent} is inside the checkout: give a folder outside it, because blob names start with the "
            "namespace name"
        )


def main():
    parent = pathlib.Path(sys.argv[1])
    check_output_parent(parent)
    cred = credential()
    container = ContainerClient(os.environ["SPRUIT_STORAGE"], os.environ["SPRUIT_CONTAINER"], credential=cred)
    stamp = datetime.datetime.now(datetime.timezone.utc).strftime("%Y%m%dT%H%M%SZ")
    out = parent / stamp
    parent.mkdir(parents=True, exist_ok=True)
    out.mkdir(mode=0o700)
    (out / "blobs").mkdir(mode=0o700)
    listing = []
    for b in container.list_blobs():
        dest = blob_path(out / "blobs", b.name)  # refuses a name that would land outside blobs/
        listing.append(
            {"created": iso(b.creation_time), "modified": iso(b.last_modified), "name": b.name, "size": b.size}
        )
        dest.parent.mkdir(parents=True, exist_ok=True)
        dest.write_bytes(container.download_blob(b.name).readall())
    (out / "list.json").write_text(json.dumps(listing, indent=2, sort_keys=True) + "\n")
    files = [p for p in (out / "blobs").rglob("*") if p.is_file()]
    print(f"{out}: {len(listing)} blobs listed, {len(files)} downloaded, {sum(p.stat().st_size for p in files)} bytes")


if __name__ == "__main__":
    main()
