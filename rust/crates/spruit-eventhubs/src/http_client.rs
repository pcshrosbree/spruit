//! How Spruit's own HTTP client is made, for storage and for a question to a hub.
//!
//! It sends each request once, unpacks nothing, and has no time limit: whoever sends a request has one. No token gets to another host by it, since it
//! follows no redirect and knows no proxy.

use reqwest::{Client, ClientBuilder, redirect};

/// What both have in common. Whoever makes one adds how it finds the address of a name.
pub(crate) fn common() -> ClientBuilder {
    let client = with_our_encryption(Client::builder())
        // A program can turn on any of these for all that use this HTTP client: by a Cargo feature, or by its environment.
        .no_gzip()
        .no_brotli()
        .no_zstd()
        .no_deflate()
        .no_hickory_dns()
        .no_proxy()
        .http1_only()
        // With it, the client would write down every byte of a connection in the program's log, the token too.
        .connection_verbose(false)
        // What would send a request again, or another one.
        .redirect(redirect::Policy::none())
        .retry(reqwest::retry::never());
    without_time_limit(client)
}

/// What Windows brings, also if the program has turned on `rustls` for this HTTP client (decision 0099, point 3).
#[cfg(windows)]
fn with_our_encryption(client: ClientBuilder) -> ClientBuilder {
    client.tls_backend_native()
}

/// `rustls`, also if the program has turned on what the system brings. The calculations are done by `aws-lc` (decision 0099, point 3), or by
/// another library if the program has installed one for its whole process.
#[cfg(not(windows))]
fn with_our_encryption(client: ClientBuilder) -> ClientBuilder {
    client.tls_backend_rustls()
}

/// On Linux, the HTTP client would let the system close a connection whose bytes nobody confirms.
#[cfg(target_os = "linux")]
fn without_time_limit(client: ClientBuilder) -> ClientBuilder {
    client.tcp_user_timeout(None)
}

#[cfg(not(target_os = "linux"))]
fn without_time_limit(client: ClientBuilder) -> ClientBuilder {
    client
}

#[cfg(test)]
pub(crate) mod tests;
