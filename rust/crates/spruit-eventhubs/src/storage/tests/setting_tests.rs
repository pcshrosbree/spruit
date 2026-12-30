//! What the settings of a read may be: the shared cases in `testdata/settings/`, and what they leave out.
//!
//! No test here sends anything, also if a check is missing. The addresses of the cases go no further than to a container, which sends
//! nothing by itself. Where a whole read is tried, its address is one of this computer.

use std::path::Path;
use std::sync::Arc;

use serde_json::Value;

use super::server::SECRET;
use super::token_keeper_tests::{Scripted, keeper_with_the_secret};
use crate::canonical_form::json_of;
use crate::storage::container::{Container, NoContainer};
use crate::storage::first_read::{FirstReadError, FirstReadSource, first_read};
use crate::storage::setting::{SettingFault, check_address, check_hub, check_namespace};

/// So that cases cannot get lost. There can be more, and each is read.
const ADDRESSES_AT_LEAST: usize = 25;
const HUBS_AT_LEAST: usize = 8;

/// Nothing listens at this port.
const RIGHT: FirstReadSource<'static> = FirstReadSource {
    container: "https://127.0.0.1:9/files",
    namespace: "contoso",
    hub: "readings",
    partition: "3",
};

fn cases_in(file: &str) -> Vec<Value> {
    let path = Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../../testdata/settings")
        .join(file);
    json_of(&path).as_array().unwrap().clone()
}

/// The setting, whether it is refused, and what the case shows.
fn parts_of(case: &Value) -> (&str, bool, &str) {
    let text = |key: &str| case[key].as_str().unwrap();
    (
        text("value"),
        case["refused"].as_bool().unwrap(),
        text("description"),
    )
}

/// Why there is no container at this address.
fn fault_at(address: &str) -> Option<NoContainer> {
    Container::at(address, keeper_with_the_secret(Arc::default())).err()
}

#[test]
fn an_address_of_a_case_is_refused_or_not() {
    let cases = cases_in("addresses.json");
    assert!(cases.len() >= ADDRESSES_AT_LEAST);
    for case in &cases {
        let (address, is_refused, about) = parts_of(case);
        // The check of the text finds it, before anything makes an address of it.
        let fault = check_address(address).err();
        assert_eq!(fault.is_some(), is_refused, "{about}");
        assert_eq!(
            fault_at(address),
            fault.map(NoContainer::Address),
            "{about}"
        );
    }
}

#[test]
fn a_hub_of_a_case_is_refused_or_not() {
    let cases = cases_in("hubs.json");
    assert!(cases.len() >= HUBS_AT_LEAST);
    for case in &cases {
        let (hub, is_refused, about) = parts_of(case);
        assert_eq!(check_hub(hub).is_err(), is_refused, "{about}");
    }
}

/// Decision 0059 names neither, so the shared cases leave both out.
#[test]
fn an_address_can_have_a_port_and_a_scheme_in_capital_letters() {
    for right in ["https://127.0.0.1:9/files", "HTTPS://127.0.0.1/files"] {
        assert_eq!(fault_at(right), None, "{right}");
    }
    for port in ["", "9a", "+9", "65536"] {
        let address = format!("https://127.0.0.1:{port}/files");
        assert_eq!(check_address(&address), Err(SettingFault::Port), "{port}");
    }
}

/// The text has nothing that is not allowed, and is no address all the same.
#[test]
fn a_host_that_no_address_can_have_is_refused() {
    let address = "https://127.0.0.256/files";
    assert_eq!(check_address(address), Ok(()));
    let expected = NoContainer::Address(SettingFault::Host);
    assert_eq!(fault_at(address), Some(expected));
}

#[test]
fn the_namespace_is_the_name_in_the_names_of_the_files() {
    assert_eq!(check_namespace("contoso-1"), Ok(()));
    for refused in ["", "contoso.servicebus.windows.net", "con_toso", "é"] {
        assert_eq!(
            check_namespace(refused),
            Err(SettingFault::Name),
            "{refused}"
        );
    }
}

/// Tries a read whose settings are refused. No token is asked for, so no request can have gone out.
async fn refused(source: FirstReadSource<'_>) -> FirstReadError {
    let credential = Scripted::doing(&[]);
    let calls = Arc::clone(&credential);
    let error = first_read(source, credential, |_| {}).await.unwrap_err();
    assert_eq!(calls.calls(), 0, "{error:?}");
    error
}

#[tokio::test]
async fn a_read_with_a_refused_setting_says_which_and_why_and_sends_nothing() {
    for (container, fault) in [
        ("http://127.0.0.1:9/files", "address: Scheme"),
        ("files", "address: Scheme"),
        ("https://user@127.0.0.1/files", "address: Host"),
        ("https://127.0.0.1:x/files", "address: Port"),
        ("https://127.0.0.1:9/", "address: Path"),
    ] {
        let error = refused(FirstReadSource { container, ..RIGHT }).await;
        assert_eq!(error.kind, fault, "{container}");
    }
    for namespace in ["", "con/toso"] {
        let error = refused(FirstReadSource { namespace, ..RIGHT }).await;
        assert_eq!(error.kind, "namespace: Name", "{namespace}");
    }
    for hub in ["", "read/ings"] {
        let error = refused(FirstReadSource { hub, ..RIGHT }).await;
        assert_eq!(error.kind, "hub: Name", "{hub}");
    }
}

/// Both forms in which Azure hands out a secret, with one that is made up.
#[tokio::test]
async fn no_error_repeats_a_refused_setting() {
    let signed = format!("https://127.0.0.1:9/account/files%3Fsv%3D2026%26sig%3D{SECRET}");
    let connection = format!("Endpoint=sb://contoso/;SharedAccessKey={SECRET}");
    for (source, fault) in [
        (
            FirstReadSource {
                container: &signed,
                ..RIGHT
            },
            "address: Path",
        ),
        (
            FirstReadSource {
                namespace: &connection,
                ..RIGHT
            },
            "namespace: Name",
        ),
        (
            FirstReadSource {
                hub: &connection,
                ..RIGHT
            },
            "hub: Name",
        ),
    ] {
        let error = refused(source).await;
        assert_eq!(error.kind, fault);
        let shown = format!("{error:?}{error:#?}");
        assert!(!shown.contains(SECRET), "{fault}");
    }
}
