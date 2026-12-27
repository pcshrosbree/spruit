# Proxy cases

> *Whether Spruit goes through a proxy, and through which one: by the setting, by the variables of the environment, and by the list of hosts to reach directly. The cases hold texts alone. A test needs no network and does not touch its own environment. All names and addresses are invented. No library reads the cases yet, since neither can use a proxy so far.*

They show [decision 0101](../../docs/decisions/0101-how-spruit-connects.md), points 7 to 10 and 14, and [decision 0109](../../docs/decisions/0109-how-spruit-reads-the-address-of-a-proxy.md). The results were worked out by hand from the two. [`check_proxy_cases.py`](../../spikes/capture-cases/check_proxy_cases.py) works them out again and compares, and `just spikes-cases-check` runs it.

`cases.json` is a list of cases:

| Key | Meaning |
| --- | --- |
| `name`, `description` | What the case is called, and what it shows |
| `wrong_library` | Mistakes that the case catches, in words |
| `proxy` | The setting: `from_environment`, `none`, or `{"at": …}` with an address as the program gave it |
| `variables` | The variables that are set, each with its value. One that is not here is not set. Without this key, none is |
| `host` | The host that Spruit wants to reach, already chosen by point 9 of decision 0101: the storage account's, that of `ConnectTo`, or the namespace's |
| `expected` | `directly`; `{"proxy": {"host": …, "port": …}}`; or `{"refused": …}` with what is at fault: `Proxy` for the setting, or the name of the variable |

- **A test gives the variables to the library through a function,** and does not set them. Windows does not tell `https_proxy` from `HTTPS_PROXY`, so some cases could not be set there.
- **The proxy's host is compared without its letter case.** An IPv6 address has no brackets in the result, and is compared as an address. A dot at the end of a name counts.
- **A refused address in the setting is refused when the program sets it.** The other values of such a case then play no part.
- **In .NET, `Proxy.At` takes a `Uri`.** Some of the refused texts cannot become one, so a program cannot hand them over, and a test leaves those cases out. For the others, the text that counts is the one that the program gave, and not what `Uri` made of it.

## What the cases do not cover

- **When an address is refused:** one in the setting when the program sets it, and one in a variable when the hub is opened. Each library tests that by itself.
- **What the error says,** and that it does not repeat the value (decision 0101, point 14). Each library tests that by itself.
- **What a result alone cannot show:** that a library reads the variables only with `from_environment`, and once; that it looks no name up for the list; and that it does not ask the operating system for its proxy. Each library tests that with a function that counts its calls.
- **Which host is chosen.** A case gives the host that point 9 of decision 0101 has chosen. That the list is compared with `ConnectTo`, and for storage with the account's host, each library tests by itself.
- **Which name is looked up for the proxy.** The result keeps a dot at its end. That the dot is still there when the name is looked up, each library tests by itself.
- **Which spellings of the host `ConnectTo` accepts.** Decision 0109 leaves that open.
- **The connection:** the tunnel, its failures, and that nothing goes directly instead.
- **A hub that needs several hosts,** and AMQP over TCP, which never goes through a proxy. A case has one host.
