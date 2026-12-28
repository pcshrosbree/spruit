//! What holds for every answer, however it is put together.

use proptest::collection::vec;
use proptest::prelude::*;
use proptest::sample::select;

use super::super::NotValid;
use super::{answer, offset_of, read_text};

/// Pieces that mean something to XML or to the reader, some of them only together.
const PIECES: [&str; 32] = [
    "<",
    ">",
    "/>",
    "</",
    "&",
    ";",
    "&#x41;",
    "&lt;",
    "'",
    "\"",
    "=",
    " ",
    "\r",
    "<!--",
    "-->",
    "<?",
    "?>",
    "<![CDATA[",
    "]]>",
    "xml",
    "xmlns:a='1'",
    "xmlns=''",
    "a:b",
    "<x>",
    "</x>",
    "<x a='1'",
    "</entry>",
    "<entry>",
    "<id>",
    "</id>",
    "<title>0</title>",
    "<content/>",
];

proptest! {
    #![proptest_config(ProptestConfig::with_cases(20_000))]

    /// Nothing that is put into the entry changes what a valid answer says. It can only make it not valid.
    #[test]
    fn what_is_added_changes_nothing_or_spoils_the_answer(pieces in vec(select(&PIECES[..]), 0..8)) {
        let body = answer(["", "", &pieces.concat(), ""]);
        if read_text(&body).is_ok() {
            prop_assert_eq!(offset_of(&body), Some("a".to_owned()));
            // It is whole, so a comment behind it does no harm, and a letter does.
            prop_assert_eq!(read_text(&(body.clone() + "<!---->")), read_text(&body));
            prop_assert_eq!(read_text(&(body + "x")), Err(NotValid::NotXml));
        }
    }

    /// This answer ends with its last tag. Cut anywhere, it is not well-formed.
    #[test]
    fn a_part_of_an_answer_is_refused(cut in 0..1_000_usize) {
        let mut body = answer(["", "", "", ""]);
        body.truncate(cut.min(body.len() - 1));
        prop_assert_eq!(read_text(&body), Err(NotValid::NotXml));
    }
}
