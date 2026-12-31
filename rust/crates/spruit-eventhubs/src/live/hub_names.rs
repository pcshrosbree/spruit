//! The names that go to a hub: of its namespace, of the hub, of a consumer group and of a partition.
//!
//! They come from a program's settings, and each is checked before anything goes out. So none can change what an address means, and no
//! connection string gets as far as a server (decision 0059, points 4 and 5).

use std::fmt;
use std::hash::{BuildHasher, Hasher, RandomState};

use super::connect::Host;
use super::talk::Names;
use crate::question::PartitionQuestion;
use crate::setting::{SettingFault, check_consumer_group, check_host, check_hub, check_partition};

/// One partition of a hub, as one consumer group sees it.
#[derive(Clone)]
pub(crate) struct HubNames {
    /// The namespace's own host name.
    namespace: String,
    /// Another host to connect to in its place.
    connect_to: Option<String>,
    hub: String,
    group: String,
    partition: String,
}

/// Without the names: somebody can have put a secret there by mistake.
impl fmt::Debug for HubNames {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("HubNames").finish_non_exhaustive()
    }
}

impl HubNames {
    /// # Errors
    ///
    /// The first name that can't be right, by its text alone. It has nothing of that text.
    pub(crate) fn of(
        namespace: &str,
        connect_to: Option<&str>,
        hub: &str,
        group: &str,
        partition: &str,
    ) -> Result<Self, SettingFault> {
        check_host(namespace)?;
        connect_to.map_or(Ok(()), check_host)?;
        check_hub(hub)?;
        check_consumer_group(group)?;
        check_partition(partition)?;
        Ok(Self {
            namespace: namespace.to_owned(),
            connect_to: connect_to.map(str::to_owned),
            hub: hub.to_owned(),
            group: group.to_owned(),
            partition: partition.to_owned(),
        })
    }

    pub(super) fn namespace(&self) -> &str {
        &self.namespace
    }

    pub(super) fn connect_to(&self) -> Option<&str> {
        self.connect_to.as_deref()
    }

    /// What a question about this partition is about.
    pub(super) fn question(&self) -> PartitionQuestion<'_> {
        PartitionQuestion {
            hub: &self.hub,
            group: &self.group,
            partition: &self.partition,
        }
    }

    pub(crate) fn host(&self) -> Host {
        Host::of(self.namespace.clone(), self.connect_to.clone())
    }

    /// For one connection.
    pub(super) fn of_a_connection(&self) -> Names {
        Names {
            container: random_name(),
            host: self.namespace.clone(),
            audience: format!("amqp://{}/{}", self.namespace, self.hub),
        }
    }

    /// Where the hub has the events.
    pub(super) fn address(&self) -> String {
        let Self {
            hub,
            group,
            partition,
            ..
        } = self;
        format!("{hub}/ConsumerGroups/{group}/Partitions/{partition}")
    }
}

/// It says nothing of the computer or of the program, and differs from call to call, since each `RandomState` hashes in another way. Nothing
/// secret depends on it.
fn random_name() -> String {
    let number = || RandomState::new().build_hasher().finish();
    format!("{:016x}{:016x}", number(), number())
}
