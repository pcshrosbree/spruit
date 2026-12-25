# What reading Capture files allocates

> *Two programs, in .NET and in Rust, read Capture files made here with the library's own code and count what that allocates and where.
> Nothing here needs Azure, and nothing here is part of Spruit. The [results page](../results/allocations.md) has what they found.*

## Counting

This needs Python 3.11 or later, the .NET SDK and the Rust version that the repository names, and the runtimes of .NET 10 and 11. From the root
of the repository:

```sh
python3 spikes/allocations/make_files.py FILES
dotnet build spikes/allocations/dotnet/Allocations.csproj -c Release --artifacts-path BUILD/dotnet
cargo build --release --manifest-path spikes/allocations/rust/Cargo.toml --target-dir BUILD/rust
python3 spikes/allocations/measure.py dotnet-bytes BUILD FILES OUT 1
python3 spikes/allocations/measure.py dotnet-gc BUILD FILES OUT 1
python3 spikes/allocations/measure.py rust BUILD FILES OUT 1
python3 spikes/allocations/summarise.py OUT
```

`python3 spikes/allocations/measure.py controls BUILD FILES OUT 1` runs the checks that the counts can fail:
they add one allocation for each event, which has to show in the step `resolve` as 48 bytes more in .NET, and as one call and 24 bytes more in Rust.
In the names of the files, `null` means uncompressed. In the table of collections, each generation is counted by itself: add them for all
collections. The programs compile the library's source
files into themselves, since the types they need are internal. They fit the library at commit [`f54373f`](https://github.com/pcshrosbree/spruit/commit/f54373fd676e1f7a5caaa87a71a380ed0909d0cf);
a later change of those types can stop them from building.

These are counts, not times. The number of collections depends on the computer. Memory outside the .NET heap is not counted.
