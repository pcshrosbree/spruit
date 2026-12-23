# 0042. Parts of a schema that do not affect reading are not checked

> *Spruit reads a Capture file if its schema says the same as an expected one in everything that decides how the events are read. It does not check the other parts, such as `doc` or `default`, so they may break Avro's rules. The
> reader reports that the schema's text differs. This replaces the words "a valid Avro schema" in decision 0037.*

- **Status:** Accepted
- **Date:** 2026-12-23
- **Deciders:** Peter Shrosbree
- **Issue:** [#114](https://github.com/pcshrosbree/spruit/issues/114)

## Context

Every Capture file holds its schema as JSON. [Decision 0037](0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md) says in its point 2 that a file is read if its schema is "a valid Avro schema" with the same names, types and order
as an expected one. Whether a schema is valid also depends on parts that do not change how one stored byte is read:

| Part | What it is for |
| --- | --- |
| `doc` | A description for people |
| `aliases` | Other names, for programs that convert between schemas |
| `order` | How to sort records |
| `default` | A value for a field that a file lacks, taken from the schema of the program that reads it, never from the file's own |
| Any attribute that Avro does not define for the place where it stands, such as `fields` on a `long` | Whatever its writer likes |

An example is a field with the expected name and type, and `"order": "sideways"`. Avro allows only `ascending`, `descending` and `ignore` there. The data is stored in the same way whatever it says. Nobody working on Spruit has seen such a file.

## Decision

1. **Spruit does not check the parts in this table.** A schema that is an expected one in everything else is an expected schema, also if one of these parts breaks a rule of Avro. So Spruit's own decoder reads the file.
2. **The reader reports that the schema's text differs** from the known one, as for every other harmless difference (decision 0037, points 2 and 3).
3. **Everything that decides how the events are read is still compared:** the record's full name, the fields, their types and the members of each union, all in their order, and the logical types.
4. **The rules for the schema's text as JSON hold for the whole text,** these parts included ([CAP-14](../../spec/capture-file.md#the-schema)). So a schema that has the same attribute twice in one object is refused, wherever that is.
5. **This replaces the words "a valid Avro schema" in point 2 of decision 0037.** The rest of that decision stands.

[CAP-12 to CAP-14](../../spec/capture-file.md#the-schema) state these rules.

## Consequences

- **A mistake that does no harm does not stop a reader.** The events arrive, and the report means that the difference is not silent.
- **Spruit is no judge of whether a schema is valid.** Another program may refuse a file that Spruit reads.
- **Both languages give the same answer** with little code, and without an Avro library.
- **Spruit's own decoder still refuses a schema that is not an expected one,** whether Avro allows it or not. A decoder that replaces it may accept such a schema, as decision 0037 says.

## Alternatives considered

### Refuse such a file

This is what decision 0037 said. The partition would stop at the file until a release of Spruit reads it, over a mistake that changes no event. Both languages would need checks of `doc`, `aliases`, `order` and `default`, with their tests. There is no
agreed answer to copy: of the two Avro libraries that were tried, `apache-avro` 0.23 for Rust and `Apache.Avro` 1.12.1 for .NET, only the second refuses the `order` above, and only the first refuses a string as the `default` of a number.

### Leave the question to an Avro library

The core packages carry none ([decision 0035](0035-an-unexpected-capture-schema-stops-the-read.md)), and these two would give different answers for the same file.

## References

- [Decision 0035](0035-an-unexpected-capture-schema-stops-the-read.md): an unexpected schema stops the read.
- [Decision 0037](0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md): which schemas are expected.
