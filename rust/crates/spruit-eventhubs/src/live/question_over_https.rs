//! Asks a hub over HTTPS how far a partition goes (decision 0077, points 2, 7 and 8).
//!
//! A question is one request on a connection of its own. Nothing here sends a second one: who asks again is for the rule that asks (decision 0163,
//! point 3). It has no time limit of its own either.
//!
//! Whoever answers in the hub's place can send anything. So at most 64 KiB of a body are kept, and a longer one is refused. No error has a text of the
//! hub's or of the HTTP client's.

use std::sync::Arc;

use reqwest::dns::{Addrs, Name, Resolve, Resolving};
use reqwest::header::{AUTHORIZATION, HeaderValue};
use reqwest::{Client, ClientBuilder, Error, Response, Url};
use tokio::task::JoinSet;

use super::connect::lookup::Lookup;
use super::hub_names::HubNames;
use super::hub_question::{HubQuestion, NoRange};
use crate::http_client;
use crate::question::{self, PartitionRange};
use crate::retry::run::NotReady;
use crate::retry::steps::WhyNoToken;
use crate::storage::token_keeper::TokenKeeper;
use crate::threads::Threads;

/// So many lookups of one hub's name at most wait for the system at once. A question that is given up leaves its lookup behind.
const MOST_LOOKUPS: usize = 4;

/// The version is the one with which Microsoft shows the request. The time is for the hub: nobody here waits by it.
const QUERY: &str = "timeout=60&api-version=2015-01";

/// What a request has brought.
#[derive(Debug, PartialEq, Eq)]
pub(super) enum Heard {
    Said(Result<PartitionRange, NoRange>),
    /// The status 401.
    TokenRefused,
}

/// Asks about one partition. A clone is the same.
#[derive(Clone)]
pub(crate) struct QuestionOverHttps {
    way: Arc<Way>,
    /// Of these questions alone, so a hub that refuses them takes nothing from a read that goes on over AMQP.
    tokens: Arc<TokenKeeper>,
}

impl QuestionOverHttps {
    pub(crate) const fn new(way: Arc<Way>, tokens: Arc<TokenKeeper>) -> Self {
        Self { way, tokens }
    }

    async fn asks_once(self) -> Result<PartitionRange, NoRange> {
        let token = self.tokens.for_a_question().await.map_err(no_token)?;
        match self.way.sends(token.header().clone()).await {
            Heard::Said(said) => said,
            Heard::TokenRefused => {
                // The next question fetches another one.
                token.was_refused();
                Err(NoRange::RightRefused)
            }
        }
    }
}

impl HubQuestion for QuestionOverHttps {
    fn asks(&self) -> impl Future<Output = Result<PartitionRange, NoRange>> + Send + 'static {
        let mut question = JoinSet::new();
        question.spawn(self.clone().asks_once());
        // Whoever drops this drops the set, and that tells the task to end. Its connection closes once the runtime has carried that out.
        async move {
            let answer = question.join_next().await;
            // Our own code has panicked, or the runtime ends.
            answer.and_then(Result::ok).unwrap_or(Err(NoRange::Other))
        }
    }
}

fn no_token(why: NotReady) -> NoRange {
    match why {
        // No test shows either. The first is a mistake of ours. The second needs a limit, and a question sets none for its wait for a token.
        NotReady::NoToken(WhyNoToken::SpruitIsAtFault) | NotReady::TimeIsUp => NoRange::Other,
        NotReady::NoToken(_) => NoRange::NoToken,
        NotReady::StrategyPanicked(panic) => NoRange::StrategyPanicked(panic),
    }
}

/// The HTTP client for all questions to one hub. It reads the certificates that the machine trusts, if the system keeps them in files. So it is made
/// once.
#[derive(Clone)]
pub(crate) struct QuestionClient(
    /// `None` if none can be made, as when the system's encryption is not there.
    Option<Client>,
);

impl QuestionClient {
    pub(crate) fn of(names: &HubNames) -> Self {
        Self::with(names, Lookup::of_the_system())
    }

    pub(super) fn with(names: &HubNames, lookup: Lookup) -> Self {
        Self::made(names, lookup, |client| client)
    }

    /// `also` is for the tests: a root that only they know, or what must never be switched on.
    pub(super) fn made(
        names: &HubNames,
        lookup: Lookup,
        also: impl FnOnce(ClientBuilder) -> ClientBuilder,
    ) -> Self {
        let addresses = Addresses {
            lookup,
            threads: Threads::new(MOST_LOOKUPS),
            connect_to: names.connect_to().map(str::to_owned),
        };
        let client = http_client::common()
            .dns_resolver(addresses)
            // Each question has a connection of its own, which closes with it.
            .pool_max_idle_per_host(0);
        Self(also(client).build().ok())
    }
}

/// Where the questions about one partition go, and how.
pub(crate) struct Way {
    client: QuestionClient,
    /// `None` if the names make an address that means something else.
    url: Option<Url>,
    names: HubNames,
}

impl Way {
    pub(crate) fn to(client: QuestionClient, names: HubNames) -> Self {
        let origin = format!("https://{}", names.namespace());
        Self::with(client, names, &origin)
    }

    /// Takes `http` too: a server in a test has no certificate. Beside the tests, only `to` calls this.
    pub(super) fn with(client: QuestionClient, names: HubNames, origin: &str) -> Self {
        Self {
            client,
            url: address(origin, &names),
            names,
        }
    }

    /// Sends the request once.
    pub(super) async fn sends(&self, authorization: HeaderValue) -> Heard {
        let (Some(client), Some(url)) = (&self.client.0, self.url.clone()) else {
            return Heard::Said(Err(NoRange::Other));
        };
        let request = client.get(url).header(AUTHORIZATION, authorization);
        let answer = match request.send().await {
            Ok(answer) => answer,
            Err(error) => return Heard::Said(Err(why(&error))),
        };
        // Nobody reads the text of a failure, or waits for it.
        match answer.status().as_u16() {
            200 => Heard::Said(self.reads(answer).await),
            401 => Heard::TokenRefused,
            status => Heard::Said(Err(meaning(status))),
        }
    }

    async fn reads(&self, mut answer: Response) -> Result<PartitionRange, NoRange> {
        let mut body = Vec::new();
        while let Some(piece) = answer.chunk().await.map_err(|error| why(&error))? {
            if piece.len() > question::MOST_BYTES.saturating_sub(body.len()) {
                return Err(NoRange::NotValid);
            }
            // No test makes this fail.
            body.try_reserve(piece.len())
                .map_err(|_| NoRange::OutOfMemory)?;
            body.extend_from_slice(&piece);
        }
        question::read(&body, &self.names.question()).map_err(|_| NoRange::NotValid)
    }
}

/// `None` if the address would name something else than was written: `..` as a name leads to another path.
fn address(origin: &str, names: &HubNames) -> Option<Url> {
    let of = names.question();
    // Of all characters that a name can have, only this one has a meaning in an address.
    let group = of.group.replace('$', "%24");
    let path = format!(
        "/{}/consumergroups/{group}/partitions/{}",
        of.hub, of.partition
    );
    let url = Url::parse(&format!("{origin}{path}?{QUERY}")).ok()?;
    let is_there = url
        .origin()
        .ascii_serialization()
        .eq_ignore_ascii_case(origin);
    (is_there && url.path() == path).then_some(url)
}

/// What a status other than 200 and 401 means.
const fn meaning(status: u16) -> NoRange {
    match status {
        403 => NoRange::RightRefused,
        404 => NoRange::NotFound,
        429 | 503 => NoRange::TooBusy,
        500 => NoRange::FaultOfTheHub,
        // Another success doesn't bring what was asked for, and no redirect is followed.
        _ => NoRange::Other,
    }
}

/// Only the kind of the error counts. Its text can hold an address.
fn why(error: &Error) -> NoRange {
    if error.is_builder() {
        // No test shows it: the address and the header are sound by then.
        NoRange::Other
    } else if error.is_connect() {
        // The name, the connection or its encryption.
        NoRange::NoConnection
    } else {
        NoRange::BrokenOff
    }
}

/// Finds the address to connect to, for the HTTP client. The certificate has to be for the namespace's name all the same (decision 0101, point 12).
struct Addresses {
    lookup: Lookup,
    threads: Threads,
    connect_to: Option<String>,
}

impl Resolve for Addresses {
    fn resolve(&self, name: Name) -> Resolving {
        let (lookup, threads) = (self.lookup.clone(), self.threads.clone());
        let name = self
            .connect_to
            .clone()
            .unwrap_or_else(|| name.as_str().to_owned());
        Box::pin(async move {
            // The HTTP client puts the right port in place of 0.
            let addresses = lookup.addresses(&threads, &name, 0).await;
            let addresses =
                addresses.map_err(|_| std::io::Error::from(std::io::ErrorKind::Other))?;
            Ok(Box::new(addresses.into_iter()) as Addrs)
        })
    }
}
