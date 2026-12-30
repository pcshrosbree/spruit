//! IPv6 addresses, each rule of the grammar by itself, and against the standard library.

use std::net::Ipv6Addr;

use proptest::prelude::*;

use super::is_version_6;

#[test]
fn an_address_has_eight_groups() {
    for (text, is_good) in [
        ("1:2:3:4:5:6:7:8", true),
        ("1:2:3:4:5:6:7", false),
        ("1:2:3:4:5:6:7:8:9", false),
        ("1:2:3:4:5:6:7:", false),
        (":1:2:3:4:5:6:7", false),
        ("", false),
        (":", false),
    ] {
        assert_eq!(is_version_6(text), is_good, "{text}");
    }
}

#[test]
fn two_colons_stand_for_one_group_or_more() {
    for (text, is_good) in [
        ("::", true),
        ("::1", true),
        ("1::", true),
        ("1:2:3::5:6:7:8", true),
        ("::2:3:4:5:6:7:8", true),
        ("1:2:3:4:5:6:7::", true),
        ("1:2:3:4::5:6:7:8", false),
        ("::1:2:3:4:5:6:7:8", false),
        ("1:2:3:4:5:6:7:8::", false),
        (":::", false),
        ("1::2::3", false),
        ("::1:", false),
        (":1::", false),
    ] {
        assert_eq!(is_version_6(text), is_good, "{text}");
    }
}

#[test]
fn a_group_has_one_to_four_hexadecimal_digits() {
    for (text, is_good) in [
        ("::0", true),
        ("::00aF", true),
        ("::12345", false),
        ("::g", false),
        ("::+1", false),
        ("::1%25eth0", false),
        ("12345::", false),
        ("::\u{e9}", false),
    ] {
        assert_eq!(is_version_6(text), is_good, "{text}");
    }
}

#[test]
fn an_ipv4_address_stands_for_the_last_two_groups() {
    for (text, is_good) in [
        ("::1.2.3.4", true),
        ("1:2:3:4:5:6:1.2.3.4", true),
        ("1:2:3:4:5::1.2.3.4", true),
        ("1:2:3:4:5:6:7:1.2.3.4", false),
        ("1:2:3:4:5:6::1.2.3.4", false),
        ("1.2.3.4", false),
        ("1.2.3.4::", false),
        ("::1.2.3.4:5", false),
    ] {
        assert_eq!(is_version_6(text), is_good, "{text}");
    }
}

#[test]
fn an_ipv4_address_has_four_numbers_up_to_255() {
    for (last, is_good) in [
        ("0.9.10.99", true),
        ("100.199.200.249", true),
        ("250.255.0.0", true),
        ("256.0.0.0", false),
        ("260.0.0.0", false),
        ("300.0.0.0", false),
        ("1000.0.0.0", false),
        ("01.0.0.0", false),
        ("00.0.0.0", false),
        ("1.2.3", false),
        ("1.2.3.4.5", false),
        ("1.2.3.", false),
        (".1.2.3", false),
        ("1.2..3", false),
        ("1.2.3.a", false),
    ] {
        assert_eq!(is_version_6(&format!("::{last}")), is_good, "{last}");
    }
}

proptest! {
    /// It takes the texts that the standard library takes, which reads the same form. Random texts of the form's own pieces find
    /// combinations of groups that a few cases do not. 0 to 10 pieces.
    #[test]
    fn it_agrees_with_the_standard_library(
        pieces in prop::collection::vec(prop_oneof![
            6 => "[0-9a-fA-F]{1,4}:",
            1 => Just(String::from(":")),
            1 => Just(String::from("::")),
            1 => "[0-9a-f]{1,5}",
            1 => "[0-9]{1,3}\\.[0-9]{1,3}\\.[0-9]{1,3}\\.[0-9]{1,3}",
        ], 0..=10),
    ) {
        let text = pieces.concat();
        prop_assert_eq!(is_version_6(&text), text.parse::<Ipv6Addr>().is_ok(), "{}", text);
    }
}
