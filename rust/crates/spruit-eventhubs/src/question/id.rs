//! The `id` of an answer, which names the partition that it is about.

use super::PartitionQuestion;

/// Whether the `id` has the form that Microsoft shows and names this partition. No parser for addresses sees it, since one could
/// change a name before it is compared.
pub(super) fn is_about(id: &str, question: &PartitionQuestion<'_>) -> bool {
    let path = id.split_once('?').map_or(id, |(path, _)| path);
    let Some((scheme, rest)) = path.split_once("://") else {
        return false;
    };
    let mut parts = rest.split('/');
    let six: [Option<&str>; 6] = std::array::from_fn(|_| parts.next());
    let [
        Some(host),
        Some(hub),
        Some("consumergroups"),
        Some(group),
        Some("partitions"),
        Some(partition),
    ] = six
    else {
        return false;
    };
    let is_whole = [scheme, host, hub, group, partition]
        .iter()
        .all(|part| !part.is_empty() && !part.contains(['/', '#']));
    is_whole
        && parts.next().is_none()
        && !scheme.contains(':')
        && decoded(hub).is_some_and(|hub| hub.eq_ignore_ascii_case(question.hub))
        && decoded(group).is_some_and(|group| group.eq_ignore_ascii_case(question.group))
        && decoded(partition).is_some_and(|partition| partition == question.partition)
}

/// The name with its percent-encoding undone once. `None` if that is not UTF-8.
fn decoded(name: &str) -> Option<String> {
    let mut bytes = Vec::with_capacity(name.len());
    let mut rest = name.as_bytes();
    while let [first, behind @ ..] = rest {
        rest = behind;
        // A `%` that no two digits follow stands for itself.
        let encoded = match (first, behind) {
            (b'%', [high, low, after @ ..]) => {
                digit(*high).zip(digit(*low)).map(|pair| (pair, after))
            }
            _ => None,
        };
        if let Some(((high, low), after)) = encoded {
            bytes.push((high << 4) | low);
            rest = after;
        } else {
            bytes.push(*first);
        }
    }
    String::from_utf8(bytes).ok()
}

/// The value of a hexadecimal digit, below 16.
fn digit(character: u8) -> Option<u8> {
    let value = char::from(character).to_digit(16)?;
    u8::try_from(value).ok()
}
