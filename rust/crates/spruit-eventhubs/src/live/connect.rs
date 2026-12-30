//! Opens a connection to a hub: its name, TCP and TLS. It gives a stream of bytes, and knows nothing of AMQP or of tokens (decision 0101,
//! points 17 and 18).
//!
//! The certificate is checked for the namespace's name, wherever the connection goes, and nothing turns that off (decision 0101, points 12
//! and 13). Until that check is over, no data goes out. But whoever is asked for the host's address learns its
//! name, and the handshake tells the namespace's.
//!
//! To give a connection up is to drop its future or the connection. The socket closes at once then. It has no time limit of its own: whoever
//! opens a receiver has one for all of it.

use std::fmt;
use std::sync::atomic::{AtomicU64, Ordering};

use tokio::net::TcpStream;

use super::hub::{ConnectionNumber, Ending, EndingKind, Step};
use crate::threads::Threads;
use lookup::{Lookup, NoAddress};

mod lookup;
mod tls;

/// The port for AMQP over TLS.
const PORT: u16 = 5671;

/// So many threads of one connector at most are busy at once. An opening that is given up leaves its work behind, since nothing can end that.
/// Without a bound, a name server that is silent would take a thread with every try.
const MOST_THREADS: usize = 4;

/// Where a namespace is. Whoever makes one has checked that both names can be those of a host (decision 0059, point 4).
#[derive(Clone, PartialEq, Eq)]
pub(crate) struct Host {
    /// The namespace's own name. The certificate has to be for it.
    namespace: String,
    /// Another host to connect to in its place.
    connect_to: Option<String>,
    port: u16,
}

/// Without the names. They come from a program's settings, where somebody can have put a secret by mistake.
impl fmt::Debug for Host {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("Host")
            .field("port", &self.port)
            .finish_non_exhaustive()
    }
}

impl Host {
    pub(crate) fn of(namespace: String, connect_to: Option<String>) -> Self {
        Self {
            namespace,
            connect_to,
            port: PORT,
        }
    }
}

/// An open connection. Its other side has shown a certificate for the namespace's name that the machine trusts.
pub(crate) struct Connection {
    pub(crate) bytes: tls::Stream,
    pub(crate) number: ConnectionNumber,
}

/// Without the stream, which has the keys of the connection.
impl fmt::Debug for Connection {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("Connection")
            .field("number", &self.number)
            .finish_non_exhaustive()
    }
}

/// Opens the connections of one hub. Its clones share its threads.
#[derive(Clone)]
pub(crate) struct Connector {
    lookup: Lookup,
    threads: Threads,
    /// A root that only this test knows.
    #[cfg(test)]
    root: Option<Vec<u8>>,
}

impl Connector {
    pub(crate) fn new() -> Self {
        Self {
            lookup: Lookup::of_the_system(),
            threads: Threads::new(MOST_THREADS),
            #[cfg(test)]
            root: None,
        }
    }

    /// The ending says at which step it failed, and has nothing of the system's own error: that can hold any text.
    pub(crate) async fn connect(&self, host: &Host) -> Result<Connection, Ending> {
        let name = host.connect_to.as_ref().unwrap_or(&host.namespace);
        let addresses = self
            .lookup
            .addresses(&self.threads, name, host.port)
            .await
            .map_err(|error| match error {
                NoAddress::NotFound => ending(EndingKind::NotFound, Step::FindingTheName, None),
                NoAddress::NotAsked => failed(Step::FindingTheName, None),
            })?;
        // One after the other, until one connects.
        let socket = TcpStream::connect(addresses.as_slice())
            .await
            .map_err(|_| failed(Step::Connecting, None))?;
        let number = next_number();
        // A command is small, and somebody waits for the answer to it.
        socket
            .set_nodelay(true)
            .map_err(|_| failed(Step::Connecting, Some(number)))?;
        let not_secured = || failed(Step::SecuringTheConnection, Some(number));
        #[cfg(test)]
        let root = self.root.clone();
        // Made anew each time, so a root that somebody has installed since counts.
        let settings = self
            .threads
            .run(|| {
                tls::settings(
                    #[cfg(test)]
                    root,
                )
            })
            .await
            .ok_or_else(not_secured)?
            .map_err(|tls::NotSecured| not_secured())?;
        let bytes = tls::secured(socket, &host.namespace, settings)
            .await
            .map_err(|tls::NotSecured| not_secured())?;
        Ok(Connection { bytes, number })
    }
}

fn next_number() -> ConnectionNumber {
    static LAST: AtomicU64 = AtomicU64::new(0);
    // No program lives long enough for it to go round.
    ConnectionNumber(LAST.fetch_add(1, Ordering::Relaxed).wrapping_add(1))
}

fn failed(step: Step, connection: Option<ConnectionNumber>) -> Ending {
    ending(EndingKind::ConnectionFailed, step, connection)
}

fn ending(kind: EndingKind, step: Step, connection: Option<ConnectionNumber>) -> Ending {
    Ending {
        kind,
        step,
        condition: None,
        connection,
    }
}

#[cfg(test)]
#[allow(
    clippy::unwrap_used,
    clippy::expect_used,
    clippy::panic,
    clippy::indexing_slicing,
    clippy::arithmetic_side_effects,
    reason = "a test reports failure by panicking"
)]
mod tests;
