//! The fields of an event's properties section.

/// The fields as the common view gives them (EVENT-10). A field that the event doesn't have is `None`.
///
/// There is no default, so whoever makes one has to name each field.
#[derive(Clone, Copy)]
pub(in crate::check) struct Fields<'e> {
    pub(in crate::check) message_id: Option<&'e str>,
    pub(in crate::check) user_id: Option<&'e [u8]>,
    pub(in crate::check) to: Option<&'e str>,
    pub(in crate::check) subject: Option<&'e str>,
    pub(in crate::check) reply_to: Option<&'e str>,
    pub(in crate::check) correlation_id: Option<&'e str>,
    pub(in crate::check) content_type: Option<&'e str>,
    pub(in crate::check) content_encoding: Option<&'e str>,
    /// In milliseconds since the beginning of 1970 in UTC.
    pub(in crate::check) absolute_expiry_time: Option<i64>,
    /// In milliseconds since the beginning of 1970 in UTC.
    pub(in crate::check) creation_time: Option<i64>,
    pub(in crate::check) group_id: Option<&'e str>,
    pub(in crate::check) group_sequence: Option<u32>,
    pub(in crate::check) reply_to_group_id: Option<&'e str>,
}
