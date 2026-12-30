//! URI references and absolute URIs, by the grammar of RFC 3986, appendix A.

use crate::form::ip_address;

/// Whether a text is a `URI-reference` (section 4.1).
pub(crate) fn is_reference(text: &str) -> bool {
    let (rest, fragment) = cut(text, '#');
    has_scheme_and_parts(rest).is_some() && fragment.is_none_or(is_query)
}

/// Whether a text is an `absolute-URI` (section 4.3). It has a scheme and no fragment: a `#` can't stand in any other part.
pub(crate) fn is_absolute(text: &str) -> bool {
    has_scheme_and_parts(text) == Some(true)
}

/// The text before the first mark, and the text behind it if there is one.
fn cut(text: &str, mark: char) -> (&str, Option<&str>) {
    text.split_once(mark)
        .map_or((text, None), |(before, behind)| (before, Some(behind)))
}

/// Looks at everything but the fragment. `None` if a part doesn't have its form, and otherwise whether there is a scheme.
fn has_scheme_and_parts(text: &str) -> Option<bool> {
    let (rest, query) = cut(text, '?');
    // Without a scheme, no colon can stand before the first slash. So a colon there always ends a scheme.
    let (scheme, rest) = match rest.split_once(':') {
        Some((scheme, behind)) if !scheme.contains('/') => (Some(scheme), behind),
        Some(_) | None => (None, rest),
    };
    // A path can't begin with two slashes: those begin an authority.
    let (authority, path) = match rest.strip_prefix("//") {
        Some(behind) => behind
            .find('/')
            .and_then(|slash| behind.split_at_checked(slash))
            .map_or((Some(behind), ""), |(authority, path)| {
                (Some(authority), path)
            }),
        None => (None, rest),
    };
    let is_good = scheme.is_none_or(is_scheme)
        && authority.is_none_or(is_authority)
        && is_made_of(path, |byte| is_path_character(byte) || byte == b'/')
        && query.is_none_or(is_query);
    is_good.then_some(scheme.is_some())
}

fn is_scheme(text: &str) -> bool {
    text.starts_with(|first: char| first.is_ascii_alphabetic())
        && text
            .bytes()
            .all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'+' | b'-' | b'.'))
}

/// `[ userinfo "@" ] host [ ":" port ]`. The host can be empty, and so can the port.
fn is_authority(text: &str) -> bool {
    let host_and_port = match text.split_once('@') {
        Some((user, behind)) => {
            if !is_made_of(user, |byte| is_name_character(byte) || byte == b':') {
                return false;
            }
            behind
        }
        None => text,
    };
    if let Some(literal) = host_and_port.strip_prefix('[') {
        let Some((address, behind)) = literal.split_once(']') else {
            return false;
        };
        let port = behind.strip_prefix(':');
        return (ip_address::is_version_6(address) || is_later_version(address))
            && (behind.is_empty() || port.is_some_and(is_port));
    }
    // An IPv4 address has the form of a name too, so nobody has to look for one.
    let (host, port) = cut(host_and_port, ':');
    is_made_of(host, is_name_character) && port.is_none_or(is_port)
}

fn is_port(text: &str) -> bool {
    text.bytes().all(|byte| byte.is_ascii_digit())
}

/// `IPvFuture`: the letter v, a version, a dot, and the address.
fn is_later_version(text: &str) -> bool {
    let Some((version, address)) = text
        .strip_prefix(['v', 'V'])
        .and_then(|rest| rest.split_once('.'))
    else {
        return false;
    };
    let has_version = !version.is_empty() && version.bytes().all(|byte| byte.is_ascii_hexdigit());
    has_version
        && !address.is_empty()
        && address
            .bytes()
            .all(|byte| is_name_character(byte) || byte == b':')
}

/// A query and a fragment have the same form.
fn is_query(text: &str) -> bool {
    is_made_of(text, |byte| {
        is_path_character(byte) || matches!(byte, b'/' | b'?')
    })
}

/// Whether a text has only allowed characters, and a percent sign only before two hexadecimal digits.
fn is_made_of(text: &str, is_allowed: impl Fn(u8) -> bool) -> bool {
    let mut bytes = text.bytes();
    while let Some(byte) = bytes.next() {
        let is_good = if byte == b'%' {
            let digits = [bytes.next(), bytes.next()];
            digits
                .iter()
                .all(|digit| digit.is_some_and(|digit| digit.is_ascii_hexdigit()))
        } else {
            is_allowed(byte)
        };
        if !is_good {
            return false;
        }
    }
    true
}

/// `pchar`, but for the escapes.
fn is_path_character(byte: u8) -> bool {
    is_name_character(byte) || matches!(byte, b':' | b'@')
}

/// `unreserved` and `sub-delims`.
fn is_name_character(byte: u8) -> bool {
    byte.is_ascii_alphanumeric()
        || matches!(byte, b'-' | b'.' | b'_' | b'~')
        || matches!(
            byte,
            b'!' | b'$' | b'&' | b'\'' | b'(' | b')' | b'*' | b'+' | b',' | b';' | b'='
        )
}

#[cfg(test)]
mod tests;
