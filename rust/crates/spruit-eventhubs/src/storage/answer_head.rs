//! What Spruit takes from the status and the headers of an answer.
//!
//! No text of the server goes any further: a code is one of a fixed list, an id is read as a number, and a wait is a time (decision 0072,
//! point 11).

use std::time::Duration;

use azure_core::Uuid;
use azure_core::time::{parse_rfc7231, to_rfc7231};
use reqwest::header::HeaderMap;

use crate::retry::RetryFailure;
use crate::retry::steps::TryFailure;

/// What an error can say of an answer.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct AnswerHead {
    pub(crate) status: u16,
    /// `None` too if Spruit does not know the code.
    pub(crate) code: Option<StorageCode>,
    /// The id that storage gave the request. `None` too if it is no GUID.
    pub(crate) request_id: Option<Uuid>,
}

impl AnswerHead {
    pub(super) fn of(status: u16, headers: &HeaderMap) -> Self {
        Self {
            status,
            code: only(headers, "x-ms-error-code").and_then(StorageCode::named),
            request_id: only(headers, "x-ms-request-id").and_then(guid),
        }
    }

    /// Why the try has failed, if another one can help. `since_1970` is the time now.
    pub(super) fn failure(&self, headers: &HeaderMap, since_1970: Duration) -> Option<TryFailure> {
        let why = match self.status {
            429 | 503 => RetryFailure::Busy,
            408 | 500 | 502 | 504 => RetryFailure::ServerError,
            _ => return None,
        };
        Some(TryFailure {
            why,
            http_status: Some(self.status),
            requested_wait: requested_wait(headers, since_1970),
        })
    }
}

/// Makes the codes and their names from one list.
macro_rules! storage_codes {
    ($($code:ident),+ $(,)?) => {
        /// The error codes of storage that Spruit knows, with Microsoft's names.
        #[derive(Debug, Clone, Copy, PartialEq, Eq)]
        pub(crate) enum StorageCode {
            $($code),+
        }

        impl StorageCode {
            #[cfg(test)]
            pub(super) const ALL: &[Self] = &[$(Self::$code),+];

            fn named(name: &str) -> Option<Self> {
                match name {
                    $(stringify!($code) => Some(Self::$code),)+
                    _ => None,
                }
            }
        }
    };
}

storage_codes![
    AccountIsDisabled,
    AuthenticationFailed,
    AuthorizationFailure,
    AuthorizationPermissionMismatch,
    BlobArchived,
    BlobBeingRehydrated,
    BlobNotFound,
    ContainerBeingDeleted,
    ContainerDisabled,
    ContainerNotFound,
    InsufficientAccountPermissions,
    InternalError,
    InvalidAuthenticationInfo,
    NoAuthenticationInformation,
    OperationTimedOut,
    ResourceNotFound,
    ServerBusy,
];

/// The value of a header that stands there once and is plain text.
pub(super) fn only<'headers>(headers: &'headers HeaderMap, name: &str) -> Option<&'headers str> {
    let mut values = headers.get_all(name).iter();
    let value = values.next()?;
    values.next().is_none().then(|| value.to_str().ok())?
}

/// Only in the form that storage writes, with four hyphens and nothing round it.
fn guid(text: &str) -> Option<Uuid> {
    const LENGTH: usize = 36;
    (text.len() == LENGTH)
        .then(|| Uuid::try_parse(text).ok())
        .flatten()
}

/// The longest waits that .NET can hold. A longer one counts as that long, so a strategy hears the same in both languages.
const MOST_SECONDS: u64 = 922_337_203_685;
const MOST_MILLISECONDS: u64 = 922_337_203_685_477;

/// How long storage asks to wait. The first header that makes sense counts. No time and a date that has passed ask for no wait.
fn requested_wait(headers: &HeaderMap, since_1970: Duration) -> Option<Duration> {
    let millis = |name| {
        Some(Duration::from_millis(number(
            only(headers, name)?,
            MOST_MILLISECONDS,
        )?))
    };
    let retry_after = only(headers, "retry-after");
    millis("retry-after-ms")
        .or_else(|| millis("x-ms-retry-after-ms"))
        .or_else(|| Some(Duration::from_secs(number(retry_after?, MOST_SECONDS)?)))
        .or_else(|| until(retry_after?, since_1970))
        .filter(|wait| !wait.is_zero())
}

/// A number of digits alone. A larger one than `most` counts as that.
fn number(text: &str, most: u64) -> Option<u64> {
    let is_number = !text.is_empty() && text.bytes().all(|byte| byte.is_ascii_digit());
    is_number.then(|| text.parse().map_or(most, |number: u64| number.min(most)))
}

/// The time until a date in the first of HTTP's three forms. The reader of dates takes some that are close to it, such as one with the
/// wrong day of the week. So the date has to come out as it went in.
fn until(text: &str, since_1970: Duration) -> Option<Duration> {
    let date = parse_rfc7231(text)
        .ok()
        .filter(|date| to_rfc7231(date) == text)?
        .unix_timestamp();
    // A date before 1970 has passed.
    let date = Duration::from_secs(u64::try_from(date).unwrap_or(0));
    Some(date.saturating_sub(since_1970))
}
