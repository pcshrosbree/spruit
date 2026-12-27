//! Finding the address of the storage account's name.
//!
//! The HTTP client's own lookup says only that connecting has failed. Spruit has to tell a name that is not found from the rest, since
//! only one that the hub has found before is tried again (decision 0085, point 11), and it counts as found also if connecting then
//! fails (decision 0093, point 4).

use std::error::Error;
use std::fmt;
use std::io;
use std::net::{SocketAddr, ToSocketAddrs};
use std::sync::Arc;

use reqwest::dns::{Addrs, Name, Resolve, Resolving};
use tokio::sync::Semaphore;
use tokio::task;

use crate::retry::StorageMemory;

/// So many threads at most wait for the system at once. A try that is given up leaves its lookup behind, since nothing can end that one.
/// Without a bound, a name server that is silent would take a thread with every try.
pub(super) const MOST_LOOKUPS: usize = 4;

/// The system has given no address. It does not say whether there is no such name or no name server has answered.
///
/// The system's own error goes no further: it can hold any text.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) struct NameNotFound;

impl fmt::Display for NameNotFound {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("the name was not found")
    }
}

impl Error for NameNotFound {}

impl NameNotFound {
    /// Whether it lies below this error.
    pub(super) fn is_below(error: &(dyn Error + 'static)) -> bool {
        let mut next = Some(error);
        while let Some(error) = next {
            if error.is::<Self>() {
                return true;
            }
            next = error.source();
        }
        false
    }
}

/// What asks the system. It may block its thread.
type Ask = dyn Fn(&str) -> io::Result<Vec<SocketAddr>> + Send + Sync;

/// Looks names up for one container.
#[derive(Clone)]
pub(super) struct Lookup {
    hub: Arc<StorageMemory>,
    room: Arc<Semaphore>,
    ask: Arc<Ask>,
}

impl Lookup {
    pub(super) fn of_the_system(hub: Arc<StorageMemory>) -> Self {
        // The HTTP client puts the right port in place of 0.
        Self::asking(hub, |name| Ok((name, 0).to_socket_addrs()?.collect()))
    }

    /// The tests answer in the place of the system: no test can make a real name server fail or hang.
    pub(super) fn asking(
        hub: Arc<StorageMemory>,
        ask: impl Fn(&str) -> io::Result<Vec<SocketAddr>> + Send + Sync + 'static,
    ) -> Self {
        Self {
            hub,
            room: Arc::new(Semaphore::new(MOST_LOOKUPS)),
            ask: Arc::new(ask),
        }
    }

    async fn addresses(self, name: String) -> Result<Vec<SocketAddr>, NoAddress> {
        // Nobody closes the semaphore. If all places are taken, the 30 seconds of the try go on.
        let place = self
            .room
            .acquire_owned()
            .await
            .map_err(|_| NoAddress::NotAsked)?;
        let answer = task::spawn_blocking(move || {
            // Given back when the system has answered, and not when the try is given up.
            let _place = place;
            let addresses = (self.ask)(&name)
                .ok()
                .filter(|addresses| !addresses.is_empty())
                .ok_or(NameNotFound)?;
            // Told here, since the try can have been given up by now. The name was found all the same.
            self.hub.name_was_found();
            Ok(addresses)
        });
        answer
            .await
            .map_err(|_| NoAddress::NotAsked)?
            .map_err(NoAddress::NotFound)
    }
}

/// Why a lookup has brought no address.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum NoAddress {
    NotFound(NameNotFound),
    /// The lookup has panicked, or the runtime has ended before it began. That says nothing about the name, so it counts as a failure to
    /// connect.
    NotAsked,
}

impl Resolve for Lookup {
    fn resolve(&self, name: Name) -> Resolving {
        let addresses = self.clone().addresses(name.as_str().to_owned());
        Box::pin(async move {
            match addresses.await {
                Ok(addresses) => Ok(Box::new(addresses.into_iter()) as Addrs),
                Err(NoAddress::NotFound(error)) => Err(error.into()),
                Err(NoAddress::NotAsked) => Err(io::Error::from(io::ErrorKind::Other).into()),
            }
        })
    }
}
