# Shared cases for envelopes

> *Two files of invented cases for [the format of an event that carries its number](../../spec/envelopes.md). In `read.json`, each case is an event with what a reader makes of it. In `write.json`, each is what a program gives, with the properties that the writer makes or the reason why it refuses.*

## `read.json`

| Member | Meaning |
| --- | --- |
| `name`, `rules`, `about` | A unique name, the rules that the case rests on, and what it shows |
| `contentType` | The message's content type. Left out if there is none |
| `properties` | The application properties in their order. Each has a `name` and one value: `text`, `bytes` in hexadecimal, `long`, `boolean`, `timestamp` in milliseconds since 1970, `null` with `true`, or `dropped` with `true`: the event says that it had a property with this name and couldn't keep its value |
| `result` | `ours`, `another-cloud-event`, `ordinary` or `failed` (ENV-3) |
| `reason` | Only with `failed`: the first reason that applies |
| `closing` | Only where a case is about it: whether the event closes its run |

## `write.json`

| Member | Meaning |
| --- | --- |
| `given` | What the program gives: fields, `contentType`, other attributes in `attributes`, and properties of its own in `properties` |
| `run`, `number`, `confirmed` | The place in the run at which the writer stands |
| `properties` | What the writer makes, as in `read.json`. Their order doesn't matter |
| `refused` | In place of `properties`: the reason, and what it is about (ENV-8): the name of the field, the attribute or the property, or `contentType` for the message's content type |

**Not in these files:** half of a surrogate pair, which JSON can't carry to every library. The .NET tests for reading have that case themselves. An attribute that the program gives twice isn't here either: an object in JSON is no place for it. The tests of both libraries have that case. A name that comes twice in one event reaches a case as `dropped`, by [EVENT-15](../../spec/event-model.md#what-cannot-be-kept). That a reader stops at a length that is too great can't be seen from a result, so each library tests its cost itself. What ENV-7 says of the body and of the closing event comes with the writer's cases.

A check value was calculated for each event by its rule, also where another field is wrong, but not where a case is about a wrong check value. If several reasons apply to one event, the first counts, and the case shows that order.
