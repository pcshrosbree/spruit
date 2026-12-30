//! What `fuzz_envelopes_read` is made of: an event that can be changed, a second reading of the format's rules, and the way from the
//! fuzzer's bytes to an event.

pub mod event;
pub mod rules;
pub mod script;
