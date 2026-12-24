# Third-party notices

## miniz_oxide

`src/capture/miniz.rs` and the files in `src/capture/miniz/` are adapted from
[miniz_oxide](https://github.com/Frommi/miniz_oxide), commit
`760072554b0e80efc832a681e3affba1e652a030`, folder `miniz_oxide/src`.

miniz_oxide is offered under MIT OR Zlib OR Apache-2.0. Spruit uses it under MIT OR Apache-2.0, and has changed it:

- The tables for fixed blocks are constants. A fixed block reads them and writes no table.
- The fast lookup table is filled by doubling it.
- Parts that this crate doesn't need are left out: compression, the streaming interface, serialisation, stopping at a
  block's end, the SIMD checksum, and the functions that return whole buffers or the checksums.
- `every_entry_of_the_fixed_tables_is_as_rfc_1951_says` and two proofs with Kani are new, and `fixed_table_lookup` tests
  the constants.

The Apache License, Version 2.0, is in `LICENSE-APACHE`. The MIT licence of miniz_oxide:

```text
MIT License

Copyright 2013-2014 RAD Game Tools and Valve Software
Copyright 2010-2014 Rich Geldreich and Tenacious Software LLC
Copyright (c) 2017 Frommi
Copyright (c) 2017-2026 oyvindln and miniz_oxide github contributors

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```
