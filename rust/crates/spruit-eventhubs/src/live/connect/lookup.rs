//! Finds the addresses of a host. The system is asked on a thread that may block.

use std::io;
use std::net::{SocketAddr, ToSocketAddrs};
use std::sync::Arc;

use crate::threads::Threads;

/// What asks the system. It may block its thread.
type Ask = dyn Fn(&str, u16) -> io::Result<Vec<SocketAddr>> + Send + Sync;

/// Why a lookup has brought no address. The system's own error goes no further: it can hold any text.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(in crate::live) enum NoAddress {
    /// The system doesn't say whether there is no such name or no name server has answered.
    NotFound,
    /// The lookup has panicked, or the runtime has ended before it began. That says nothing about the name.
    NotAsked,
}

#[derive(Clone)]
pub(in crate::live) struct Lookup {
    ask: Arc<Ask>,
}

impl Lookup {
    pub(in crate::live) fn of_the_system() -> Self {
        Self::asking(|name, port| Ok((name, port).to_socket_addrs()?.collect()))
    }

    /// The tests answer in the place of the system: no test can make a real name server fail or hang.
    pub(in crate::live) fn asking(
        ask: impl Fn(&str, u16) -> io::Result<Vec<SocketAddr>> + Send + Sync + 'static,
    ) -> Self {
        Self { ask: Arc::new(ask) }
    }

    /// At least one address.
    pub(in crate::live) async fn addresses(
        &self,
        threads: &Threads,
        name: &str,
        port: u16,
    ) -> Result<Vec<SocketAddr>, NoAddress> {
        let (ask, name) = (Arc::clone(&self.ask), name.to_owned());
        threads
            .run(move || ask(&name, port))
            .await
            .ok_or(NoAddress::NotAsked)?
            .ok()
            .filter(|addresses| !addresses.is_empty())
            .ok_or(NoAddress::NotFound)
    }
}
