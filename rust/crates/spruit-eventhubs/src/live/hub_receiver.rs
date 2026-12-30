//! A receiver of a real hub.
//!
//! One task of Spruit's holds one connection with one receiver, from the first token to the last word. So signs of life go out and the token is
//! renewed while the program is away. The program's side and the task meet at a [`Desk`]: whatever comes waits there, and the hub sends only
//! what the program has asked for.
//!
//! To drop a receiver, or an opening, needs no runtime and waits for nobody: it tells the task, which has been running all along.

use std::collections::VecDeque;
use std::fmt;
use std::future::poll_fn;
use std::sync::Arc;

use tokio::io::{AsyncRead, AsyncWrite};
use tokio::runtime::Handle;

use super::connect::{Connector, Host};
use super::hub::{Ending, EndingKind, HubPartition, HubReceiver, Message, Place, Room};
use super::hub_names::HubNames;
use super::hub_tokens::HubTokens;
use super::progress::Progress;
use super::talk::event_link::Wanted;
use crate::retry::outermost::{Promise, Promised};
use desk::Desk;
use task::Task;

mod desk;
mod line;
mod renewal;
mod task;

pub(crate) use task::{LONGEST_FETCH, LONGEST_TRY};

/// Opens the connections of one hub.
///
/// It is a trait so that a test can put bytes in memory in place of a network. Faults of a connection can enter there too (decision 0118).
pub(crate) trait Dial: Clone + Send + Sync + 'static {
    type Bytes: AsyncRead + AsyncWrite + Send + Unpin;

    /// The other side has shown a certificate for the hub's name before this gives anything. `progress` hears of each step, and of the connection's
    /// number.
    fn dial(&self, progress: &Progress)
    -> impl Future<Output = Result<Self::Bytes, Ending>> + Send;
}

/// Over TCP and TLS.
#[derive(Clone)]
pub(crate) struct TlsDial {
    connector: Connector,
    host: Host,
}

impl TlsDial {
    pub(crate) fn new(connector: Connector, names: &HubNames) -> Self {
        Self {
            connector,
            host: names.host(),
        }
    }
}

impl Dial for TlsDial {
    type Bytes = super::connect::Stream;

    async fn dial(&self, progress: &Progress) -> Result<Self::Bytes, Ending> {
        let connection = self.connector.connect(&self.host, progress).await?;
        Ok(connection.bytes)
    }
}

/// One partition of a real hub.
#[derive(Clone)]
pub(crate) struct RealPartition<D> {
    dial: D,
    names: HubNames,
    tokens: HubTokens,
    room: Room,
}

impl<D> fmt::Debug for RealPartition<D> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("RealPartition")
            .field("room", &self.room)
            .finish_non_exhaustive()
    }
}

impl<D: Dial> RealPartition<D> {
    /// `tokens` are those of the hub. All its partitions share them.
    pub(crate) fn new(dial: D, names: HubNames, tokens: HubTokens, room: Room) -> Self {
        Self {
            dial,
            names,
            tokens,
            room,
        }
    }
}

impl<D: Dial> HubPartition for RealPartition<D> {
    type Receiver = RealReceiver;

    fn open(
        &self,
        place: Place,
    ) -> impl Future<Output = Result<Self::Receiver, Ending>> + Send + 'static {
        let Self {
            dial,
            names,
            tokens,
            room,
        } = self.clone();
        async move {
            let desk = Arc::new(Desk::default());
            let runtime = Handle::try_current()
                .map_err(|_| desk.progress().ending(EndingKind::NoRuntime, None))?;
            // From here on, a drop of this tells the task.
            let receiver = RealReceiver {
                desk: Arc::clone(&desk),
                room,
            };
            let task = Task {
                dial,
                names: names.of_a_connection(),
                wanted: Wanted {
                    address: names.address(),
                    place,
                },
                tokens,
                desk: Arc::clone(&desk),
            };
            let promise = Promised::new(TaskPromise(desk));
            // It ends by itself, soon after the receiver has gone.
            drop(runtime.spawn(promise.around(task.runs())));
            poll_fn(|context| receiver.desk.poll_opening(context)).await?;
            Ok(receiver)
        }
    }
}

/// Whoever waits at the desk hears of it if the task doesn't get to its end.
struct TaskPromise(Arc<Desk>);

impl TaskPromise {
    fn ends(&self, kind: EndingKind) {
        self.0.ends(self.0.progress().ending(kind, None));
    }
}

impl Promise for TaskPromise {
    fn was_lost(&mut self) {
        self.ends(EndingKind::ConnectionFailed);
    }

    fn was_at_fault(&mut self) {
        self.ends(EndingKind::SpruitIsAtFault);
    }
}

/// See the module.
#[derive(Debug)]
pub(crate) struct RealReceiver {
    desk: Arc<Desk>,
    room: Room,
}

impl HubReceiver for RealReceiver {
    async fn receive(&mut self, into: &mut VecDeque<Message>) -> Result<(), Ending> {
        let most = self.room.most_messages();
        poll_fn(|context| self.desk.poll_receive(context, into, most)).await
    }
}

impl Drop for RealReceiver {
    fn drop(&mut self) {
        self.desk.is_left();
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
pub(crate) mod tests;
