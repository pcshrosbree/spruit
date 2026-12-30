# Files of the samples

> *The samples on the documentation site read three of these Capture files, and the examples in the READMEs of `Spruit.Envelopes` and `spruit-envelopes` the fourth. The events are invented. The tests compare what each program prints with what its page shows: for the site a file in `expected/`, and for the package and the crate their READMEs.*

The files come from [`make_sample_files.py`](../../spikes/capture-cases/make_sample_files.py). To change them, change the script and run it. `just spikes-cases-check` fails if a file is not what the script makes.

| File | What is in it |
| --- | --- |
| `readings.avro` | Six events of a greenhouse, in two blocks |
| `readings-cut.avro` | The same, cut off in the second block |
| `readings-many-notes.avro` | The same events, with 68 entries of its own in the header. With the schema and the codec these are 70 |
| `numbered.avro` | Six events, 201 to 206, five of which [carry a number](../../spec/envelopes.md): 1 as texts, 2 as bytes under the prefix `ce_`, and 3 with a null key. 204 is an ordinary one. In 205, the source was changed after the check value was made. 206 has one key twice |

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
([CAP-23](../../spec/capture-file.md)). `readings-many-notes.avro` goes over the limit `metadata-entries`, which is 64 ([the limits](../../spec/capture-file.md)). Only what Apache's library says about its error is taken from a run.

In `expected/`, a name without a language holds for all three. `dotnet` is for C# and F#, and `apache-avro` for the comparison with that library.
