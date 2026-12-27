//! The command line. No error repeats a value.

use std::collections::HashMap;
use std::time::Duration;

const MAX_DURATION: Duration = Duration::from_secs(7 * 24 * 3600);
const MIN_LIMIT_MB: u64 = 1;
const MAX_LIMIT_MB: u64 = 4096;
const VALUES: &[&str] = &[
    "--library",
    "--mode",
    "--auth",
    "--namespace",
    "--hub",
    "--partition",
    "--group",
    "--epoch",
    "--from",
    "--timeout",
    "--sas-lifetime",
    "--renew-every",
    "--duration",
    "--expiry-grace",
    "--evidence-limit-mb",
];
const FLAGS: &[&str] = &["--no-renew", "--latest"];

#[derive(Debug)]
pub struct Options {
    pub auth: String,
    pub namespace: String,
    pub hub: String,
    pub partition: u32,
    pub group: String,
    pub epoch: Option<i64>,
    pub filter: String,
    pub timeout: Duration,
    pub sas_lifetime: Duration,
    pub renew: bool,
    pub renew_every: Duration,
    pub duration: Duration,
    pub expiry_grace: Duration,
    pub evidence_limit: usize,
}

impl Options {
    /// Parses the arguments after the program's name; `env` gives `SPRUIT_FQNS`.
    pub fn parse(args: &[String], env: impl Fn(&str) -> Option<String>) -> Result<Self, String> {
        let Some((command, rest)) = args.split_first() else {
            return Err("the command is receive".into());
        };
        if command != "receive" {
            return Err("the command is receive".into());
        }
        let (values, flags) = collect(rest)?;
        let get = |name: &str| values.get(name).cloned();
        let one_of = |name: &str, only: &str| match get(name) {
            Some(v) if v != only => Err(format!("{name} is {only}")),
            _ => Ok(()),
        };
        one_of("--library", "fe2o3-amqp")?;
        one_of("--mode", "renew")?;
        let auth = get("--auth").unwrap_or_default();
        if auth != "sas" && auth != "entra" {
            return Err("choose the sign-in with --auth sas or --auth entra".into());
        }
        let namespace = get("--namespace")
            .or_else(|| env("SPRUIT_FQNS"))
            .ok_or("--namespace or SPRUIT_FQNS is required")?;
        let hub = get("--hub").ok_or("--hub is required")?;
        let group = get("--group").unwrap_or_else(|| "$Default".into());
        if !entity_name(&namespace, 256) {
            return Err("--namespace needs a host name".into());
        }
        if !entity_name(&hub, 256) {
            return Err("--hub needs an event hub's name".into());
        }
        if group != "$Default" && !entity_name(&group, 50) {
            return Err("--group needs a consumer group's name".into());
        }
        let latest = flags.contains(&"--latest");
        let filter = match (number::<u64>(&values, "--from")?, latest) {
            (Some(_), true) => return Err("give --from or --latest, not both".into()),
            (Some(n), false) => format!("amqp.annotation.x-opt-sequence-number >= '{n}'"),
            (None, true) => "amqp.annotation.x-opt-offset > '@latest'".into(),
            (None, false) => "amqp.annotation.x-opt-offset > '-1'".into(),
        };
        let limit = number::<u64>(&values, "--evidence-limit-mb")?.unwrap_or(256);
        if !(MIN_LIMIT_MB..=MAX_LIMIT_MB).contains(&limit) {
            return Err("--evidence-limit-mb is from 1 to 4096".into());
        }
        let minutes = |m: u64| Duration::from_secs(m * 60);
        Ok(Self {
            auth,
            namespace,
            hub,
            partition: number(&values, "--partition")?.unwrap_or(0),
            group,
            epoch: number::<u32>(&values, "--epoch")?.map(i64::from),
            filter,
            timeout: duration(&values, "--timeout", minutes(1))?,
            sas_lifetime: duration(&values, "--sas-lifetime", minutes(60))?,
            renew: !flags.contains(&"--no-renew"),
            renew_every: duration(&values, "--renew-every", minutes(5))?,
            duration: duration(&values, "--duration", minutes(75))?,
            expiry_grace: duration(&values, "--expiry-grace", minutes(10))?,
            evidence_limit: (limit as usize) << 20,
        })
    }

    pub fn entity_path(&self) -> String {
        format!(
            "{}/ConsumerGroups/{}/Partitions/{}",
            self.hub, self.group, self.partition
        )
    }

    /// The CBS audience, and the resource a SAS token is signed for.
    pub fn audience(&self) -> String {
        format!("amqp://{}/{}", self.namespace, self.hub)
    }
}

type Collected<'a> = (HashMap<&'a str, String>, Vec<&'a str>);

fn collect(args: &[String]) -> Result<Collected<'_>, String> {
    let mut values = HashMap::new();
    let mut flags = Vec::new();
    let mut rest = args.iter().enumerate();
    while let Some((at, name)) = rest.next() {
        if FLAGS.contains(&name.as_str()) {
            flags.push(name.as_str());
        } else if VALUES.contains(&name.as_str()) {
            let (_, value) = rest.next().ok_or_else(|| format!("{name} needs a value"))?;
            if values.insert(name.as_str(), value.clone()).is_some() {
                return Err(format!("{name} is given twice"));
            }
        } else {
            return Err(format!("argument {} is not an option of this tool", at + 1));
        }
    }
    Ok((values, flags))
}

fn number<T: std::str::FromStr>(
    values: &HashMap<&str, String>,
    name: &str,
) -> Result<Option<T>, String> {
    values
        .get(name)
        .map(|v| {
            v.parse()
                .map_err(|_| format!("{name} needs a whole number"))
        })
        .transpose()
}

/// A duration such as 500ms, 30s, 10m or 2h.
fn duration(
    values: &HashMap<&str, String>,
    name: &str,
    fallback: Duration,
) -> Result<Duration, String> {
    let Some(text) = values.get(name) else {
        return Ok(fallback);
    };
    let digits = text.trim_end_matches(|c: char| c.is_ascii_alphabetic());
    let unit = match &text[digits.len()..] {
        "ms" => 1,
        "s" => 1_000,
        "m" => 60_000,
        "h" => 3_600_000,
        _ => {
            return Err(format!(
                "{name} needs a duration such as 500ms, 30s, 10m or 2h"
            ));
        }
    };
    let length = digits
        .parse::<u64>()
        .ok()
        .and_then(|n| n.checked_mul(unit))
        .map(Duration::from_millis)
        .ok_or_else(|| format!("{name} needs a duration such as 500ms, 30s, 10m or 2h"))?;
    if length.is_zero() || length > MAX_DURATION {
        return Err(format!(
            "{name} must be longer than zero and at most 7 days"
        ));
    }
    Ok(length)
}

/// Letters, digits, `.`, `-` and `_`, starting and ending with a letter or digit.
fn entity_name(text: &str, max: usize) -> bool {
    let edge = |c: Option<char>| c.is_some_and(|c| c.is_ascii_alphanumeric());
    text.len() <= max
        && edge(text.chars().next())
        && edge(text.chars().last())
        && text
            .chars()
            .all(|c| c.is_ascii_alphanumeric() || "._-".contains(c))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn parse(more: &[&str]) -> Result<Options, String> {
        let base = [
            "receive",
            "--auth",
            "sas",
            "--namespace",
            "ns.example",
            "--hub",
            "hub",
        ];
        let args: Vec<String> = base.iter().chain(more).map(|s| (*s).to_owned()).collect();
        Options::parse(&args, |_| None)
    }

    #[test]
    fn the_defaults_are_the_ones_on_the_page() {
        let o = parse(&[]).unwrap();
        assert_eq!(o.entity_path(), "hub/ConsumerGroups/$Default/Partitions/0");
        assert_eq!(o.audience(), "amqp://ns.example/hub");
        assert_eq!(o.filter, "amqp.annotation.x-opt-offset > '-1'");
        assert!(o.renew);
        let minutes = |m: u64| Duration::from_secs(m * 60);
        assert_eq!(o.renew_every, minutes(5));
        assert_eq!(o.timeout, minutes(1));
        assert_eq!(o.sas_lifetime, minutes(60));
        assert_eq!(o.duration, minutes(75));
        assert_eq!(o.expiry_grace, minutes(10));
        assert_eq!(o.evidence_limit, 256 << 20);
        assert_eq!(o.epoch, None);
    }

    #[test]
    fn the_filter_starts_at_a_number_or_after_the_last_event() {
        let from = parse(&["--from", "7"]).unwrap().filter;
        assert_eq!(from, "amqp.annotation.x-opt-sequence-number >= '7'");
        let latest = parse(&["--latest"]).unwrap().filter;
        assert_eq!(latest, "amqp.annotation.x-opt-offset > '@latest'");
    }

    #[test]
    fn durations_take_every_unit() {
        for (text, ms) in [
            ("4500ms", 4_500),
            ("30s", 30_000),
            ("10m", 600_000),
            ("2h", 7_200_000),
        ] {
            assert_eq!(
                parse(&["--duration", text]).unwrap().duration.as_millis(),
                ms
            );
        }
    }

    #[test]
    fn a_refused_value_is_not_repeated() {
        for args in [
            &["--duration", "secret"][..],
            &["--duration", "0s"],
            &["--duration", "8000h"],
            &["--group", "secret/"],
            &["--partition", "secret"],
            &["secret"],
            &["--library", "secret"],
            &["--evidence-limit-mb", "0"],
            &["--from", "1", "--latest"],
            &["--epoch"],
            &["--hub", "again"],
        ] {
            let error = parse(args).unwrap_err();
            assert!(!error.contains("secret"), "{error}");
        }
    }
}
