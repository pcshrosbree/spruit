# Setting cases

> *Which addresses of a container and which names of a hub Spruit refuses. The cases hold texts alone, so a test needs no network and sends nothing. All names are invented. Only the tests of Rust run them yet, since .NET has no settings so far.*

They show [decision 0059](../../docs/decisions/0059-a-hubs-settings-are-plain-data.md), points 4 and 5. [`check_setting_cases.py`](../../spikes/capture-cases/check_setting_cases.py) checks them against the rules for the characters of a setting, and `just spikes-cases-check` runs it.

`addresses.json` has addresses of a container, and `hubs.json` has names of a hub. Each is a list of cases:

| Key | Meaning |
| --- | --- |
| `description` | What the case shows |
| `value` | The text as the program gives it |
| `refused` | Whether Spruit refuses it: `true` or `false` |

- **The text counts, and not what is made of it.** Much that reads addresses drops tabs and line breaks, resolves `..` or takes a backslash for a slash. Some of the refused texts would then look right. So a library checks the text first.
- **A refused setting is refused before anything is sent.**

## What the cases do not cover

- **That an error does not repeat the value.** No made-up secret stands here, since nothing in `testdata/` may look like one. So each library needs two tests of its own: one with a signature in its encoded form in the path of the address, and one with a connection string as a name.
- **What the error says.** It names the setting and what is wrong with it (point 5). Each library tests that by itself.
- **A port in the address, and capital letters in its scheme.** Decision 0059 names neither, so no result here depends on whether they are taken. Rust's trial read takes both, and tests that by itself. What the settings do is open until they are built.
- **The namespace.** By decision 0059, it is a full host name. Rust's trial read takes the name that stands in the files' names instead.
- **The consumer group and the name format.** For the format, see [the name cases](../names/README.md#formats).
