//! Whether a setting of a read can be right, by its text alone (decision 0059, points 4 and 5).
//!
//! The text is the one that the program gave. What makes an address of it leaves out tabs and line breaks and resolves `..`, so it comes
//! after this. What may stand in a setting is named here, and everything else is refused: so no signature and no connection string passes.

/// What is wrong with a setting. It holds nothing of the text, and does not say where in it the fault is.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum SettingFault {
    /// The address does not begin with `https://`.
    Scheme,
    /// The address has no host, or one with a character that is not allowed. A user before the host is one too.
    Host,
    /// What stands behind the host and a colon is no port.
    Port,
    /// The address has no path that names a container, or a part of the path is empty or has a character that is not allowed.
    Path,
    /// The name is empty, or has a character that is not allowed.
    Name,
}

/// In capital letters too: an address means the same then.
const SCHEME: &str = "https://";

/// The address of a container. A slash at its end would leave an empty part, and so is refused.
pub(super) fn check_address(text: &str) -> Result<(), SettingFault> {
    let (scheme, rest) = text
        .split_at_checked(SCHEME.len())
        .ok_or(SettingFault::Scheme)?;
    if !scheme.eq_ignore_ascii_case(SCHEME) {
        return Err(SettingFault::Scheme);
    }
    let (server, path) = rest.split_once('/').ok_or(SettingFault::Path)?;
    let (host, port) = server
        .split_once(':')
        .map_or((server, None), |(host, port)| (host, Some(port)));
    check_host(host)?;
    if port.is_some_and(|port| !is_a_port(port)) {
        return Err(SettingFault::Port);
    }
    let is_a_part = |part: &str| has_only(part.strip_prefix('$').unwrap_or(part), is_of_a_name);
    if !path.split('/').all(is_a_part) {
        return Err(SettingFault::Path);
    }
    Ok(())
}

/// The host name of a namespace, or of another host to connect to. It has no port.
pub(super) fn check_host(text: &str) -> Result<(), SettingFault> {
    has_only(text, |c| is_of_a_name(c) || c == '.')
        .then_some(())
        .ok_or(SettingFault::Host)
}

/// The name of the namespace as it stands in the names of the files. It is not the namespace's host name, which has periods.
pub(super) fn check_namespace(text: &str) -> Result<(), SettingFault> {
    name_if(has_only(text, is_of_a_name))
}

pub(super) fn check_hub(text: &str) -> Result<(), SettingFault> {
    name_if(has_only(text, |c| {
        is_of_a_name(c) || matches!(c, '.' | '_')
    }))
}

pub(super) fn check_consumer_group(text: &str) -> Result<(), SettingFault> {
    if text == "$Default" {
        return Ok(());
    }
    check_hub(text)
}

/// The hub gives the ids of its partitions. No rule of Azure's says what one looks like, so it may be what a hub's name may be.
pub(super) fn check_partition(text: &str) -> Result<(), SettingFault> {
    check_hub(text)
}

fn name_if(is_right: bool) -> Result<(), SettingFault> {
    is_right.then_some(()).ok_or(SettingFault::Name)
}

/// A number alone would not do: with a plus in front, it is one too.
fn is_a_port(text: &str) -> bool {
    has_only(text, |c| c.is_ascii_digit()) && text.parse::<u16>().is_ok()
}

const fn is_of_a_name(c: char) -> bool {
    c.is_ascii_alphanumeric() || c == '-'
}

fn has_only(text: &str, is_allowed: impl Fn(char) -> bool) -> bool {
    !text.is_empty() && text.chars().all(is_allowed)
}
