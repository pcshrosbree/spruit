# 0101. How Spruit connects: WebSockets, a proxy, and another address

> *Three settings say how Spruit reaches a hub, and most programs need none of them. `UseWebSockets` moves AMQP to port 443. `Proxy` says whether Spruit goes through an HTTP proxy, also for storage. `ConnectTo` names another host to connect to, such as a gateway. Whichever is set, Spruit checks the certificate against the namespace's own name, and for storage against the container's host. Nothing turns that off.*

- **Status:** Superseded in part by [0109](0109-how-spruit-reads-the-address-of-a-proxy.md), [0138](0138-when-a-shared-connection-to-a-hub-closes.md) and [0160](0160-rust-speaks-amqp-itself.md)
- **Date:** 2026-12-26
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0059](0059-a-hubs-settings-are-plain-data.md), point 8, and with it the one connection per namespace of [0010](0010-amqp-transport.md) and [0018](0018-dotnet-amqp-transport-microsoft-azure-amqp.md), for hubs that connect in different ways
- **Adds to:** [0092](0092-names-for-opening-a-hub-and-reading-it.md), and to [0093](0093-more-exact-rules-for-waiting-and-trying-again.md) and [0094](0094-names-for-retries-and-the-waits-that-spruit-brings-along.md) for failures at a proxy
- **Issue:** [#13](https://github.com/pcshrosbree/spruit/issues/13) and [#34](https://github.com/pcshrosbree/spruit/issues/34), each in part

## Context

By default, a live read speaks AMQP over TCP, on port 5671. Many company networks let out only port 443, and some only through a proxy. Others reach Azure through a gateway of their own.

**What Microsoft documents:**

- AMQP can also run over WebSockets, on port 443. It is then ["otherwise functionally identical"](https://learn.microsoft.com/azure/event-hubs/event-hubs-faq#what-ports-do-i-need-to-open-on-the-firewall), with a slower start and slightly more overhead.
- With a [private endpoint](https://learn.microsoft.com/azure/event-hubs/private-link-service), the namespace keeps its name, and DNS gives it a private address. So it needs no other address in the settings. But whoever looks the name up, Spruit or a proxy, has to be given the private address.
- Microsoft's own client can connect [to another address](https://learn.microsoft.com/dotnet/api/azure.messaging.eventhubs.eventhubconnectionoptions.customendpointaddress). By [its source](https://github.com/Azure/azure-sdk-for-net/blob/Azure.Messaging.EventHubs_5.12.2/sdk/eventhub/Azure.Messaging.EventHubs/src/Amqp/AmqpConnectionScope.cs), it then expects a certificate for that address and not for the namespace. So whoever runs that address can read the token.

**Why that matters:** a token of Microsoft Entra ID is made out for Event Hubs and not for one namespace. Until it expires, whoever has it may be able to open other hubs too.

Nothing of this is built, and nobody in this project has tried any of it.

## Decision

### The settings

1. **There are three settings, all optional and all plain data:**

   | What it says | .NET | Rust | Default |
   | --- | --- | --- | --- |
   | AMQP runs over WebSockets, on port 443 | `UseWebSockets` | `use_web_sockets` | Off: TCP on port 5671 |
   | Whether to go through a proxy | `Proxy`: `Proxy.FromEnvironment`, `Proxy.None` or `Proxy.At(address)` | `proxy`: `Proxy::FromEnvironment`, `Proxy::None` or `Proxy::at(address)?` | `FromEnvironment` |
   | Another host to connect to, in the place of the namespace's | `ConnectTo` | `connect_to` | The namespace's own |

   ```csharp
   var settings = new EventHubSettings("example.servicebus.windows.net", "orders", files)
   {
       UseWebSockets = true,
       Proxy = Proxy.At(new Uri("http://proxy.example.com:8080")),
       ConnectTo = "hub-gateway.example.com",
   };
   ```

   ```rust
   let settings = EventHubSettings::new("example.servicebus.windows.net", "orders", files)?
       .use_web_sockets(true)
       .proxy(Proxy::at("http://proxy.example.com:8080")?)
       .connect_to("hub-gateway.example.com")?;
   ```

2. **Each comes with the first code that uses it.** For `Proxy`, that is the read of files from storage. The other two come with the live reader, or `ConnectTo` with the [question over HTTPS](0077-how-the-reader-asks-the-hub.md) if that is built first.
3. **`UseWebSockets` and `ConnectTo` hold for every AMQP connection,** also one that is opened only to ask how far a partition goes. `ConnectTo` holds for that question over HTTPS too.

### WebSockets

4. **Spruit never changes from TCP to WebSockets by itself.** If a connection over TCP cannot be made, the error names `UseWebSockets`.
5. **In Rust, WebSockets come from the crate `fe2o3-amqp-ws`,** by the author of our AMQP library. It is added with the code that uses it, after a check of its licence and of what it brings along ([decision 0003](0003-licensing.md)). In .NET, `Microsoft.Azure.Amqp` has them built in.

### The proxy

6. **`Proxy` holds for everything that Spruit sends for this hub but AMQP over TCP:** requests to storage, questions over HTTPS, and AMQP over WebSockets. AMQP over TCP always connects directly, whatever `Proxy` says. The documentation says so at both settings.
7. **`Proxy.None` connects directly, and `Proxy.At` uses this proxy for every host.** Neither reads the environment.
8. **`Proxy.FromEnvironment` follows the environment variables by one rule, the same in both languages.** Spruit reads them itself, once, when the hub is opened:
   - **The proxy** is the first of `https_proxy`, `HTTPS_PROXY`, `all_proxy` and `ALL_PROXY` that is not empty. If there is none, Spruit connects directly. It does not read the proxy settings of the operating system.
   - **The first of `no_proxy` and `NO_PROXY` that is not empty** lists hosts to connect to directly, separated by commas. Spaces around an entry and the case of its letters don't matter. A name stands for that host and every host below it, with a dot in front or without. An IP address stands for itself, however it is written, and `*` for every host. Any other entry has no effect.
9. **The host comes first, then the proxy.** The host is the storage account's, or that of `ConnectTo`, or else the namespace's. Spruit compares that host with the list as the settings give it, before any look-up of its address. If the proxy applies, Spruit asks it for a tunnel to that host. If the tunnel fails, Spruit never sends that request directly instead.
10. **The proxy's address has the scheme `http`, a host, and perhaps a port and a final `/`.** Without a port, it is 80. A user name or password is refused: a proxy that asks for one is not supported yet.

### Another address

11. **`ConnectTo` is a host name or an IP address, without a port.** The usual ports stay, 5671 and 443. Storage has no such setting, since the address of its container is one already.
12. **It changes only where the connection goes.** Spruit uses the namespace's name for all else: for TLS and the check of the certificate, in the HTTPS and WebSocket requests, and in AMQP. It sends a token only after that check. A gateway that passes the bytes on sees neither the token nor the events. One that has only a certificate for its own name is refused.
13. **No setting turns the check of a certificate off, or makes it accept another name.** Spruit trusts the certificates that the machine trusts, in both languages and for every connection, and sets this in its libraries, because their defaults differ. It never follows a redirect.

### What is refused, and what an error says

14. **The rules of 0059, points 4 and 5, hold for both addresses.** `Proxy.At` and `ConnectTo` are checked when the program sets them. The variable that point 8 picks is checked when the hub is opened, and only if Spruit would send something of this hub through that proxy. It would not if `no_proxy` covers every host that the hub needs, or if everything goes over TCP. The error names the setting or the variable, for a variable it says that `Proxy` can be set, and nothing of Spruit's repeats the value.
15. **If a connection fails, the error says at which step,** as far as the library below tells it: name, connection, proxy, TLS or WebSocket, and the HTTP status. Spruit never reads that out of a library's text. Text from a proxy, a gateway or a library stays out of errors, their causes, logs and traces, as decision [0072](0072-the-storage-library.md) (point 11) has it for storage.

### Sharing a connection

16. **In the place of 0059, point 8:** hubs of one namespace share an AMQP connection if they were given the same object as their first credential, and if that connection would be made in the same way: over TCP or WebSockets, to the same host, and through the same proxy or none. What counts is what each hub found when it was opened. The rest of that point stays: each hub has its own credentials, a second credential plays no part, and Spruit never shares a connection between different first credential objects.

### Inside

17. **A small internal part opens the connection,** below the transport interface of decisions 0010 and 0018. It gives a two-way stream of bytes with TLS done. Its caller says by when, and every step counts towards that, also if the other side stays silent. It can stop at any step, and close at once. It tells an ordinary end from a failure. All that it holds has a limit ([invariant 13](../design/invariants.md)), the answers of a proxy and a WebSocket server included.
18. **It knows nothing of** tokens, partitions, AMQP frames, credit, or when to try again.
19. **Each language uses its AMQP library's own type for it:** a transport in .NET, and a stream of bytes in Rust. It is not public.

## Consequences

- **A program behind a strict firewall sets one thing,** and has to know that it exists. The error of point 4 is there for that.
- **Setting only `Proxy` can fail at the first token.** The program's credential fetches its tokens itself, and Spruit cannot tell it to use a proxy. The documentation says so.
- **If the variable that Spruit picks holds a password, and Spruit would need that proxy, the hub does not open** until the program sets `Proxy` itself. A program that needs no proxy is not disturbed by such a variable. A company whose proxy asks for a password cannot use Spruit through it yet.
- **On Windows and macOS, a proxy that is set only in the system is not used.** Azure's .NET libraries can use it. A program then sets `Proxy.At`.
- **A proxy or gateway that can show a certificate for the namespace, and that the machine trusts, can read the tokens and the events.** Proxies that inspect TLS work that way.
- **A question to the hub can leave the proxy.** If HTTPS fails there, the other way of [0077](0077-how-the-reader-asks-the-hub.md) (point 4) is tried, and that is AMQP over TCP if `UseWebSockets` is off.
- **Spruit has more code to write.** In Rust, it asks a proxy for the tunnel to a hub itself. In .NET, the library's own way to open a WebSocket takes one address, so Spruit opens it, asks for the protocol `amqp`, and hands it over.

**What is not promised:**

- **That AMQP over WebSockets behaves as over TCP.** Microsoft says so. Our own runs for decision 0018 were over TCP. Its four checks still hold, and before a release offers WebSockets, credit, takeover and token renewal are checked over them too.
- **That Spruit works through every proxy or gateway.**
- **Live reads in a web page.** They wait. A page has only the browser's own WebSocket, and all that waits in memory needs a limit there before invariant 13 can hold. A page cannot set a proxy or another address either.

**Failures and further tries:**

- **For storage, a refused certificate is a failure to connect,** as before ([0093](0093-more-exact-rules-for-waiting-and-trying-again.md), point 4), so `NoConnection` allows another try. A tunnel that fails counts as `NoConnection` too, and a proxy that stays silent for 30 seconds as `NoAnswer`. But if the proxy answers 403 or 407, and the HTTP client says so, the request fails at once: another try would most likely get the same answer. To find the proxy's name does not count as having found the storage account's (0093, point 4).
- **For a question to the hub,** all of these are "no connection" in 0077, point 4, so the other way is tried.
- **For live reads, it is not settled yet,** and belongs to the record on their retries.

**Not settled here:** a proxy that asks for a password, and the names, which can change until the first release.

## Alternatives considered

**How a program gets WebSockets:**

- **Spruit tries TCP, and then WebSockets.** Nobody would have to set anything. But a blocked port often shows only as a wait that runs out, so every start would be slower there. A passing fault could also move a program to the other way unnoticed.
- **Always WebSockets.** One way to build and test, but everybody would pay for the overhead.

**The proxy:**

- **Environment variables alone.** They hold for a whole process, so two hubs could not differ.
- **The program's own HTTP client.** The most freedom, but decision 0059 keeps clients out of the settings.
- **Leaving the variables to each language's HTTP client.** Less code. But with `example.com` in `NO_PROXY`, .NET [still uses the proxy](https://learn.microsoft.com/dotnet/api/system.net.http.httpclient.defaultproxy) for `www.example.com`, and `reqwest`, the client in Rust, does not.

**WebSockets in Rust:**

- **A layer of our own on `tokio-tungstenite`.** A new dependency as well, and more code.
- **None at first.** A Rust program behind a strict firewall could not read live.

**The internal part:**

- **One shape of our own in both languages.** It would not depend on the libraries, but .NET would need an adapter in the path of every event.
- **No such part.** The least code now, but a test and a browser would each need a branch of their own.

**Another address:**

- **Expecting a certificate for the other address,** as Microsoft's client does. A gateway with only its own certificate would work. But a wrong or hostile address would get the token, and the namespace would no longer decide who receives it, as 0059 says. It can follow as a setting of its own, whose name says what it gives away.
- **Nothing for now.** DNS or a private endpoint would have to do.

**Names:**

| Instead of | Considered | Why not |
| --- | --- | --- |
| `UseWebSockets` | `Transport`, with `Tcp` and `WebSockets` | One more type for a choice of two |
| | `TransportType`, with `AmqpWebSockets`, as in Azure's client | The same |
| `Proxy.None`, `Proxy.At` | `Proxy.Direct`, `Proxy.Address` | `None` follows `Files.None`. `Address` reads like a property |
| `ConnectTo` | `CustomEndpointAddress`, as in Azure's client | The same name for something that treats the token differently |
| | `GatewayHost` | It need not be a gateway |
