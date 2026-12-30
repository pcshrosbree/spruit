//! Writes the commands of AMQP that Spruit's Rust receiver sends, as `fe2o3-amqp`'s types write them, with made-up values. Spruit's own
//! tests hold what they write against these bytes. So the library is needed here alone, and Spruit's crate doesn't depend on it.
//!
//! `cargo run --bin library-commands` prints the contents of `testdata/amqp/library-commands.json`. The test below says whether that file
//! is up to date.

use fe2o3_amqp::types::definitions::{Handle, ReceiverSettleMode, Role, SenderSettleMode};
use fe2o3_amqp::types::messaging::{Accepted, DeliveryState, Source, Target};
use fe2o3_amqp::types::performatives::{
    Attach, Begin, ChannelMax, Close, Detach, Disposition, End, Flow, MaxFrameSize, Open, Transfer,
};
use fe2o3_amqp::types::primitives::{Binary, Symbol, Value as AmqpValue};
use fe2o3_amqp::types::sasl::SaslInit;
use serde_amqp::described::Described;
use serde_amqp::descriptor::Descriptor;
use serde_json::{Map, Value, json};

const FILTER_NAME: &str = "apache.org:selector-filter:string";
const FILTER_CODE: u64 = 0x0000_468C_0000_0004;

fn hex(bytes: Result<Vec<u8>, serde_amqp::Error>) -> Value {
    let bytes = bytes.expect("the library can write its own types");
    bytes
        .iter()
        .map(|byte| format!("{byte:02x}"))
        .collect::<String>()
        .into()
}

fn attach(role: Role) -> Attach {
    Attach {
        name: "link".into(),
        handle: Handle(1),
        role,
        snd_settle_mode: SenderSettleMode::Unsettled,
        rcv_settle_mode: ReceiverSettleMode::First,
        source: None,
        target: None,
        unsettled: None,
        incomplete_unsettled: false,
        initial_delivery_count: None,
        max_message_size: None,
        offered_capabilities: None,
        desired_capabilities: None,
        properties: None,
    }
}

/// The receiver of a partition, from the number 7 on.
fn receiver() -> Attach {
    let filter = Described {
        descriptor: Descriptor::Code(FILTER_CODE),
        value: AmqpValue::from("amqp.annotation.x-opt-sequence-number >= '7'"),
    };
    let source = Source::builder()
        .address("hub/ConsumerGroups/group/Partitions/0")
        .add_to_filter(FILTER_NAME, filter)
        .build();
    Attach {
        source: Some(Box::new(source)),
        target: Some(Box::new(Target::builder().build().into())),
        max_message_size: Some(2 << 20),
        ..attach(Role::Receiver)
    }
}

/// The link that hands a token over.
fn sender() -> Attach {
    Attach {
        snd_settle_mode: SenderSettleMode::Settled,
        source: Some(Box::new(Source::builder().address("reply").build())),
        target: Some(Box::new(Target::builder().address("$cbs").build().into())),
        initial_delivery_count: Some(0),
        ..attach(Role::Sender)
    }
}

fn open() -> Open {
    Open {
        container_id: "container".into(),
        hostname: Some("host.example".into()),
        max_frame_size: MaxFrameSize(65_536),
        channel_max: ChannelMax(1),
        idle_time_out: Some(60_000),
        outgoing_locales: None,
        incoming_locales: None,
        offered_capabilities: None,
        desired_capabilities: None,
        properties: None,
    }
}

fn begin() -> Begin {
    Begin {
        remote_channel: None,
        next_outgoing_id: 1,
        incoming_window: 2_048,
        outgoing_window: 3,
        handle_max: Handle(1),
        offered_capabilities: None,
        desired_capabilities: None,
        properties: None,
    }
}

fn flow() -> Flow {
    Flow {
        next_incoming_id: Some(4),
        incoming_window: 2_048,
        next_outgoing_id: 1,
        outgoing_window: 3,
        handle: Some(Handle(1)),
        delivery_count: Some(5),
        link_credit: Some(6),
        available: None,
        drain: false,
        echo: false,
        properties: None,
    }
}

fn transfer() -> Transfer {
    Transfer {
        handle: Handle(1),
        delivery_id: Some(2),
        delivery_tag: Some(Binary::from(vec![0, 0, 0, 2])),
        message_format: Some(0),
        settled: Some(true),
        more: false,
        rcv_settle_mode: None,
        state: None,
        resume: false,
        aborted: false,
        batchable: false,
    }
}

fn accept() -> Disposition {
    Disposition {
        role: Role::Receiver,
        first: 3,
        last: Some(9),
        settled: true,
        state: Some(DeliveryState::Accepted(Accepted {})),
        batchable: false,
    }
}

fn commands() -> Value {
    let login = SaslInit {
        mechanism: Symbol::from("MSSBCBS"),
        initial_response: None,
        hostname: None,
    };
    let detach = Detach {
        handle: Handle(1),
        closed: true,
        error: None,
    };
    let mut commands = Map::new();
    for (name, bytes) in [
        ("sasl-init", serde_amqp::to_vec(&login)),
        ("open", serde_amqp::to_vec(&open())),
        ("begin", serde_amqp::to_vec(&begin())),
        ("attach-receiver", serde_amqp::to_vec(&receiver())),
        ("attach-sender", serde_amqp::to_vec(&sender())),
        ("flow", serde_amqp::to_vec(&flow())),
        ("transfer", serde_amqp::to_vec(&transfer())),
        ("accept", serde_amqp::to_vec(&accept())),
        ("detach", serde_amqp::to_vec(&detach)),
        ("end", serde_amqp::to_vec(&End { error: None })),
        ("close", serde_amqp::to_vec(&Close { error: None })),
    ] {
        commands.insert(name.to_owned(), hex(bytes));
    }
    json!(commands)
}

fn main() {
    println!("{:#}", commands());
}

#[cfg(test)]
mod tests {
    #[test]
    fn the_file_is_what_the_library_writes() {
        let path = concat!(
            env!("CARGO_MANIFEST_DIR"),
            "/../../testdata/amqp/library-commands.json"
        );
        let file = std::fs::read_to_string(path).unwrap();
        assert_eq!(file.trim_end(), format!("{:#}", super::commands()));
    }
}
