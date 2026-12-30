//! TLS over a connection to a hub, as for storage (decision 0159): what Windows brings on Windows, and `rustls` elsewhere.
//!
//! TLS 1.2 is the oldest version. No certificate of ours goes out, no data before the handshake is over, and nobody writes the connection's
//! keys down.

use tokio::net::TcpStream;

/// The handshake has failed, or the machine doesn't trust the certificate, or it is for another name. The library's own error goes no further:
/// what the other side sent can stand in it.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) struct NotSecured;

#[cfg(not(windows))]
pub(crate) type Stream = tokio_rustls::client::TlsStream<TcpStream>;

#[cfg(windows)]
pub(crate) type Stream = tokio_native_tls::TlsStream<TcpStream>;

#[cfg(not(windows))]
pub(super) type Settings = rustls::ClientConfig;

#[cfg(windows)]
pub(super) type Settings = native_tls::TlsConnector;

/// It can read the machine's certificates from the disk, and so may block.
///
/// The encryption is that of the library which is set for the process, or `aws-lc` (decision 0159).
#[cfg(not(windows))]
pub(super) fn settings(#[cfg(test)] root: Option<Vec<u8>>) -> Result<Settings, NotSecured> {
    use std::sync::Arc;

    use rustls::crypto::{CryptoProvider, aws_lc_rs};
    use rustls::version::{TLS12, TLS13};
    use rustls_platform_verifier::Verifier;

    let library = CryptoProvider::get_default()
        .map_or_else(|| Arc::new(aws_lc_rs::default_provider()), Arc::clone);
    let check = Verifier::new(Arc::clone(&library)).map_err(|_| NotSecured)?;
    #[cfg(test)]
    let check = match root {
        None => check,
        Some(root) => Verifier::new_with_extra_roots([root.into()], Arc::clone(&library))
            .map_err(|_| NotSecured)?,
    };
    Ok(rustls::ClientConfig::builder_with_provider(library)
        .with_protocol_versions(&[&TLS13, &TLS12])
        .map_err(|_| NotSecured)?
        // The method's name is a warning: this check is the only one. It is the machine's own.
        .dangerous()
        .with_custom_certificate_verifier(Arc::new(check))
        .with_no_client_auth())
}

#[cfg(windows)]
pub(super) fn settings(#[cfg(test)] root: Option<Vec<u8>>) -> Result<Settings, NotSecured> {
    let mut settings = native_tls::TlsConnector::builder();
    settings.min_protocol_version(Some(native_tls::Protocol::Tlsv12));
    #[cfg(test)]
    if let Some(root) = root {
        settings.add_root_certificate(
            native_tls::Certificate::from_der(&root).map_err(|_| NotSecured)?,
        );
    }
    settings.build().map_err(|_| NotSecured)
}

/// The connection, once the other side has shown a certificate for `name` that the machine trusts.
#[cfg(not(windows))]
pub(super) async fn secured(
    socket: TcpStream,
    name: &str,
    settings: Settings,
) -> Result<Stream, NotSecured> {
    let name = rustls::pki_types::ServerName::try_from(name)
        .map_err(|_| NotSecured)?
        .to_owned();
    tokio_rustls::TlsConnector::from(std::sync::Arc::new(settings))
        .connect(name, socket)
        .await
        .map_err(|_| NotSecured)
}

/// The connection, once the other side has shown a certificate for `name` that the machine trusts.
#[cfg(windows)]
pub(super) async fn secured(
    socket: TcpStream,
    name: &str,
    settings: Settings,
) -> Result<Stream, NotSecured> {
    tokio_native_tls::TlsConnector::from(settings)
        .connect(name, socket)
        .await
        .map_err(|_| NotSecured)
}

#[cfg(all(test, not(windows)))]
mod tests {
    use super::settings;

    #[test]
    fn nothing_goes_out_early_and_no_keys_are_written_down() {
        let settings = settings(None).unwrap();
        assert!(!settings.enable_early_data);
        assert!(settings.alpn_protocols.is_empty());
        assert!(!settings.key_log.will_log("CLIENT_TRAFFIC_SECRET_0"));
        assert!(!settings.client_auth_cert_resolver.has_certs());
        assert!(settings.enable_sni);
    }
}
