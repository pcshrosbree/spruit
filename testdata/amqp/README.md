# Commands of AMQP

> *The commands that Spruit's Rust code writes for a receiver, as an AMQP library writes them for the same made-up values. A test of the Rust crate holds what Spruit writes against them. No shared cases: in .NET, a library writes the commands.*

`library-commands.json` has one entry for each command: its name here, and the bytes of the command in hexadecimal, without the frame around it.

- **The bytes of the two can differ, and the values can't.** AMQP has several forms for one value, such as a short and a long one for a small number. So the test compares the values and their types.
- **Left out or not:** a field at the end of a command can be left out, or be null. Both mean the same. Where Spruit writes a value that would hold anyway, the test names it.

[`library-commands`](../../spikes/renew-rust/src/library_commands.rs), a small program beside the Rust spike for token renewals, writes the file with `fe2o3-amqp`. Spruit's crate doesn't depend on that library, not even for its tests ([decision 0160](../../docs/decisions/0160-rust-speaks-amqp-itself.md)). From the root of the repository:

```sh
cargo run --manifest-path spikes/renew-rust/Cargo.toml --locked --bin library-commands
```

It prints the contents of the file. A test of the spike checks that the file is up to date, and `just spikes-renew-rust-test` runs it.
