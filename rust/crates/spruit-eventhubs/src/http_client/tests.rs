//! What the HTTP client writes to `log`. Microsoft's library and others write to `tracing`, and other tests look there.

use std::sync::{Mutex, PoisonError};

/// Everything that anybody in this process has written there, at the most detailed level.
struct Written(Mutex<String>);

static WRITTEN: Written = Written(Mutex::new(String::new()));

/// From now on, everything is kept.
pub(crate) fn keeps_the_log() {
    // Only this one is ever set, perhaps by another test.
    drop(log::set_logger(&WRITTEN));
    log::set_max_level(log::LevelFilter::Trace);
}

pub(crate) fn the_log() -> String {
    let text = WRITTEN.0.lock().unwrap_or_else(PoisonError::into_inner);
    text.clone()
}

impl log::Log for Written {
    fn enabled(&self, _: &log::Metadata<'_>) -> bool {
        true
    }

    fn log(&self, record: &log::Record<'_>) {
        let entry = format!("{} {}\n", record.target(), record.args());
        let mut text = self.0.lock().unwrap_or_else(PoisonError::into_inner);
        text.push_str(&entry);
    }

    fn flush(&self) {}
}
