//! Spike D's renewal run on `fe2o3-amqp`: opens one receiver link with a short-lived token, renews
//! the token on the open connection (or does not, as the control), and records what happens. It
//! writes the records that `README.md` describes, and draws no conclusion from them.

mod evidence;
mod options;
mod reason;
mod receiver;
mod token;

use std::process::ExitCode;
use std::sync::Arc;
use std::time::Duration;

use aws_lc_rs::digest;
use serde_json::json;
use time::OffsetDateTime;
use tokio::time::{Instant, sleep_until};

use evidence::{Log, Stamp, iso};
use options::Options;
use receiver::{CREDIT, REPLENISH_BELOW, SpikeReceiver};
use token::Source;

const USAGE_ERROR: u8 = 2;
const INCONCLUSIVE: u8 = 3;
/// How late a timer may wake a task before a renewal counts as too late.
const WAKING: Duration = Duration::from_millis(100);

#[tokio::main]
async fn main() -> ExitCode {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let env = |name: &str| std::env::var(name).ok();
    let parsed = Options::parse(&args, env)
        .and_then(|o| Source::from_env(&o.auth, o.sas_lifetime, env).map(|tokens| (o, tokens)));
    let (o, tokens) = match parsed {
        Ok(parsed) => parsed,
        Err(why) => {
            eprintln!("{why}");
            return ExitCode::from(USAGE_ERROR);
        }
    };
    let log = Arc::new(Log::new(Box::new(std::io::stdout()), o.evidence_limit));
    log.line("start", start_record(&o, &tokens));
    let why = run(&o, tokens, Arc::clone(&log)).await.err();
    let (records, dropped, limit_reached) = log.seal();
    let why = why.or_else(|| {
        limit_reached.then(|| {
            format!(
                "the evidence log reached its limit of {} bytes",
                log.max_bytes
            )
        })
    });
    let mut line =
        json!({ "result": if why.is_none() { "evidence recorded" } else { "inconclusive" } });
    if let Some(why) = &why {
        line["why"] = why.as_str().into();
    }
    line["evidenceRecords"] = records.into();
    line["evidenceDropped"] = dropped.into();
    log.line("run", line);
    if why.is_none() {
        ExitCode::SUCCESS
    } else {
        ExitCode::from(INCONCLUSIVE)
    }
}

/// Observes the link for the whole duration. An error is why the run is inconclusive.
async fn run(o: &Options, tokens: Source, log: Arc<Log>) -> Result<(), String> {
    let (mut receiver, first_expiry) = SpikeReceiver::open(o, tokens, Arc::clone(&log)).await?;
    let window = json!({ "window": if o.renew { "renewal" } else { "control" } });
    let end = Instant::now() + o.duration;
    let mut next_renewal = Instant::now() + o.renew_every;
    let mut renewing = o.renew;
    let mut ended = receiver.ended();
    log.record("window-start", Stamp::now(), window.clone());
    receiver.start();
    loop {
        tokio::select! {
            biased;
            _ = ended.wait_for(|ended| *ended) => break,
            () = sleep_until(end) => break,
            // A renewal starts only if its whole timeout fits, so none carries the window past its end.
            () = sleep_until(next_renewal), if renewing && next_renewal + o.timeout <= end => {}
        }
        // This task may have been woken late.
        if Instant::now() + o.timeout > end + WAKING {
            renewing = false;
            continue;
        }
        // After a token that is not accepted, the run goes on observing and puts no other.
        renewing = receiver.put_token().await.is_ok();
        next_renewal = Instant::now() + o.renew_every;
    }
    let at = Stamp::now();
    log.record("window-end", at, window);
    let link_ended = receiver.close_observation().await;
    receiver.dispose().await?;
    let needed = if o.renew {
        first_expiry
    } else {
        first_expiry + o.expiry_grace
    };
    if link_ended || at.utc > needed {
        return Ok(());
    }
    let grace = if o.renew { "" } else { " plus the grace" };
    Err(format!(
        "the window ended before the first token's expiry{grace}"
    ))
}

/// The run's settings. The namespace and the sign-in are written as digests only.
fn start_record(o: &Options, tokens: &Source) -> serde_json::Value {
    let mut settings = json!({
        "partition": o.partition.to_string(), "group": o.group, "epoch": o.epoch,
        "timeoutSeconds": o.timeout.as_secs_f64(),
        "deployment": short_digest(&o.namespace.to_lowercase()),
        "signIn": short_digest(&format!("{}\n{}", tokens.kind(), tokens.who())),
    });
    if tokens.kind() == "sas" {
        settings["sasLifetimeSeconds"] = o.sas_lifetime.as_secs_f64().into();
    }
    settings["renew"] = json!({
        "renewing": o.renew, "renewEverySeconds": o.renew_every.as_secs_f64(),
        "durationSeconds": o.duration.as_secs_f64(), "expiryGraceSeconds": o.expiry_grace.as_secs_f64(),
        "credit": CREDIT, "replenishBelow": REPLENISH_BELOW,
    });
    json!({
        "library": "fe2o3-amqp", "mode": "renew", "auth": tokens.kind(), "hub": o.hub, "filter": o.filter,
        "settings": settings, "started": iso(OffsetDateTime::now_utc()), "clock": "utc+mono",
        "utc": "the system clock, UTC, ISO 8601",
        "mono": "microseconds since the run started, by the monotonic clock",
        "evidenceLimitBytes": o.evidence_limit,
        "stamps": "the library has no callback for an arrival or an ending: each is stamped when the waiting receive call returns",
        "liveAssumptions": [
            "audience: amqp://NAMESPACE/HUB, the same for the SAS sr",
            "entra: type jwt, scope https://eventhubs.azure.net/.default",
            "sasl: ANONYMOUS",
            "expiry: links lose authorisation near the token's expiry; how is not assumed",
        ],
    })
}

/// The first 16 hex digits of the SHA-256.
fn short_digest(text: &str) -> String {
    let hash = digest::digest(&digest::SHA256, text.as_bytes());
    hash.as_ref()[..8]
        .iter()
        .map(|b| format!("{b:02x}"))
        .collect()
}
