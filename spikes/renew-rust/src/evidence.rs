//! The run's log on standard output: one JSON object per line, in the form that
//! `README.md` describes.

use std::io::Write;
use std::sync::Mutex;
use std::time::Instant;

use serde_json::{Map, Value, json};
use time::OffsetDateTime;
use time::macros::format_description;

/// Room kept for the evidence-limit record, so that it always fits.
const RESERVE: usize = 512;

/// A moment, read where an event happens: the system clock, which token expiries are measured
/// against, and the monotonic clock, which orders events.
#[derive(Clone, Copy, Debug)]
pub struct Stamp {
    pub utc: OffsetDateTime,
    pub mono: Instant,
}

impl Stamp {
    pub fn now() -> Self {
        Self {
            utc: OffsetDateTime::now_utc(),
            mono: Instant::now(),
        }
    }
}

/// ISO 8601 with seven decimals and a zero offset.
pub fn iso(at: OffsetDateTime) -> String {
    let format = format_description!(
        "[year]-[month]-[day]T[hour]:[minute]:[second].[subsecond digits:7]+00:00"
    );
    at.to_offset(time::UtcOffset::UTC)
        .format(format)
        .expect("every component of the format is in an OffsetDateTime")
}

#[derive(Default)]
struct Counts {
    bytes: usize,
    records: u64,
    dropped: u64,
    limit_reached: bool,
    sealed: bool,
}

/// The evidence log. It is bounded: the record that would take it past `max_bytes` is replaced by
/// one `evidence-limit` record, and every later one is only counted.
pub struct Log {
    out: Mutex<(Box<dyn Write + Send>, Counts)>,
    start: Instant,
    pub max_bytes: usize,
}

impl Log {
    pub fn new(out: Box<dyn Write + Send>, max_bytes: usize) -> Self {
        Self {
            out: Mutex::new((out, Counts::default())),
            start: Instant::now(),
            max_bytes,
        }
    }

    /// Writes a line that is not evidence: `start` or `run`.
    pub fn line(&self, kind: &str, fields: Value) {
        let mut guard = self
            .out
            .lock()
            .expect("no writer panics while it holds the log");
        write_line(&mut guard.0, &object(kind, fields));
    }

    /// Records one event, unless the log is sealed or full.
    pub fn record(&self, event: &str, at: Stamp, fields: Value) {
        let text = self.evidence(event, at, fields);
        let mut guard = self
            .out
            .lock()
            .expect("no writer panics while it holds the log");
        let (out, counts) = &mut *guard;
        if counts.sealed {
            return;
        }
        if counts.limit_reached {
            counts.dropped += 1;
            return;
        }
        if counts.bytes + text.len() + 1 > self.max_bytes - RESERVE {
            counts.limit_reached = true;
            counts.dropped += 1;
            let limit = self.evidence(
                "evidence-limit",
                Stamp::now(),
                json!({ "maxBytes": self.max_bytes }),
            );
            write_line(out, &limit);
            return;
        }
        counts.bytes += text.len() + 1;
        counts.records += 1;
        write_line(out, &text);
    }

    /// Closes the log for the run line and returns the records written and dropped, and whether
    /// the log reached its limit.
    pub fn seal(&self) -> (u64, u64, bool) {
        let mut guard = self
            .out
            .lock()
            .expect("no writer panics while it holds the log");
        guard.1.sealed = true;
        (guard.1.records, guard.1.dropped, guard.1.limit_reached)
    }

    fn evidence(&self, event: &str, at: Stamp, fields: Value) -> String {
        let mono = at.mono.saturating_duration_since(self.start).as_micros();
        let mut head =
            json!({ "event": event, "utc": iso(at.utc), "mono": mono as u64, "clock": "utc+mono" });
        merge(&mut head, fields);
        object("evidence", head)
    }
}

fn object(kind: &str, fields: Value) -> String {
    let mut line = json!({ "kind": kind });
    merge(&mut line, fields);
    line.to_string()
}

fn merge(into: &mut Value, fields: Value) {
    if let (Value::Object(into), Value::Object(fields)) = (into, fields) {
        into.extend::<Map<String, Value>>(fields);
    }
}

fn write_line(out: &mut Box<dyn Write + Send>, text: &str) {
    // A log that cannot be written is no evidence: stop rather than go on unseen.
    writeln!(out, "{text}")
        .and_then(|()| out.flush())
        .expect("standard output takes the log");
}

/// The conditions that may reach the log; any other is written as `other`, because text from a
/// peer can echo a token.
const CONDITIONS: &[&str] = &[
    "amqp:internal-error",
    "amqp:not-found",
    "amqp:unauthorized-access",
    "amqp:decode-error",
    "amqp:resource-limit-exceeded",
    "amqp:not-allowed",
    "amqp:invalid-field",
    "amqp:not-implemented",
    "amqp:resource-locked",
    "amqp:precondition-failed",
    "amqp:resource-deleted",
    "amqp:illegal-state",
    "amqp:frame-size-too-small",
    "amqp:connection:forced",
    "amqp:connection:framing-error",
    "amqp:connection:redirect",
    "amqp:session:window-violation",
    "amqp:session:errant-link",
    "amqp:session:handle-in-use",
    "amqp:session:unattached-handle",
    "amqp:link:detach-forced",
    "amqp:link:transfer-limit-exceeded",
    "amqp:link:message-size-exceeded",
    "amqp:link:redirect",
    "amqp:link:stolen",
    "com.microsoft:server-busy",
    "com.microsoft:argument-error",
    "com.microsoft:argument-out-of-range",
    "com.microsoft:entity-disabled",
    "com.microsoft:timeout",
    "com.microsoft:operation-cancelled",
];

pub fn condition(text: &str) -> &'static str {
    CONDITIONS
        .iter()
        .find(|c| **c == text)
        .copied()
        .unwrap_or("other")
}

#[cfg(test)]
mod tests {
    use std::sync::Arc;

    use super::*;

    #[derive(Clone, Default)]
    struct Buffer(Arc<Mutex<Vec<u8>>>);

    impl Write for Buffer {
        fn write(&mut self, bytes: &[u8]) -> std::io::Result<usize> {
            self.0.lock().unwrap().extend_from_slice(bytes);
            Ok(bytes.len())
        }

        fn flush(&mut self) -> std::io::Result<()> {
            Ok(())
        }
    }

    fn lines(buffer: &Buffer) -> Vec<Value> {
        String::from_utf8(buffer.0.lock().unwrap().clone())
            .unwrap()
            .lines()
            .map(|l| serde_json::from_str(l).unwrap())
            .collect()
    }

    #[test]
    fn a_full_log_says_so_once_and_counts_the_rest() {
        let buffer = Buffer::default();
        let log = Log::new(Box::new(buffer.clone()), 1024);
        for _ in 0..20 {
            log.record("delivery", Stamp::now(), json!({ "receiver": "receiver" }));
        }
        let (records, dropped, limit) = log.seal();
        let events: Vec<_> = lines(&buffer)
            .iter()
            .map(|l| l["event"].as_str().unwrap().to_owned())
            .collect();
        assert!(limit);
        assert_eq!(records + dropped, 20);
        assert_eq!(events.iter().filter(|e| *e == "evidence-limit").count(), 1);
        assert_eq!(events.last().unwrap(), "evidence-limit");
        assert!(buffer.0.lock().unwrap().len() <= 1024);
    }

    #[test]
    fn nothing_is_recorded_after_the_seal() {
        let buffer = Buffer::default();
        let log = Log::new(Box::new(buffer.clone()), 1 << 20);
        log.seal();
        log.record("delivery", Stamp::now(), json!({}));
        assert!(lines(&buffer).is_empty());
    }

    #[test]
    fn an_unknown_condition_is_not_repeated() {
        assert_eq!(
            condition("amqp:link:detach-forced"),
            "amqp:link:detach-forced"
        );
        assert_eq!(condition("SharedAccessSignature sr=x"), "other");
    }
}
