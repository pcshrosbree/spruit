//! The forms that a writer asks of a text (ENV-8). A reader checks none of them.
//!
//! Each function passes over its text a fixed number of times, and none calls itself.

pub(crate) mod characters;
mod ip_address;
pub(crate) mod media_type;
pub(crate) mod time;
pub(crate) mod uri;
