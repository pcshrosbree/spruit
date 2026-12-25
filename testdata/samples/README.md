# Files of the samples

> *The samples on the documentation site read these two Capture files. The events are invented. The tests compare what each sample prints with a file in `expected/`, and the site shows the same file.*

Both files come from [`make_sample_files.py`](../../spikes/capture-cases/make_sample_files.py). To change them, change the script and run it. `just spikes-cases-check` fails if a file is not what the script makes.

| File | What is in it |
| --- | --- |
| `readings.avro` | Six events of a greenhouse, in two blocks |
| `readings-cut.avro` | The same, cut off in the second block |

| Event | Block | Body | Else |
| --- | --- | --- | --- |
| 101 | 1 | JSON, north, 21.5 | Four properties, each of another type; a message id |
| 102 | 1 | JSON, south, 19.25 | |
| 103 | 1 | Empty | A property `kind` |
| 104 | 1 | None | A property `kind` |
| 107 | 2 | JSON, north, 22.0 | A property with a null value. 105 and 106 are missing, as numbers can be |
| 108 | 2 | JSON, south, 18.75 | |

The outputs in `expected/` are written by hand from the table above, not taken from a run. For `readings-cut.avro`, they follow
the specification: a block that is cut gives no event ([CAP-3](../../spec/capture-file.md)), so 101 to 104 come out and then the error. The block's
size runs past the end of the file, so the error is `length-exceeds-input`
([CAP-23](../../spec/capture-file.md)). Only what Apache's library says about its error is taken from a run.

In `expected/`, a name without a language holds for all three. `dotnet` is for C# and F#, and `apache-avro` for the comparison with that library.
