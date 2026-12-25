"""Runs the measuring programs over the files of make_files.py, AT_ONCE at a time, and keeps what each prints.

Counts of allocations don't depend on how busy the computer is, so the runs may share it. Times would.

Usage: python3 measure.py GROUP BUILD_FOLDER FILES_FOLDER OUT_FOLDER AT_ONCE
GROUP is dotnet-bytes, dotnet-gc, rust or controls.
"""

import concurrent.futures
import pathlib
import subprocess
import sys

RUNTIMES = ["net10.0", "net11.0"]
# A gc run reads about this many bytes of files, whatever the size of one.
GC_BYTES = 10**9
CONTROL_FILES = ["200b-few-null", "64k-many-deflate"]


def dotnet(build, runtime, *args):
    program = build / "dotnet" / "bin" / "Allocations" / f"release_{runtime}" / "allocations.dll"
    return ["dotnet", str(program), *args]


def rust(build, *args):
    return [str(build / "rust" / "release" / "allocations"), *args]


def jobs(group, build, files):
    """The name and the command of each run."""
    for file in sorted(files.glob("*.avro")):
        name = file.stem
        for runtime in RUNTIMES:
            if group == "dotnet-bytes":
                yield f"{runtime}-bytes-{name}", dotnet(build, runtime, "bytes", str(file))
                yield f"{runtime}-fresh-{name}", dotnet(build, runtime, "bytes", str(file), "--fresh")
            if group == "dotnet-gc":
                passes = str(max(15, min(40, GC_BYTES // file.stat().st_size)))
                yield f"{runtime}-gc-{name}", dotnet(build, runtime, "gc", str(file), "--fresh", "--passes", passes)
        if group == "rust":
            yield f"rust-calls-{name}", rust(build, "calls", str(file))
            yield f"rust-fresh-{name}", rust(build, "calls", str(file), "--fresh-batch")
            yield f"rust-keep-{name}", rust(build, "calls", str(file), "--keep-batches")
            yield f"rust-places-{name}", rust(build, "places", str(file))
            yield f"rust-places-fresh-{name}", rust(build, "places", str(file), "--fresh-batch")
        if group == "controls" and name in CONTROL_FILES:
            yield f"rust-plant-{name}", rust(build, "calls", str(file), "--plant")
            for runtime in RUNTIMES:
                yield f"{runtime}-plant-{name}", dotnet(build, runtime, "bytes", str(file), "--plant")
                hold = dotnet(build, runtime, "gc", str(file), "--passes", "30", "--hold", "48")
                yield f"{runtime}-gc-hold-{name}", hold


def run(job, out):
    name, command = job
    done = subprocess.run(command, capture_output=True, text=True, check=False)
    (out / f"{name}.txt").write_text(done.stdout + done.stderr)
    return name, done.returncode


def main():
    group, build, files, out = sys.argv[1], *map(pathlib.Path, sys.argv[2:5])
    out.mkdir(parents=True, exist_ok=True)
    todo = list(jobs(group, build, files))
    if not todo:
        sys.exit(f"no runs for {group}")
    with concurrent.futures.ThreadPoolExecutor(int(sys.argv[5])) as pool:
        results = list(pool.map(lambda job: run(job, out), todo))
    failed = [name for name, code in results if code != 0]
    print(len(results), "runs,", len(failed), "failed:", *failed)
    sys.exit(bool(failed))


if __name__ == "__main__":
    main()
