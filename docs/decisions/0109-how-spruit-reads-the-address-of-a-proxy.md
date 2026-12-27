# 0109. How Spruit reads the address of a proxy, and the list beside it

> *Decision 0101 says how Spruit chooses a proxy, also from variables such as `https_proxy` and `no_proxy`. This record adds how it reads odd spellings there. In a variable, an address needs no `http://` in front. Otherwise Spruit takes the plain form and nothing that programs read differently. An odd entry in the list has no effect, and an odd address of a proxy is refused.*

- **Status:** Accepted
- **Date:** 2026-12-27
- **Deciders:** Peter Shrosbree
- **Adds to:** [0101](0101-how-spruit-connects.md), points 8, 10 and 14
- **Supersedes in part:** 0101, point 8 (that an IP address counts "however it is written") and point 10 (that the address has the scheme `http`, for an address in a variable)
- **Issue:** none

Spruit has no code for a proxy yet, so "Spruit does" means the design.

## Context

**Both languages have to choose the same proxy from the same variables.** For some rare spellings, decision 0101 can be read in two ways, or says nothing. *For example,* some programs take `010.0.0.1` for `10.0.0.1`, others for `8.0.0.1`, and others for no address.

**One form is not rare:** `https_proxy=proxy.example.com:8080`, without `http://`. By 0101, Spruit would refuse it. [.NET's own HTTP client](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Net.Http/src/System/Net/Http/SocketsHttpHandler/HttpEnvironmentProxy.cs) and [curl](https://curl.se/docs/manpage.html#-x) take it for an HTTP proxy, and so does `reqwest`, the usual HTTP client in Rust.

## Decision

### An address without `http://`

1. **In a variable, Spruit reads a text without `://` as if `http://` stood in front.** All other checks stay. A user name, a path or another scheme is refused as before, and without a port, it is 80. `Proxy.At` still needs the whole address, since a program's author writes that one for Spruit alone.

### What counts as a name or an address

These rules hold for the list and for the proxy's own address. Spruit first looks whether a text is an address, and only then whether it is a name.

2. **An IPv4 address is four numbers from 0 to 255 with dots between them,** and no zero in front of another digit.
3. **An IPv6 address counts in every spelling of [the standard](https://www.rfc-editor.org/rfc/rfc4291#section-2.2),** also with an IPv4 address as its end. Two spellings are the same address if all their bits are the same. So `::ffff:192.0.2.7` and `192.0.2.7` are two different addresses.
4. **Any other text that has only numbers between its dots is neither an address nor a name,** such as `10.1`, `010.0.0.1`, `0x0a.0.0.1` and `1.2.3.4.5`. A number here has only the digits 0 to 9, or is hexadecimal with `0x` or `0X` in front. A dot at the end changes nothing.
5. **A name has one or more parts with dots between them.** A part has at least one sign. It has only ASCII letters, digits, `-` and `_`, and neither begins nor ends with `-`. So `squid_proxy` is a name. A name with other letters works only in its ASCII form (`xn--…`). One dot may stand at the end. Spruit doesn't check how long a name is.

### The list of hosts to reach directly

6. **An entry that is neither a name, an address nor `*` has no effect,** as 0101 says. One dot in front of a name is fine, as before, and changes nothing. Without effect are, for example:
   - an IPv6 address in brackets or with a zone, such as `[::1]` and `fe80::1%eth0`;
   - a range of addresses, such as `10.0.0.0/8`, and an entry with a port, such as `gateway:443`;
   - an entry with a tab before or behind it: only spaces are cut off.
7. **A name with a dot at its end is not the same as the one without.** `gateway.` covers the host `gateway.` and those below it, and not `gateway`. Without the dot, a machine may add an ending of its own and reach `gateway.corp`.

### The address of the proxy

8. **It is `http://`, a host, perhaps a port, and perhaps one `/` at the end,** as 0101 says. The scheme can have capital letters. An IPv6 address stands in brackets. Spruit checks the text as it was given, before anything is shortened or decoded, as decision [0059](0059-a-hubs-settings-are-plain-data.md), point 5, says for the settings. So spaces, a query and a fragment are refused, also empty ones.
9. **A port has only the digits 0 to 9, and is from 1 to 65535.** One that begins with a 0, or that is missing behind its `:`, is refused.
10. **An `@` with nothing before it is refused,** like every user name, and so is an IPv6 address with a zone.
11. **A dot at the end of the proxy's name is accepted,** and stays there when the name is looked up.

### A variable that holds only a space

12. **It is not empty, so it is picked.** For the list, that means that no host is listed, and `NO_PROXY` is not read. For the proxy, the address is refused if Spruit needs it.

## Consequences

- **In doubt, Spruit goes through the proxy.** An entry without effect never opens a direct connection that nobody asked for. But the request can fail at the proxy, and the proxy sees the name of an inside host.
- **If the address in the variable that Spruit picks is refused, the hub does not open,** as long as something would go through that proxy. The error names the variable. `Proxy.At` refuses an address when the program sets it, as before.
- **A word that is no address can pass for one.** With `https_proxy=off`, Spruit looks for a proxy with the name `off`. The hub opens, and the first request that needs the proxy normally fails. If there is a proxy with that name, it learns which hosts Spruit wants to reach.
- **A few entries that other programs understand have no effect in Spruit,** such as ranges in curl. The [API page](../design/api.md#how-spruit-connects) says so.

The cases in [`testdata/proxy/`](../../testdata/proxy/README.md) show these points and those of 0101, the same for both languages.

**Not settled here:** which spellings `ConnectTo` accepts, such as an IPv6 address with a zone.

## Alternatives considered

- **To refuse an address without `http://`, also in a variable.** One rule for all. But opening the hub would fail on a machine where other programs work.
- **To leave odd spellings to each language's library.** Less code. But the two libraries differ, and nobody would notice until a host is reached in the wrong way.
- **To refuse an odd entry in the list.** Whoever wrote it would hear of it. But several programs can get the same variable, and an entry for another one could then stop Spruit.
- **To take ranges of addresses, as curl does.** It would only matter for a host that is given as an address. It can be added later.
