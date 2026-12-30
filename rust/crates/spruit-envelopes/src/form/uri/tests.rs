//! URI references and absolute URIs, each rule of RFC 3986 by itself.

use super::{is_absolute, is_reference};

#[test]
fn the_examples_of_the_rfc_are_good() {
    // Section 1.1.2, and references of section 5.4.
    for text in [
        "ftp://ftp.is.co.za/rfc/rfc1808.txt",
        "http://www.ietf.org/rfc/rfc2396.txt",
        "ldap://[2001:db8::7]/c=GB?objectClass?one",
        "mailto:John.Doe@example.com",
        "news:comp.infosystems.www.servers.unix",
        "tel:+1-816-555-1212",
        "telnet://192.0.2.16:80/",
        "urn:oasis:names:specification:docbook:dtd:xml:4.1.2",
        "http:g",
    ] {
        assert!(is_absolute(text), "{text}");
        assert!(is_reference(text), "{text}");
    }
    for text in [
        "",
        "g",
        "./g",
        "g/",
        "/g",
        "//g",
        "?y",
        "g?y",
        "#s",
        "g#s",
        "g?y#s",
        ";x",
        "g;x?y#s",
        ".",
        "..",
        "../../g",
        "/./g",
        "g;x=1/../y",
        "g#s/../x",
    ] {
        assert!(!is_absolute(text), "{text}");
        assert!(is_reference(text), "{text}");
    }
}

#[test]
fn an_absolute_uri_has_no_fragment() {
    for text in ["a:b#c", "a:#", "a://b#c", "a:?b#c"] {
        assert!(is_reference(text), "{text}");
        assert!(!is_absolute(text), "{text}");
    }
}

/// Without a good scheme, a colon can't stand in the first segment of a path.
#[test]
fn a_scheme_begins_with_a_letter() {
    for (text, is_good) in [
        ("a:", true),
        ("Z9+-.:", true),
        (":a", false),
        ("9a:b", false),
        ("+a:b", false),
        ("a_b:c", false),
        ("a%41:c", false),
        ("a@b:c", false),
    ] {
        assert_eq!(is_reference(text), is_good, "{text}");
        assert_eq!(is_absolute(text), is_good, "{text}");
    }
    for text in ["./9a:b", "a/b:c", "/a:b", "?a:b", "#a:b", "//a/b:c"] {
        assert!(is_reference(text), "{text}");
        assert!(!is_absolute(text), "{text}");
    }
}

/// Each character of ASCII, in each part of the reference.
#[test]
fn each_part_has_its_own_characters() {
    const IN_A_NAME: &str = "-._~!$&'()*+,;=";
    for character in '\0'..='\x7f' {
        let in_a_name = character.is_ascii_alphanumeric() || IN_A_NAME.contains(character);
        let in_a_path = in_a_name || ":@/".contains(character);
        let in_a_query = in_a_path || character == '?';
        for (before, behind, is_good) in [
            // A question mark ends the path, and a number sign ends path and query.
            ("/a", "b", in_a_path || "?#".contains(character)),
            ("a:b", "c", in_a_path || "?#".contains(character)),
            ("?a", "b", in_a_query || character == '#'),
            ("#a", "b", in_a_query),
            ("//a", "@h", in_a_name || ":/?#".contains(character)),
            ("//u@a", "1/", in_a_name || ":/?#".contains(character)),
            ("//[v1.a", "b]", in_a_name || character == ':'),
        ] {
            // Behind a colon in a host stands the port, and `1` is one.
            let text = format!("{before}{character}{behind}");
            assert_eq!(is_reference(&text), is_good, "{text:?}");
        }
    }
}

#[test]
fn nothing_outside_ascii_is_good_in_any_part() {
    for text in [
        "\u{e9}",
        "a:\u{e9}",
        "?\u{e9}",
        "#\u{e9}",
        "//\u{e9}",
        "//\u{e9}@h",
        "\u{e9}:a",
        "//h:\u{661}",
        "//[v1.\u{e9}]",
    ] {
        assert!(!is_reference(text), "{text}");
    }
}

#[test]
fn an_escape_has_two_digits_in_every_part() {
    for before in ["a", "a:", "?", "#", "//", "//u@"] {
        for (escape, is_good) in [
            ("%4a", true),
            ("%C3%A9", true),
            ("%", false),
            ("%4", false),
            ("%4g", false),
            ("%g4", false),
            ("%%41", false),
        ] {
            let text = format!("{before}{escape}");
            assert_eq!(is_reference(&text), is_good, "{text}");
        }
    }
    assert!(is_reference("//%41@h"));
    assert!(!is_reference("//%4@h"));
    assert!(!is_reference("//[v1.%41]"));
}

#[test]
fn an_authority_has_a_host_and_may_have_more() {
    for (authority, is_good) in [
        ("", true),
        ("h", true),
        ("h:", true),
        (":80", true),
        ("h:0123456789", true),
        ("h:8 ", false),
        ("h:-1", false),
        ("h:80:80", false),
        ("@h", true),
        ("u:p:q@h:80", true),
        ("u@v@h", false),
        ("999.1.1.1", true),
        ("a[b", false),
        ("a]", false),
    ] {
        for behind in ["", "/a", "?a", "#a"] {
            let text = format!("//{authority}{behind}");
            assert_eq!(is_reference(&text), is_good, "{text}");
        }
    }
}

#[test]
fn an_address_in_brackets_is_whole() {
    for (host, is_good) in [
        ("[::1]", true),
        ("[::1]:", true),
        ("[::1]:80", true),
        ("u@[::1]", true),
        ("[::1]80", false),
        ("[::1]:a", false),
        ("[::1", false),
        ("[]", false),
        ("[1.2.3.4]", false),
        ("[h]", false),
        ("[::1]]", false),
        ("[[::1]]", false),
        ("a[::1]", false),
        ("[v1F.a:b]", true),
        ("[v.a]", false),
        ("[vg.a]", false),
        ("[v1.]", false),
        ("[v1]", false),
        ("[1.a]", false),
        ("[v1.a@b]", false),
    ] {
        let text = format!("a://{host}/b");
        assert_eq!(is_reference(&text), is_good, "{text}");
    }
}
