//! Media types, each rule of RFC 2045 by itself.

use super::is_media_type;

/// The `tspecials` of the RFC.
const NOT_IN_A_TOKEN: &str = "()<>@,;:\\\"/[]?=";

/// Each character of ASCII, in each token.
#[test]
fn a_token_has_its_characters() {
    for character in '\0'..='\x7f' {
        let is_good = character.is_ascii_graphic() && !NOT_IN_A_TOKEN.contains(character);
        for (before, behind) in [
            ("a", "b/c"),
            ("a/b", "c"),
            ("a/b;c", "d=e"),
            ("a/b;c=d", "e"),
        ] {
            let text = format!("{before}{character}{behind}");
            assert_eq!(is_media_type(&text), is_good, "{text:?}");
        }
    }
}

#[test]
fn no_part_is_missing() {
    for (text, is_good) in [
        ("a/b", true),
        ("X-a/x.b+c", true),
        ("", false),
        ("a", false),
        ("/b", false),
        ("a/", false),
        ("a/b/c", false),
        ("a/b;", false),
        ("a/b; ", false),
        ("a/b;;c=d", false),
        ("a/b;c", false),
        ("a/b;=d", false),
        ("a/b;c=", false),
        ("a/b;c=;d=e", false),
        ("a/b;c=d;e=f;g=h", true),
        ("a/b;c=d;", false),
        ("a/b c=d", false),
        (";c=d", false),
    ] {
        assert_eq!(is_media_type(text), is_good, "{text}");
    }
}

#[test]
fn quotes_hold_any_ascii_and_close() {
    for (value, is_good) in [
        (r#""""#, true),
        (r#"" ()<>@,;:/[]?=""#, true),
        (r#""\"""#, true),
        (r#""\\""#, true),
        (r#""\a""#, true),
        (r#"""#, false),
        (r#""a"#, false),
        (r#""a\""#, false),
        (r#""a\"#, false),
        (r#""a"b"#, false),
        (r#"a"b""#, false),
        ("\"\u{e9}\"", false),
        ("\"\\\u{e9}\"", false),
    ] {
        for behind in ["", ";c=d", " ; c=\"d\""] {
            let text = format!("a/b;c={value}{behind}");
            // A value that isn't closed can take the quotes of the next parameter for its own.
            if is_good || behind.is_empty() {
                assert_eq!(is_media_type(&text), is_good, "{text}");
            }
        }
    }
}

#[test]
fn spaces_stand_only_beside_a_semicolon() {
    for (text, is_good) in [
        ("a/b ;c=d", true),
        ("a/b; c=d", true),
        ("a/b   ;   c=d   ;   e=f", true),
        ("a/b;c=\"d\" ;e=f", true),
        (" a/b", false),
        ("a /b", false),
        ("a/ b", false),
        ("a/b ", false),
        ("a/b;c =d", false),
        ("a/b;c= d", false),
        ("a/b;c=d ", false),
        ("a/b;c=d e=f", false),
        ("a/b;c d=e", false),
    ] {
        assert_eq!(is_media_type(text), is_good, "{text}");
    }
}

#[test]
fn a_comment_and_characters_outside_ascii_are_refused() {
    for text in [
        "a/b (c)",
        "a/b;(c)d=e",
        "\u{e9}/b",
        "a/\u{e9}",
        "a/b;\u{e9}=c",
        "a/b;c=\u{e9}",
    ] {
        assert!(!is_media_type(text), "{text}");
    }
}
