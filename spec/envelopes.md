# Envelopes: the format of an event that carries its number

> *A sender can give each event an identifier and a number that a reader can check. This page says how they stand in the event, how a reader finds out whether an event has them and whether they are undamaged, and what a sender has to refuse. Each event in this form is a valid CloudEvent.*

> **Status:** specified. A reader of these fields is built, in .NET and in Rust. In .NET, a program that sends events by itself can have them made. In Rust, the crate makes them only inside so far, and no program can call that yet. Spruit sends no events yet. The rules rest on [decision 0125](../docs/decisions/0125-spruit-can-send-events-and-number-them.md), points 1 to 6 and 16, and on [decision 0150](../docs/decisions/0150-the-number-of-an-event-has-a-name-of-spruits-own.md). The shared cases are in [`testdata/envelopes/`](../testdata/envelopes/README.md). How a writer counts is on [the page on counting](counting.md). What a reader makes of the numbers is a page still to come.
>
> **Not shown yet:** that Capture keeps property names with a colon, and texts of every length, unchanged. A run on Azure has to show it.

## Terms

- **Field:** one of the values of ENV-1, kept in an application property of the event.
- **Our own fields:** the six whose names begin with `spruit`.
- **Run, number, batch:** as in decision 0125, points 7 and 9. A writer numbers the events of a run from 1.
- **Absent:** the event has no property with this name, or its value is null, which CloudEvents' JSON format takes for an attribute that isn't set. That is a decision of this format. It comes first: a null under one prefix beside a value under another is no name that comes twice.
- **Dropped:** the event says that it had a property with this name, and that the value couldn't be kept ([EVENT-14](event-model.md#what-cannot-be-kept)), for example since the name came twice. Such a field is there, and is no text. An event from another library may not say what it dropped. The field is then absent.

## The fields

- **ENV-1. Names and prefixes.** These are the fields:

  | Field | In an event with a number | Form |
  | --- | --- | --- |
  | `specversion` | Required | `1.0` |
  | `type` | Required | Not empty |
  | `source` | Required | Not empty. It names the sender |
  | `id` | Required | Not empty |
  | `partitionkey` | May be absent | Not empty |
  | `spruitnumber` | Required | 20 decimal digits: the event's number, from 1 to 9,223,372,036,854,775,807 |
  | `spruitrun` | Required | The run's name: 32 hexadecimal digits, in small letters |
  | `spruitconfirmed` | Required | 20 decimal digits: a number lower than `spruitnumber`, or 0 |
  | `spruitcheck` | Required | The check value (ENV-5) |
  | `spruitended` | May be there if `spruitnumber` is 1. With any other number, it is a `wrong-form` (ENV-3) | How earlier runs ended (ENV-4) |
  | `spruitclosing` | May be absent | `true` |

  - **Two forms are narrower than decision 0125 says:** the greatest number is that of a signed 64-bit integer, which every language has, and one more than it still fits an unsigned one, and hexadecimal digits have small letters alone, so that one value has one text. A run that has used the greatest number ends, and the next event begins a new one.
  - The property's name is a prefix and the field's name. There are three prefixes: `cloudEvents:`, `cloudEvents_` and `ce_`. Each means the same. Different fields of one event can have different prefixes.
  - **Names are compared letter by letter,** capital letters included. So `CE_id` is no field. The same holds for the property `content-type` in ENV-3.
  - A property whose name only looks like one of ours, such as `ce_spruitother`, is no field. It stays in the event and has no effect.

- **ENV-2. Values are text.** In the type system of CloudEvents, all our own fields are strings, also `spruitclosing`. A boolean or a number is no text.
  - What counts is the value that the event gives. Spruit's reader has converted some types to text before, by [EVENT-9](event-model.md#property-values), such as a UUID. Another library may give the same value as a UUID, and then it is no text. A sender that keeps to ENV-7 writes strings alone.
  - A reader takes a string, and also bytes that are valid UTF-8, since a value sent through Kafka's endpoint arrives as bytes. Both count as the same text. Nothing is taken away from it, and a byte order mark in front isn't either. A string with half of a surrogate pair is no text.
  - **Where ENV-1, ENV-4 or ENV-5 prescribes a form,** it is compared byte by byte: no spaces, no signs, no other digits than 0 to 9. The program's own texts, such as `id`, can hold spaces, and these count.
  - A number is 20 digits with leading zeros in `spruitnumber` and `spruitconfirmed`, and has no leading zero in `spruitended`. Zero itself is `0` there.

## What a reader makes of an event

- **ENV-3. Four results.** A reader takes these steps in this order, and the first result stands. It can look the fields up in any order, if the result is the same.
  1. **The structured mode.** If the message's content type begins with `application/cloudevents`, the event is **ordinary**, whatever fields it has. The same holds if a property named `content-type` does, as text by ENV-2. In the values of both, the capital and small letters of ASCII count as equal, and spaces and tabs in front are passed over. The property counts beside the content type, also if the two differ: a Kafka sender's header can arrive so.
  2. **Without our own fields.** If all six are absent, the event is **another CloudEvent** if each of `specversion`, `type`, `source` and `id` is there, is text and is not empty, `specversion` is `1.0`, and none of the first five fields of ENV-1 is there under two prefixes. Otherwise it is **ordinary**.
  3. **With one of our own fields or more,** the event is **ours** if none of the following applies. Otherwise it has **failed**, with the first reason that applies:

     | Reason | When |
     | --- | --- |
     | `two-prefixes` | A field of ENV-1 is there under more than one prefix, also with equal values |
     | `missing-field` | A required field is absent |
     | `not-text` | A field that is there is no text by ENV-2 |
     | `unknown-version` | `spruitcheck` doesn't begin with `1-` |
     | `wrong-check-value` | The check value isn't the one that ENV-5 gives. A `spruitcheck` in a wrong form, but for its version, is one of these |
     | `wrong-form` | Another field doesn't have its form in ENV-1 or ENV-4 |

     The check value comes before the forms, so that the reason tells more. `wrong-check-value` points to damage on the way, or to a sender that works the value out wrongly. `wrong-form` comes with a right check value. So it points to a sender that wrote the field so, or to a change of `specversion` or `type`, which the check value doesn't cover.

  - The event itself is the same in every case: body, properties and annotations reach the program as they came.
  - **A reader doesn't look at the body,** and takes an event without one. It doesn't look at CloudEvents' `sequence` and `sequencetype` either, also if one stands under two prefixes ([decision 0150](../docs/decisions/0150-the-number-of-an-event-has-a-name-of-spruits-own.md)).
  - **A reader doesn't judge more than this.** It doesn't check that `source` is a URI reference, or that a text has no control characters. It goes by `spruitclosing` and not by `type`, since the check value doesn't cover `type`.

- **ENV-4. How earlier runs ended.** `spruitended` is a list of parts with a semicolon between each two:
  - The first part is `all`, or `more` if more runs ended than are named. A reader takes `more` with any number of parts that the next item allows.
  - Then come 1 to 8 parts, one for each run, in the order in which they ended. Each has these entries, with a comma between each two: the run's name, the number up to which it was confirmed, the last number that it used, and then a range for each stretch of numbers whose fate isn't known.
  - **The last number** is 1 or higher. **The confirmed number** is 0 or higher, and not higher than the last one. No number here is above 9,223,372,036,854,775,807.
  - **A range** is its first and its last number with a hyphen between them, such as `42-42`. The first isn't above the last. A run has 16 ranges at most, since the batches that ended without an answer were all under way at once, and 16 is the most (decision 0125, point 9). They rise, and at least one number lies between two of them. None reaches above the last number.
  - If the confirmed number is the last one, there is no range. Otherwise there is at least one, and the first begins with the number after the confirmed one: if that number's fate were known, it would count as confirmed.
  - No run is named twice, and none is the event's own run.

  The longest such text has 5,708 bytes. *Example:* `all;b7e4419d02c85f6aa3317c0e9bd64f28,41,44,42-42,44-44` says that one run ended. Its events up to 41 were confirmed, and 43 too. Nobody knows about 42 and 44.

- **ENV-5. The check value** is `1-` and a CRC-32C in eight hexadecimal digits, in small letters. `1` is the version of this format.
  - **The CRC is taken over these bytes:** the line `1`, and then a line for each of these fields that is there, in this order: `source`, `id`, `spruitnumber`, `partitionkey`, `spruitrun`, `spruitconfirmed`, `spruitended`, `spruitclosing`. Each line has the field's name without its prefix, a colon, the number of bytes of its value in UTF-8 as a decimal number without leading zeros, a colon, and the value. Every line ends with a line feed (`0x0A`), the last one too.
  - **CRC-32C** is the one with the Castagnoli polynomial, as in [RFC 3720](https://www.rfc-editor.org/rfc/rfc3720#section-12.1). The CRC-32C of the nine bytes `123456789` is `e3069283`.
  - It covers no other attribute, no property of the program's own and not the body. Others may add attributes on the way.
  - It guards against damage. It doesn't show who sent an event, and anybody can make a right one. So a sender who means harm can make a reader miss a loss or report a false one. It can't make a reader that keeps to decision 0136 leave out an honest event that the program hasn't had ([the record](../docs/decisions/0136-only-the-same-event-is-left-out-as-a-repeat.md)). Whoever can change an event on its way can also hide it from the check, for example by taking our own fields away. The event then passes as one without a number, and that number is missing from the run.

- **ENV-6. What an event may cost.** These fields can come from anybody, so a reader bounds its work and its memory:
  - It looks up at most a fixed number of names, however many properties the event has.
  - It passes over a value at most a fixed number of times, whatever stands in it: to see whether it is text, to count its bytes, for the CRC, and for its form. It makes no copy of a whole value for that, and takes a long one piece by piece.
  - A value of `spruitnumber`, `spruitrun`, `spruitconfirmed`, `spruitcheck` or `spruitclosing` has only one possible length, counted in bytes. With any other length, a reader doesn't take the value apart. The CRC is still taken over it, if ENV-5 covers the field, and `spruitcheck` is still looked at for `1-`. If `spruitcheck` itself has a wrong length, a reader can leave the CRC out, since none can be equal to it. The reasons keep the order of ENV-3.
  - `spruitended` with more than 5,708 bytes is a `wrong-form` too. That limit changes no result, since no longer text has the form of ENV-4.
  - The other fields have no limit of their own. The message's size bounds them.
  - A range stays a pair of numbers. A reader never makes a list of the numbers in it, since one range can name nine quintillion.
  - Reading the fields never ends with an error, whatever they hold. Whether the read goes on after a finding is for the program to say. No error or log entry holds a field's value.

## What a sender writes

- **ENV-7. The writer's form.**
  - Each field is an application property of the type string, with the prefix `cloudEvents:`. A field that is absent is left out, and not written as null.
  - If the program gives no `id`, it is the run's name, a hyphen, and `spruitnumber` as it stands. If the program gives its own, it has to see to it that no two different events have the same `source` and `id`, as CloudEvents asks.
  - The body and the program's own properties are the program's, unchanged. If there is no body, the event gets one of zero bytes.
  - Other CloudEvents attributes that the program gives stand beside these with the same prefix. Such a name isn't empty and has only the letters a to z and the digits 0 to 9. It is no name of ENV-1, and doesn't begin with `spruit`, since a later version may need such names. It is given once: a reader keeps neither value of a property that comes twice ([EVENT-15](event-model.md#what-cannot-be-kept)). `sequence` and `sequencetype` are allowed, and the writer doesn't check them against CloudEvents' extension: that is for the program. It isn't `data`, where CloudEvents' JSON form may put the body ([decision 0149](../docs/decisions/0149-a-writer-keeps-two-rules-of-cloudevents-draft.md)). It isn't `datacontenttype` either: that attribute is the message's content type and no property, so the program gives it there, and in one way alone.
  - The program never gives a field of ours. The writer sets `spruitended` and `spruitclosing` by decision 0125, points 12 and 13, and [decision 0140](../docs/decisions/0140-envelopes-counts-the-events-that-it-writes.md), point 4.
  - **A closing event** has the type `spruit.run.closed`, the content type `application/json`, the body `{}` and `spruitclosing`.

- **ENV-8. What a writer refuses,** before the event gets a number. A *text* here is the value of a field or of another attribute, or the content type. The refusal names the first reason that applies, in this order. It also names the field, the attribute, the content type or the property that it is about. If there are several with that reason, it is the first in the order of ENV-1, then another attribute, then the content type, then a property of the program's own. Attributes and properties are ordered by the bytes of their names in UTF-8. A name with half of a surrogate pair has none, and comes before all others; if there are several, any of them is named. An attribute that has the name of a field counts here as another attribute. The program's own properties are looked at for the last two reasons alone:

  | Reason | When |
  | --- | --- |
  | `empty` | `type`, `source`, `id` or `partitionkey` is given and empty, or `type` or `source` isn't given |
  | `forbidden-character` | A text has a control character (U+0000 to U+001F, U+007F to U+009F), a code point that Unicode calls a noncharacter, or half of a surrogate pair |
  | `above-the-basic-plane` | A text has a character above U+FFFF, since one such character [stopped Capture](../docs/design/known-limitations.md#the-capture-stall) for its partition |
  | `reads-as-an-error` | A text ends in a space and `cannot be converted to an Avro type`, or is exactly `0001-01-01T00:00:00.0000000` or `9999-12-31T23:59:59.9999999`. A reader [drops or changes such a value](event-model.md#property-values), so an event would fail its check if the text is a field's. Otherwise the attribute or the content type would be lost or changed |
  | `wrong-format` | A value breaks the writer's rules: `source` is a URI reference by [RFC 3986, section 4.1](https://www.rfc-editor.org/rfc/rfc3986#section-4.1), which allows ASCII characters alone; `dataschema` is an absolute URI by [RFC 3986, section 4.3](https://www.rfc-editor.org/rfc/rfc3986#section-4.3), so it has a scheme and no fragment; `time` is a time by [RFC 3339, section 5.6](https://www.rfc-editor.org/rfc/rfc3339#section-5.6), with a capital `T` between the date and the time, a capital `Z` if it ends in that letter ([decision 0149](../docs/decisions/0149-a-writer-keeps-two-rules-of-cloudevents-draft.md)), and never with the second 60 ([decision 0143](../docs/decisions/0143-two-rules-for-a-writer-the-second-60-and-spaces-in-a-content-type.md)); `subject` isn't empty; the content type has the form of a media type by [RFC 2045, section 5.1](https://www.rfc-editor.org/rfc/rfc2045#section-5.1), registered or not and without comments, and outside a quoted value it has spaces only in a row that touches a semicolon, so an empty content type is refused here |
  | `other-mode` | The content type, or a property `content-type`, begins with `application/cloudevents`, compared as in ENV-3 |
  | `name-not-allowed` | An attribute's name breaks ENV-7. Or the name of a property of the program's own begins with one of the three prefixes |

  - **Why a property of the program's own can't have such a prefix:** a reader that knows the prefix takes it for an attribute of CloudEvents, and nobody has checked its value. A program that reads an event of this form, and sends it on with all its properties, would also give the new event some fields twice, and it would fail its check. The program gives an attribute as an attribute, and leaves the fields of ENV-1 out.
  - The refusal never holds a value. A key can name a person, and a `source` can hold a secret.

## An example

The first event of a new run, after one run that ended without an answer:

| Property | Value |
| --- | --- |
| `cloudEvents:specversion` | `1.0` |
| `cloudEvents:type` | `com.example.reading` |
| `cloudEvents:source` | `/plant-7/line-2` |
| `cloudEvents:id` | `0f8c1b6e5d2a47939e10c4b7a6f3d852-00000000000000000001` |
| `cloudEvents:partitionkey` | `pump-é` |
| `cloudEvents:spruitnumber` | `00000000000000000001` |
| `cloudEvents:spruitrun` | `0f8c1b6e5d2a47939e10c4b7a6f3d852` |
| `cloudEvents:spruitconfirmed` | `00000000000000000000` |
| `cloudEvents:spruitended` | `all;b7e4419d02c85f6aa3317c0e9bd64f28,41,44,42-42,44-44` |
| `cloudEvents:spruitcheck` | `1-ad17421c` |

The CRC is taken over these 304 bytes, shown as text:

```text
1
source:15:/plant-7/line-2
id:53:0f8c1b6e5d2a47939e10c4b7a6f3d852-00000000000000000001
spruitnumber:20:00000000000000000001
partitionkey:7:pump-é
spruitrun:32:0f8c1b6e5d2a47939e10c4b7a6f3d852
spruitconfirmed:20:00000000000000000000
spruitended:54:all;b7e4419d02c85f6aa3317c0e9bd64f28,41,44,42-42,44-44
```

`partitionkey` has 6 characters and 7 bytes, and the length counts the bytes.

## Open points

- **The program's own properties** can hold what stops Capture as well. What the writer does about them belongs to the writer's page.
