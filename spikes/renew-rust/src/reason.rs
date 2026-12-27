//! What a peer's description of an ending says, reduced to one of five kinds and the words of a
//! fixed list. The description can echo a token, so nothing else of it is kept.
//!
//! `token-expiry` needs the whole text to say that the token expired, and nothing else. `ambiguous`
//! names a token's expiry or renewal beside something else, or in doubt; `other-cause` names another
//! cause; `not-recognised` names none, and `none` is no text. The .NET programs of the same run sorted by the same
//! patterns, so this one reads every character as .NET's patterns do.

use std::sync::LazyLock;

use regex::Regex;

/// The longest description read whole, in UTF-16 units, as .NET counts. A longer one is never
/// `token-expiry`.
const MAX_LENGTH: usize = 4096;

/// The words a record may name, in the order it names them; those from `FIRST_CAUSE` on name a
/// cause other than expiry.
const LISTED: [&str; 28] = [
    "token",
    "signature",
    "credential",
    "expired",
    "expires",
    "expiry",
    "expiration",
    "renew",
    "unauthorized",
    "not",
    "claim",
    "claims",
    "revoked",
    "idle",
    "inactive",
    "inactivity",
    "timeout",
    "stolen",
    "epoch",
    "throttled",
    "busy",
    "quota",
    "deleted",
    "disabled",
    "shutdown",
    "maintenance",
    "upgrade",
    "moved",
];
const FIRST_CAUSE: usize = 10;

const DOUBTS: [&str; 8] = [
    "not", "no", "never", "cannot", "t", "without", "may", "might",
];
const TOKENS: [&str; 5] = ["token", "tokens", "signature", "credential", "credentials"];

/// Tokens, addresses, ids and times, removed before the words are read.
static NOISE: LazyLock<Vec<Regex>> = LazyLock::new(|| {
    [
        r"SharedAccessSignature\s+\S+",
        r"\b(sr|sig|se|skn)=\S+",
        r"\beyJ[A-Za-z0-9_-]+(\.[A-Za-z0-9_-]+)*",
        r"\b(TrackingId|SystemTracker|Timestamp|ActivityId)\s*:\s*[^\s,]+",
        r"\b[a-z]+://\S+",
        r"\b[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}\b",
        r"\b(spike-d-)?[0-9a-f]{32}\b",
        r"\b\d{1,4}[/-]\d{1,2}[/-]\d{1,4}([T ]\d{1,2}:\d{2}(:\d{2}(\.\d+)?)?)?( ?[AP]M\b)?(Z\b|[+-]\d{2}:?\d{2}\b)?",
    ]
    .iter()
    .map(|shape| Regex::new(&format!("(?i){shape}")).expect("the shape is a valid pattern"))
    .collect()
});

/// The whole of a description that gives the token's expiry as the reason.
static EXPIRY: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(concat!(
        r"^ (expired token \| )?(",
        r"((the |its )?token ((has|is|was) )?expired|expired token)",
        r"|((the|this) )?(link|connection|session) (is|was|has been) ((force|forcibly) )?(closed|detached) ",
        r"(because (the |its )?token ((has|is|was) )?expired",
        r"|(due to|because of) ((the |its |an )?(token (expiry|expiration)|expired token)",
        r"|(the )?(expiry|expiration) of (the |its )?token))",
        r") \| (expiration time \| )?$",
    ))
    .expect("the pattern is valid")
});

static ENDS: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"(\| )+").expect("the pattern is valid"));

/// The kind of a description, and the listed words in it.
pub fn of(description: Option<&str>) -> (&'static str, Vec<&'static str>) {
    let Some(text) = description.filter(|d| !d.trim().is_empty()) else {
        return ("none", Vec::new());
    };
    let units: Vec<u16> = text.encode_utf16().collect();
    let whole = units.len() <= MAX_LENGTH;
    let words = if whole {
        normalise(text)
    } else {
        normalise(&String::from_utf16_lossy(&units[..MAX_LENGTH]))
    };
    let listed = LISTED.into_iter().filter(|w| has(&words, w)).collect();
    (sort(&words, whole), listed)
}

fn has(words: &str, word: &str) -> bool {
    words.contains(&format!(" {word} "))
}

fn sort(words: &str, whole: bool) -> &'static str {
    if whole && EXPIRY.is_match(words) {
        return "token-expiry";
    }
    let expiry = words.contains("expir");
    let any = |list: &[&str]| list.iter().any(|w| has(words, w));
    if has(words, "renew") || (expiry && any(&TOKENS)) {
        return "ambiguous";
    }
    if any(&LISTED[FIRST_CAUSE..]) {
        return if any(&DOUBTS) {
            "ambiguous"
        } else {
            "other-cause"
        };
    }
    if expiry {
        "ambiguous"
    } else {
        "not-recognised"
    }
}

/// Characters that belong to a word here and not in .NET's patterns: some marks, and numbers and
/// symbols that look like letters.
static NOT_IN_A_DOTNET_WORD: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"[\w--[\p{Letter}\p{Nonspacing_Mark}\p{Decimal_Number}\p{Connector_Punctuation}\x{200c}\x{200d}]]").expect("the pattern is valid")
});

/// The text with the characters replaced that these patterns and .NET's take differently. To .NET a
/// character outside the basic plane is two units that are neither a letter nor a digit nor a
/// space, as U+FFFF is here. And only here is a long s an `s` when case is ignored; a sharp s is
/// a letter that no pattern names.
fn as_dotnet_sees(text: &str) -> String {
    let mut seen = String::with_capacity(text.len());
    for c in text.chars() {
        match c {
            '\u{17f}' => seen.push('\u{df}'),
            c if c.len_utf16() == 2 => seen.push_str("\u{ffff}\u{ffff}"),
            c => seen.push(c),
        }
    }
    NOT_IN_A_DOTNET_WORD
        .replace_all(&seen, "\u{ffff}")
        .into_owned()
}

/// The text as lower-case words, each with a space on both sides. `|` stands for punctuation that
/// ends a phrase, and `?` for a word nobody can know.
fn normalise(text: &str) -> String {
    let text = NOISE.iter().fold(as_dotnet_sees(text), |text, shape| {
        shape.replace_all(&text, " ").into_owned()
    });
    let mut words = String::from(" ");
    let mut word = String::new();
    for c in text.chars() {
        if c.is_ascii_alphanumeric() {
            if c.is_ascii_uppercase() && word.ends_with(|last: char| last.is_ascii_lowercase()) {
                end(&mut words, &mut word);
            }
            word.push(c);
            continue;
        }
        end(&mut words, &mut word);
        words.push_str(match c {
            '\'' | '"' | '-' | '_' => "",
            c if c.is_ascii() && c.is_whitespace() => "",
            c if c == '?' || !c.is_ascii() => "? ",
            _ => "| ",
        });
    }
    end(&mut words, &mut word);
    words.push_str("| ");
    ENDS.replace_all(&words, "| ").into_owned()
}

fn end(words: &mut String, word: &mut String) {
    let w = std::mem::take(word);
    if w.is_empty() {
        return;
    }
    if !w.contains(|c: char| c.is_ascii_digit()) {
        words.push_str(&w.to_ascii_lowercase());
        words.push(' ');
    } else if w.len() == 1 || !w.bytes().all(|b| b.is_ascii_digit()) {
        // A number of two digits or more says nothing; 0 or 1 can stand for false or true.
        words.push_str("? ");
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// The hub's four words, in the form the service has used.
    #[test]
    fn the_hubs_own_ending_gives_its_four_words() {
        let text = "Unauthorized access. 'Listen' claim(s) are required to perform this operation. Code: RenewToken.";
        assert_eq!(
            of(Some(text)),
            ("ambiguous", vec!["token", "renew", "unauthorized", "claim"])
        );
    }

    fn all_are(kind: &str, texts: &[&str]) {
        for text in texts {
            assert_eq!(of(Some(text)).0, kind, "{text}");
        }
    }

    #[test]
    fn a_text_that_says_only_that_the_token_expired_is_token_expiry() {
        all_are(
            "token-expiry",
            &[
                "the token has expired",
                "ExpiredToken: The token is expired. Expiration time: '12/22/2026 7:01:02 PM'.",
                "TokenExpired",
                "The link was closed because the token expired.",
                "The connection was closed due to token expiration",
                "The link was closed due to an expired token",
                "The session was forcibly detached because of the expiry of the token.",
            ],
        );
    }

    #[test]
    fn an_expiry_in_doubt_or_beside_another_cause_is_ambiguous() {
        all_are(
            "ambiguous",
            &[
                "The link is force detached. Code: RenewToken. Details: Unauthorized access. The token has expired. TrackingId:00000000-aaaa-bbbb-cccc-000000000000, SystemTracker:gateway, Timestamp:2026-12-22T19:01:02",
                "The token has not expired",
                "The token hasn't expired",
                "The link was closed, but the token had not yet expired",
                "The token is not-expired",
                "The token was unexpired",
                "The token may have expired",
                "Has the token expired?",
                "Token expired: false",
                "Token expired: 0",
                "If the token expired, renew it",
                "The token expires at 2026-12-22T19:01:02Z",
                "The previous token has expired",
                "The token expired because the connection was closed",
                "Code: RenewToken",
                "The session expired",
                "Has the token expired",
                "The link was closed. Has the token expired",
                "The link was closed because the session expired. The token has expired.",
                "The link was closed due to unauthorized access. The token has expired.",
                "The link was closed. The token has expired.",
                "The token has expired. The connection was closed.",
                "The token has expired at",
                "The link was idle. The token has expired.",
                "The hub was moved; an expired token was also seen",
                "Closed by an administrator. The token has expired.",
                "The token has expired and the epoch is stale",
                "The token has expired. Le jeton a \u{00e9}t\u{00e9} r\u{00e9}voqu\u{00e9}.",
                "The token has expired. \u{043e}\u{0442}\u{043e}\u{0437}\u{0432}\u{0430}\u{043d}",
                "The link was not idle",
            ],
        );
    }

    #[test]
    fn a_listed_cause_without_an_expired_token_is_another_cause() {
        all_are(
            "other-cause",
            &[
                "Detach origin: AmqpMessagePublisher.IdleTimerExpired",
                "New receiver with higher epoch of '2' is created",
                "Unauthorized access. 'Listen' claim(s) are required to perform this operation.",
                "The access was revoked",
            ],
        );
    }

    #[test]
    fn a_text_without_a_listed_word_is_not_recognised() {
        all_are(
            "not-recognised",
            &["Something happened", "SENTINEL-dG9rZW4"],
        );
    }

    #[test]
    fn no_text_is_no_reason() {
        for text in [None, Some(""), Some("  ")] {
            assert_eq!(of(text), ("none", vec![]));
        }
    }

    /// What is past the longest text could name another cause.
    #[test]
    fn a_text_too_long_to_read_whole_is_never_token_expiry() {
        let text = "The token has expired.";
        let whole = format!("{text}{}", " ".repeat(MAX_LENGTH - text.len()));
        assert_eq!(of(Some(&whole)).0, "token-expiry");
        assert_eq!(of(Some(&format!("{whole} "))).0, "ambiguous");
    }

    #[test]
    fn the_listed_words_are_named_in_the_lists_order() {
        let text = "The token has not expired; the idle link of 'someone' was detached";
        assert_eq!(of(Some(text)).1, ["token", "expired", "not", "idle"]);
    }

    #[test]
    fn every_listed_word_is_named() {
        let text = "token signature credential expired expires expiry expiration renew unauthorized \
                    not claim claims revoked idle inactive inactivity timeout stolen epoch throttled \
                    busy quota deleted disabled shutdown maintenance upgrade moved";
        assert_eq!(of(Some(text)).1, text.split(' ').collect::<Vec<_>>());
    }

    #[test]
    fn a_token_in_the_text_gives_no_words() {
        let text = "Refused: 'SharedAccessSignature sr=x%2fidle&sig=revoked&se=1&skn=stolen'";
        assert_eq!(of(Some(text)), ("not-recognised", vec![]));
    }

    #[test]
    fn words_inside_ids_and_addresses_are_not_named() {
        for text in [
            "Something happened. TrackingId:stolen",
            "Something happened. SystemTracker: idle-epoch",
            "Something happened at amqp://deleted.example/busy",
            "Something happened to eyJ0eXAi.idle.moved",
            "Something happened, sig=idle",
        ] {
            assert_eq!(of(Some(text)), ("not-recognised", vec![]), "{text}");
        }
    }

    /// Each text would be sorted otherwise if Rust's patterns read the character in their own way.
    #[test]
    fn a_character_is_read_as_dotnets_patterns_read_it() {
        // A long s is no `s`, so this is no signature and its word counts.
        assert_eq!(of(Some("\u{17f}ig=idle")), ("other-cause", vec!["idle"]));
        // A digit outside the basic plane is no digit, so these are no date.
        let digits = "The token has expired. \u{1d7d9}/\u{1d7d9}/\u{1d7d9}";
        assert_eq!(of(Some(digits)).0, "ambiguous");
        // Neither a letter from there nor a Roman numeral belongs to a word, so a signature starts here.
        for before in ["\u{10400}", "\u{2167}"] {
            let text = format!("Unauthorized {before}sig=idle");
            assert_eq!(
                of(Some(&text)),
                ("not-recognised", vec!["unauthorized"]),
                "{text}"
            );
        }
    }
}
