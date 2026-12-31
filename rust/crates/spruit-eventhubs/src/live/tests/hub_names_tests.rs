//! Which names go to a hub, and what is made of them. What each kind of name may be is tested with the settings.

use std::collections::BTreeSet;

use crate::live::hub_names::HubNames;
use crate::setting::SettingFault;

const NAMESPACE: &str = "contoso.servicebus.example";
const GATEWAY: &str = "gateway.example";

/// The namespace, another host, the hub, the consumer group and the partition.
type Settings<'a> = (&'a str, Option<&'a str>, &'a str, &'a str, &'a str);

const RIGHT: Settings<'static> = (NAMESPACE, Some(GATEWAY), "readings", "$Default", "3");

fn names((namespace, connect_to, hub, group, partition): Settings<'_>) -> HubNames {
    HubNames::of(namespace, connect_to, hub, group, partition).unwrap()
}

fn fault((namespace, connect_to, hub, group, partition): Settings<'_>) -> Option<SettingFault> {
    HubNames::of(namespace, connect_to, hub, group, partition).err()
}

/// A slash is right in none of them: it would add a part to an address.
#[test]
fn each_name_is_checked() {
    assert_eq!(fault(RIGHT), None);
    let host = Some(SettingFault::Host);
    let name = Some(SettingFault::Name);
    for (case, settings, expected) in [
        (
            "the namespace",
            ("a/b", RIGHT.1, RIGHT.2, RIGHT.3, RIGHT.4),
            host,
        ),
        (
            "the other host",
            (RIGHT.0, Some("a/b"), RIGHT.2, RIGHT.3, RIGHT.4),
            host,
        ),
        ("the hub", (RIGHT.0, RIGHT.1, "a/b", RIGHT.3, RIGHT.4), name),
        (
            "the group",
            (RIGHT.0, RIGHT.1, RIGHT.2, "a/b", RIGHT.4),
            name,
        ),
        (
            "the partition",
            (RIGHT.0, RIGHT.1, RIGHT.2, RIGHT.3, "a/b"),
            name,
        ),
    ] {
        assert_eq!(fault(settings), expected, "{case}");
    }
}

/// Somebody can put one where the namespace belongs.
#[test]
fn a_connection_string_is_no_namespace() {
    let text = "Endpoint=sb://contoso.example/;SharedAccessKeyName=reader;SharedAccessKey=made-up";
    let settings = (text, None, RIGHT.2, RIGHT.3, RIGHT.4);
    assert_eq!(fault(settings), Some(SettingFault::Host));
}

/// Only this one group has a dollar sign.
#[test]
fn a_dollar_sign_is_for_the_default_group_alone() {
    for group in ["$default", "$Defaults", "$other", "$"] {
        let settings = (RIGHT.0, RIGHT.1, RIGHT.2, group, RIGHT.4);
        assert_eq!(fault(settings), Some(SettingFault::Name), "{group}");
    }
    let of_a_hub = (RIGHT.0, RIGHT.1, "$Default", RIGHT.3, RIGHT.4);
    assert_eq!(fault(of_a_hub), Some(SettingFault::Name));
}

/// The hub hears the namespace's own name, wherever the connection goes.
#[test]
fn the_other_host_stands_in_no_name() {
    let names = names(RIGHT);
    let connection = names.of_a_connection();
    assert_eq!(connection.host, NAMESPACE);
    assert_eq!(
        connection.audience,
        "amqp://contoso.servicebus.example/readings"
    );
    assert_eq!(
        names.address(),
        "readings/ConsumerGroups/$Default/Partitions/3"
    );
    assert!(!connection.container.contains(GATEWAY));
}

#[test]
fn the_name_of_a_connection_is_new_each_time() {
    let names = names(RIGHT);
    let containers: BTreeSet<_> = (0..100)
        .map(|_| names.of_a_connection().container)
        .collect();
    assert_eq!(containers.len(), 100);
    let is_a_number =
        |name: &String| name.len() == 32 && name.chars().all(|c| c.is_ascii_hexdigit());
    assert!(containers.iter().all(is_a_number));
}

#[test]
fn debug_shows_no_name() {
    let shown = format!("{:?}", names(RIGHT));
    assert_eq!(shown, "HubNames { .. }");
}
