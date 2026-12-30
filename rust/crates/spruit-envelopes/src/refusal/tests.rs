//! The message of a refusal.

use std::error::Error;
use std::fmt::{self, Write};

use super::{EnvelopeRefusal, LONGEST_NAME, RefusalReason};

fn message(reason: RefusalReason, name: &str) -> String {
    EnvelopeRefusal { reason, name }.to_string()
}

/// The name as a message has it, with its quotes and what stands behind them.
fn shown(name: &str) -> String {
    let message = message(RefusalReason::Empty, name);
    let name = message.strip_suffix(" is empty or not given");
    name.unwrap().to_owned()
}

#[test]
fn each_reason_has_its_sentence() {
    use RefusalReason::{
        AboveTheBasicPlane, Empty, ForbiddenCharacter, NameNotAllowed, OtherMode, ReadsAsAnError,
        WrongFormat,
    };
    for (reason, sentence) in [
        (Empty, r#""x" is empty or not given"#),
        (
            ForbiddenCharacter,
            r#""x" has a text with a control character or a noncharacter of Unicode"#,
        ),
        (
            AboveTheBasicPlane,
            r#""x" has a text with a character above U+FFFF, which can stop Capture for the partition"#,
        ),
        (
            ReadsAsAnError,
            r#""x" has a text that a reader would take for a value that Capture couldn't keep"#,
        ),
        (
            WrongFormat,
            r#""x" has a text that doesn't have the right form"#,
        ),
        (
            OtherMode,
            r#""x" has a content type of CloudEvents' structured mode, which can't be used here"#,
        ),
        (
            NameNotAllowed,
            r#""x" is a name that the event can't have beside its fields, or is given twice"#,
        ),
    ] {
        assert_eq!(message(reason, "x"), sentence);
    }
}

#[test]
fn everything_but_printable_ascii_is_escaped() {
    for (name, text) in [
        ("cloudEvents:a b~", r#""cloudEvents:a b~""#),
        ("a\nb", r#""a\nb""#),
        ("a\rb", r#""a\rb""#),
        ("a\"b", r#""a\"b""#),
        ("a\\b", r#""a\\b""#),
        ("a\0b", r#""a\u{0}b""#),
        ("a\u{7f}b", r#""a\u{7f}b""#),
        ("a\u{85}b", r#""a\u{85}b""#),
        // It turns the direction of writing.
        ("a\u{202e}b", r#""a\u{202e}b""#),
        // A letter that `escape_debug` would leave as it is.
        ("\u{e9}", r#""\u{e9}""#),
        ("\u{1f600}", r#""\u{1f600}""#),
        ("", r#""""#),
    ] {
        assert_eq!(shown(name), text);
    }
}

#[test]
fn a_name_is_cut_only_above_the_limit() {
    let at_the_limit = "a".repeat(LONGEST_NAME);
    assert_eq!(shown(&at_the_limit), format!("\"{at_the_limit}\""));
    let above = format!("{at_the_limit}b");
    assert_eq!(shown(&above), format!("\"{at_the_limit}\"..."));
}

/// The limit counts the bytes of the escape and not the character's own: `\u{e9}` has six here, and two in UTF-8.
#[test]
fn an_escape_is_whole_or_left_out() {
    let fits = "a".repeat(LONGEST_NAME - 6);
    assert_eq!(
        shown(&format!("{fits}\u{e9}")),
        format!("\"{fits}\\u{{e9}}\"")
    );
    let one_too_long = "a".repeat(LONGEST_NAME - 5);
    // What follows would fit, but nothing comes after a cut.
    assert_eq!(
        shown(&format!("{one_too_long}\u{e9}b")),
        format!("\"{one_too_long}\"...")
    );
}

/// Notes the longest piece that it gets.
#[derive(Default)]
struct Pieces {
    longest: usize,
    all: usize,
}

impl Write for Pieces {
    fn write_str(&mut self, piece: &str) -> fmt::Result {
        self.longest = self.longest.max(piece.len());
        self.all += piece.len();
        Ok(())
    }
}

/// So no text of the whole name is made on the way. It doesn't count allocations.
#[test]
fn a_long_name_is_written_piece_by_piece() {
    let refusal = EnvelopeRefusal {
        reason: RefusalReason::Empty,
        name: &"\u{202e}".repeat(1_000_000),
    };
    let mut pieces = Pieces::default();
    write!(pieces, "{refusal}").unwrap();
    assert!(pieces.longest < 100, "{}", pieces.longest);
    assert!(pieces.all < LONGEST_NAME + 100, "{}", pieces.all);
}

/// A program can pass it on as any other error. The field keeps the text as it came.
#[test]
fn it_is_an_error_and_its_name_stays_raw() {
    let refusal = EnvelopeRefusal {
        reason: RefusalReason::Empty,
        name: "a\nb",
    };
    assert_eq!(refusal.name, "a\nb");
    let error: Box<dyn Error + Send + Sync> = Box::new(refusal);
    assert!(error.source().is_none());
    assert_eq!(error.to_string(), refusal.to_string());
}
