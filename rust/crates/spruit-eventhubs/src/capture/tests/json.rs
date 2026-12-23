//! The strict JSON reader.

use std::borrow::Cow;

use proptest::prelude::*;
use serde_json::Value;

use crate::capture::json::{Json, JsonError, MAX_DEPTH};

fn readable(text: &str) -> bool {
    Json::parse(text).is_ok()
}

fn text(value: &str) -> Json<'_> {
    Json::Text(Cow::Borrowed(value))
}

#[test]
fn a_value_is_read_with_its_members_sorted() {
    let read = Json::parse(" { \"b\" : [ \"x\" , 1 ] ,\t\"a\" : { } ,\r\n\"c\" : null } ");
    assert_eq!(
        read,
        Ok(Json::Object(vec![
            ("a".into(), Json::Object(vec![])),
            ("b".into(), Json::Array(vec![text("x"), Json::Other])),
            ("c".into(), Json::Other),
        ]))
    );
}

#[test]
fn a_member_is_found_by_its_name() {
    let object = Json::parse(r#"{"type":"record","name":"x"}"#).unwrap();
    assert_eq!(object.member("name"), Some(&text("x")));
    assert_eq!(object.member("type"), Some(&text("record")));
    assert_eq!(object.member("na"), None);
    assert_eq!(text("name").member("name"), None);
}

#[test]
fn escapes_are_read() {
    let read = Json::parse(r#""a\"\\\/\b\f\n\r\t\u00e9\uD83D\uDE00z""#);
    assert_eq!(read, Ok(text("a\"\\/\u{8}\u{c}\n\r\té\u{1f600}z")));
}

/// The characters just outside the surrogates, and the first and the last pair.
#[test]
fn escapes_around_the_surrogates_are_read() {
    let read = Json::parse(r#""\ud7ff\ue000\ud800\udc00\udbff\udfff""#);
    assert_eq!(read, Ok(text("\u{d7ff}\u{e000}\u{10000}\u{10ffff}")));
}

#[test]
fn an_empty_list_may_have_spaces_in_it() {
    assert_eq!(Json::parse("[ ]"), Ok(Json::Array(vec![])));
    assert_eq!(Json::parse("{ }"), Ok(Json::Object(vec![])));
}

#[test]
fn a_text_without_escapes_is_borrowed() {
    assert!(matches!(
        Json::parse("\"plain é\""),
        Ok(Json::Text(Cow::Borrowed("plain é")))
    ));
}

#[test]
fn what_is_no_json_is_refused() {
    let refused = [
        "",
        " ",
        "{",
        "[",
        "\"",
        "\"a",
        "tr",
        "True",
        "NaN",
        "// no\n1",
        "'a'",
        "{a:1}",
        "{\"a\"}",
        "{\"a\" 1}",
        "{\"a\":}",
        "{\"a\":1,}",
        "{\"a\":1 \"b\":2}",
        "{,}",
        "[1,]",
        "[1 2]",
        "[,]",
        "[1}",
        "1 1",
        "\u{feff}1",
        "\u{a0}1",
        "\u{c}1",
        "\u{b}1",
    ];
    for text in refused {
        assert_eq!(Json::parse(text), Err(JsonError::NotReadable), "{text}");
    }
}

#[test]
fn a_text_that_is_not_whole_or_not_allowed_is_refused() {
    let refused = [
        r#""\"#,
        r#""\x""#,
        r#""\u""#,
        r#""\u12""#,
        r#""\u12g4""#,
        r#""\u+123""#,
        "\"\\u12é\"",
        "\"a\nb\"",
        "\"\u{0}\"",
        "\"\u{1f}\"",
    ];
    for text in refused {
        assert_eq!(Json::parse(text), Err(JsonError::NotReadable), "{text}");
    }
    assert!(readable("\" \u{7f}\""));
}

#[test]
fn half_of_a_surrogate_pair_is_refused() {
    let refused = [
        r#""\ud800""#,
        r#""\udc00""#,
        r#""\ud800x""#,
        r#""\ud800dc00""#,
        r#""\ud800\n""#,
        r#""\ud800\ud800""#,
        r#""\ud800\u0041""#,
        r#""\udc00\ud800""#,
        r#"{"\ud800":1}"#,
    ];
    for text in refused {
        assert_eq!(Json::parse(text), Err(JsonError::NotReadable), "{text}");
    }
}

#[test]
fn only_the_numbers_of_json_are_read() {
    for number in [
        "0", "-0", "10", "0.50", "-1.5e+10", "1E-7", "0e0", "1e999999",
    ] {
        assert_eq!(Json::parse(number), Ok(Json::Other), "{number}");
    }
    for number in [
        "-", "+1", "01", "-01", ".5", "1.", "1.e5", "1e", "1e+", "1e+-1", "0x1", "1a", "--1",
    ] {
        assert_eq!(Json::parse(number), Err(JsonError::NotReadable), "{number}");
    }
}

#[test]
fn a_repeated_member_is_refused_wherever_it_is() {
    let refused = [
        r#"{"a":1,"a":1}"#,
        r#"{"a":1,"b":2,"a":3}"#,
        r#"{"a":1,"\u0061":2}"#,
        r#"[{"x":{"a":1,"a":2}}]"#,
        r#"{"":1,"":2}"#,
    ];
    for text in refused {
        assert_eq!(Json::parse(text), Err(JsonError::NotReadable), "{text}");
    }
    assert!(readable(r#"{"a":{"a":1},"A":[{"a":1},{"a":1}]}"#));
}

#[test]
fn arrays_are_as_deep_as_is_allowed_and_no_deeper() {
    let nested = |depth: usize| format!("{}{}", "[".repeat(depth), "]".repeat(depth));
    assert!(readable(&nested(MAX_DEPTH)));
    assert!(!readable(&nested(MAX_DEPTH + 1)));
}

#[test]
fn objects_are_as_deep_as_is_allowed_and_no_deeper() {
    let nested = |depth: usize| {
        let inside = depth - 1;
        format!("{}{{}}{}", "{\"a\":".repeat(inside), "}".repeat(inside))
    };
    assert!(readable(&nested(MAX_DEPTH)));
    assert!(!readable(&nested(MAX_DEPTH + 1)));
}

/// A text as deep as a file could make it. Without the bound, it would use up the stack.
#[test]
fn a_very_deep_text_is_refused() {
    const DEEP: usize = 1_000_000;
    let text = format!("{}{}", "[".repeat(DEEP), "]".repeat(DEEP));
    assert!(!readable(&text));
}

/// The value as another JSON library gives it, in the form that this one has.
fn same(ours: &Json<'_>, theirs: &Value) -> bool {
    match (ours, theirs) {
        (Json::Text(ours), Value::String(theirs)) => ours == theirs,
        (Json::Array(ours), Value::Array(theirs)) => {
            ours.len() == theirs.len() && ours.iter().zip(theirs).all(|(a, b)| same(a, b))
        }
        (Json::Object(ours), Value::Object(theirs)) => {
            ours.len() == theirs.len()
                && ours
                    .iter()
                    .all(|(name, value)| theirs.get(name.as_ref()).is_some_and(|b| same(value, b)))
        }
        (Json::Other, Value::Number(_) | Value::Bool(_) | Value::Null) => true,
        _ => false,
    }
}

fn any_value() -> impl Strategy<Value = Value> {
    let leaf = prop_oneof![
        Just(Value::Null),
        any::<bool>().prop_map(Value::from),
        any::<i64>().prop_map(Value::from),
        any::<String>().prop_map(Value::from),
    ];
    leaf.prop_recursive(4, 32, 4, |inner| {
        prop_oneof![
            prop::collection::vec(inner.clone(), 0..4).prop_map(Value::from),
            prop::collection::btree_map(any::<String>(), inner, 0..4)
                .prop_map(|members| Value::Object(members.into_iter().collect())),
        ]
    })
}

proptest! {
    /// **What this proves:** whatever JSON `serde_json` writes, this reader reads as the same value. So no sound schema is
    /// refused because of how it is written.
    ///
    /// **Why random inputs matter:** texts of any characters, with their escapes, at any place in a value.
    ///
    /// **Parameters:** `value`, up to 4 levels, 32 values and 4 of them in a list, with 64-bit integers and any texts;
    /// `pretty`, with or without line breaks and spaces.
    #[test]
    fn what_another_library_writes_is_read(value in any_value(), pretty: bool) {
        let written = if pretty {
            serde_json::to_string_pretty(&value).unwrap()
        } else {
            value.to_string()
        };
        let read = Json::parse(&written).unwrap();
        prop_assert!(same(&read, &value), "{written}");
    }

    /// **What this proves:** of the texts below, this reader reads none that `serde_json` refuses, and reads the others as the
    /// same value. So it lets nothing of that kind through that is not JSON. It may refuse more, such as a repeated member.
    ///
    /// **Why random inputs matter:** nearly all of these texts are broken, in ways that nobody would write down.
    ///
    /// **Parameters:** `text`, up to 12 of the characters that JSON gives a meaning. It has at most one exponent digit at the
    /// end of a number, so that no number is too large for `serde_json`.
    #[test]
    fn nothing_is_read_that_another_library_refuses(
        text in r#"([\[\]{}:," 0-2a.\\u-]|[0-2][eE][+-]?[0-2]?[ ,\]}]){0,12}"#,
    ) {
        if let Ok(read) = Json::parse(&text) {
            let theirs: Value = serde_json::from_str(&text).expect(&text);
            prop_assert!(same(&read, &theirs), "{text}");
        }
    }
}
