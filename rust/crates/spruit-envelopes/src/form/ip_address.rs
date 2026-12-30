//! IPv6 addresses, by the grammar of RFC 3986, section 3.2.2.

/// How many groups of 16 bits an address has.
const GROUPS: usize = 8;

/// How many of these groups an IPv4 address at the end stands for.
const GROUPS_OF_VERSION_4: usize = 2;

/// Whether a text is an `IPv6address`.
pub(crate) fn is_version_6(text: &str) -> bool {
    match text.split_once("::") {
        None => groups(text, true) == Some(GROUPS),
        // The two colons stand for one group at least. A second pair of them leaves an empty group in what is behind.
        Some((before, behind)) => groups(before, false)
            .zip(groups(behind, true))
            .is_some_and(|(before, behind)| before.saturating_add(behind) < GROUPS),
    }
}

/// How many groups a text stands for, with a colon between each two. An empty text has none. `None` if one doesn't have its form.
fn groups(text: &str, can_end_in_version_4: bool) -> Option<usize> {
    if text.is_empty() {
        return Some(0);
    }
    let mut pieces = text.split(':');
    let last = pieces.next_back()?;
    let of_last = if is_group(last) {
        1
    } else if can_end_in_version_4 && is_version_4(last) {
        GROUPS_OF_VERSION_4
    } else {
        return None;
    };
    pieces.try_fold(of_last, |count, piece| {
        is_group(piece).then_some(count.saturating_add(1))
    })
}

/// `h16`: one to four hexadecimal digits.
fn is_group(text: &str) -> bool {
    (1..=4).contains(&text.len()) && text.bytes().all(|byte| byte.is_ascii_hexdigit())
}

/// `IPv4address`: four numbers with a dot between each two.
fn is_version_4(text: &str) -> bool {
    let mut numbers = text.split('.');
    let has_four = numbers
        .by_ref()
        .take(4)
        .filter(|text| is_octet(text))
        .count()
        == 4;
    has_four && numbers.next().is_none()
}

/// `dec-octet`: a number from 0 to 255 without leading zeros.
fn is_octet(text: &str) -> bool {
    matches!(
        text.as_bytes(),
        [b'0'..=b'9']
            | [b'1'..=b'9', b'0'..=b'9']
            | [b'1', b'0'..=b'9', b'0'..=b'9']
            | [b'2', b'0'..=b'4', b'0'..=b'9']
            | [b'2', b'5', b'0'..=b'5']
    )
}

#[cfg(test)]
mod tests;
