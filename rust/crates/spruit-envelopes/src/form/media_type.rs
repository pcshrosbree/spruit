//! Media types by RFC 2045, section 5.1, without comments.

/// Whether a text is a type, a subtype and any parameters. Outside quotes, spaces stand only beside a semicolon.
///
/// It doesn't look for control characters inside quotes: a text with one is refused before.
pub(crate) fn is_media_type(text: &str) -> bool {
    behind_type(text).is_some_and(|mut rest| {
        // Each round takes a semicolon away at least, so this ends.
        while !rest.is_empty() {
            let Some(behind) = behind_parameter(rest) else {
                return false;
            };
            rest = behind;
        }
        true
    })
}

/// What is behind the type and the subtype.
fn behind_type(text: &str) -> Option<&str> {
    behind_token(behind_token(text)?.strip_prefix('/')?)
}

/// What is behind a semicolon with its spaces, and one parameter.
fn behind_parameter(text: &str) -> Option<&str> {
    let parameter = text
        .trim_start_matches(' ')
        .strip_prefix(';')?
        .trim_start_matches(' ');
    let value = behind_token(parameter)?.strip_prefix('=')?;
    match value.strip_prefix('"') {
        Some(quoted) => behind_quoted(quoted),
        None => behind_token(value),
    }
}

/// What is behind the longest token at the start. A token has one character at least.
fn behind_token(text: &str) -> Option<&str> {
    let rest = text.trim_start_matches(is_token_character);
    (rest.len() < text.len()).then_some(rest)
}

/// Any character of ASCII but the space, control characters and the `tspecials` of the RFC.
fn is_token_character(character: char) -> bool {
    character.is_ascii_graphic()
        && !matches!(
            character,
            '(' | ')'
                | '<'
                | '>'
                | '@'
                | ','
                | ';'
                | ':'
                | '\\'
                | '"'
                | '/'
                | '['
                | ']'
                | '?'
                | '='
        )
}

/// What is behind the closing quote. A backslash takes the next character with it, also a quote. By RFC 822, all of it is ASCII.
fn behind_quoted(text: &str) -> Option<&str> {
    let mut characters = text.chars();
    loop {
        let character = match characters.next()? {
            '"' => return Some(characters.as_str()),
            '\\' => characters.next()?,
            other => other,
        };
        if !character.is_ascii() {
            return None;
        }
    }
}

#[cfg(test)]
mod tests;
