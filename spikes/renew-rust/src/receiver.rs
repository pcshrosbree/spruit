//! One receiver link on fe2o3-amqp: connection, token exchange, link, deliveries and endings, each
//! recorded as it happens.
//!
//! The library has no callback for an arrival or for a link's ending. A task of its own therefore
//! waits in `recv` all the time, and stamps an arrival or an ending when that call returns. A
//! second task waits for the connection's ending.

use std::sync::{Arc, Mutex};
use std::time::Duration;

use fe2o3_amqp::connection::{ConnectionHandle, ConnectionStopReason, Error as ConnectionError};
use fe2o3_amqp::link::receiver::CreditMode;
use fe2o3_amqp::link::{LinkStateError, RecvError, SendError, SessionStopReason};
use fe2o3_amqp::sasl_profile::SaslProfile;
use fe2o3_amqp::session::SessionHandle;
use fe2o3_amqp::types::definitions::{
    Error as AmqpError, Fields, ReceiverSettleMode, SenderSettleMode,
};
use fe2o3_amqp::types::messaging::{Body, Source};
use fe2o3_amqp::types::primitives::{Symbol, Timestamp, Value as AmqpValue};
use fe2o3_amqp::{Connection, Receiver, Session};
use fe2o3_amqp_cbs::client::CbsClient;
use fe2o3_amqp_cbs::token::CbsToken;
use fe2o3_amqp_management::error::Error as ManagementError;
use serde_amqp::described::Described;
use serde_amqp::descriptor::Descriptor;
use serde_json::{Value, json};
use time::OffsetDateTime;
use tokio::io::{AsyncRead, AsyncWrite};
use tokio::net::TcpStream;
use tokio::sync::{oneshot, watch};
use tokio::task::JoinHandle;
use tokio_rustls::TlsConnector;
use tokio_rustls::rustls::crypto::aws_lc_rs;
use tokio_rustls::rustls::pki_types::ServerName;
use tokio_rustls::rustls::{ClientConfig, RootCertStore};

use crate::evidence::{Log, Stamp, condition, iso};
use crate::options::Options;
use crate::reason;
use crate::token::Source as TokenSource;

/// Deliveries allowed at a time, and how few may be left before more are granted.
pub const CREDIT: u32 = 100;
pub const REPLENISH_BELOW: u64 = 50;
/// The receiver's name in the log.
const NAME: &str = "receiver";
const FILTER_NAME: &str = "apache.org:selector-filter:string";
const FILTER_CODE: u64 = 0x0000_468C_0000_0004;
const EPOCH: &str = "com.microsoft:epoch";
const IDLE_TIMEOUT_MS: u32 = 60_000;
/// How long the peer has to answer the close, and how long a task has to finish after that.
const CLOSE_WAIT: Duration = Duration::from_secs(5);
const DISPOSE_WAIT: Duration = Duration::from_secs(7);
/// How long the run goes on observing after its window, so that an ending that came within the
/// window is recorded before the last look.
const LAST_LOOK_WAIT: Duration = Duration::from_secs(2);

#[derive(Default)]
struct State {
    delivered: u64,
    allowed: u64,
    link_ended: bool,
    connection_closed: bool,
    receive_errors: u32,
    observation_closed: bool,
    /// Whether an ending that isn't this program's own closing was recorded after the last look.
    late_ending: bool,
}

/// What the tasks share. Every record that reads or changes the state is stamped and written while
/// it is locked. So the log's order and its times agree, and an ending is never stamped before the
/// run's last look and then marked as after it.
struct Shared {
    log: Arc<Log>,
    state: Mutex<State>,
    ended: watch::Sender<bool>,
}

impl Shared {
    fn state(&self) -> std::sync::MutexGuard<'_, State> {
        self.state
            .lock()
            .expect("no task panics while it holds the state")
    }

    /// Records an arrival and says whether more credit is due.
    fn delivery(&self, decoded: bool) -> bool {
        let mut state = self.state();
        let at = Stamp::now();
        state.delivered += 1;
        let mut fields =
            json!({ "receiver": NAME, "delivered": state.delivered, "arrivalStamped": true });
        if !decoded {
            fields["decodeFailed"] = true.into();
        }
        self.log.record("delivery", at, fields);
        !state.observation_closed && state.allowed.saturating_sub(state.delivered) < REPLENISH_BELOW
    }

    /// Records a grant. The library sets the credit: `CREDIT` more from what it has seen so far.
    fn grant(&self) {
        let mut state = self.state();
        let before = state.allowed;
        state.allowed = state.delivered + u64::from(CREDIT);
        self.log.record("grant", Stamp::now(), json!({
            "receiver": NAME, "credit": CREDIT, "semantics": "absolute", "deliveredAtGrant": state.delivered,
            "allowedBefore": before, "allowedAfter": state.allowed, "delta": state.allowed - before,
        }));
    }

    /// Says that the grant just recorded was not sent.
    fn grant_failed(&self) {
        self.log
            .record("grant-failed", Stamp::now(), json!({ "receiver": NAME }));
    }

    /// Records an error of the receive call that leaves the link attached: no ending, and no arrival
    /// that can be counted.
    fn receive_error(&self, error: &RecvError) {
        let mut state = self.state();
        state.receive_errors += 1;
        self.log.record(
            "receive-error",
            Stamp::now(),
            json!({ "receiver": NAME, "exception": receive_variant(error) }),
        );
    }

    fn link_ended(&self, error: &RecvError) {
        let (peer, by_connection) = ending(error);
        let mut state = self.state();
        let at = Stamp::now();
        let mut fields = json!({
            "receiver": NAME, "condition": peer.map(known),
            "connectionClosed": by_connection || state.connection_closed, "exception": receive_variant(error),
        });
        add_reason(&mut fields, peer);
        fields["afterObservation"] = state.observation_closed.into();
        self.log.record("link-close", at, fields);
        state.link_ended = true;
        state.late_ending |= state.observation_closed && !is_own_closing(error);
        state.connection_closed |= by_connection;
        self.ended.send_replace(true);
    }

    /// Records the connection's end; `None` is a close that the peer did not answer in time.
    /// `own` says that this program had asked for the close.
    fn connection_ended(&self, result: Option<&Result<(), ConnectionError>>, own: bool) {
        let peer = match result {
            Some(Err(ConnectionError::RemoteClosedWithError(e))) => Some(e),
            _ => None,
        };
        let exception = match result {
            Some(result) => result.as_ref().err().map(variant),
            None => Some("CloseTimedOut".to_owned()),
        };
        let mut state = self.state();
        let at = Stamp::now();
        state.connection_closed = true;
        state.late_ending |= state.observation_closed && !is_own_close(own, result);
        let mut fields = json!({
            "receiver": NAME, "condition": peer.map(known), "exception": exception,
        });
        add_reason(&mut fields, peer);
        fields["afterObservation"] = state.observation_closed.into();
        self.log.record("connection-close", at, fields);
        self.ended.send_replace(true);
    }
}

fn known(error: &AmqpError) -> &'static str {
    // The condition's type gives its text only through its encoding.
    serde_amqp::to_vec(&error.condition)
        .and_then(|bytes| serde_amqp::from_slice::<Symbol>(&bytes))
        .map_or("other", |symbol| condition(symbol.as_str()))
}

/// The first word of a Rust error's debug form: its variant's name, and none of its text.
pub fn variant(error: &impl std::fmt::Debug) -> String {
    format!("{error:?}")
        .chars()
        .take_while(char::is_ascii_alphanumeric)
        .collect()
}

fn receive_variant(error: &RecvError) -> String {
    match error {
        RecvError::LinkStateError(state) => variant(state),
        other => variant(other),
    }
}

/// The hub's error for an ending, if it gave one, and whether the connection ended with it.
fn ending(error: &RecvError) -> (Option<&AmqpError>, bool) {
    let RecvError::LinkStateError(state) = error else {
        return (None, false);
    };
    match state {
        LinkStateError::RemoteDetachedWithError(e) | LinkStateError::RemoteClosedWithError(e) => {
            (Some(e), false)
        }
        LinkStateError::SessionStopped(SessionStopReason::RemoteEndedWithError(e)) => {
            (Some(e), false)
        }
        LinkStateError::SessionStopped(SessionStopReason::ConnectionStopped(stop)) => match stop {
            ConnectionStopReason::RemoteClosedWithError(e) => (Some(e), true),
            _ => (None, true),
        },
        _ => (None, false),
    }
}

/// Whether the connection's end is this program's own close: it had asked for one, and the peer had
/// not closed the connection itself by then. A close that isn't answered, or that ends in a broken
/// transport, can't be told from that.
fn is_own_close(own: bool, result: Option<&Result<(), ConnectionError>>) -> bool {
    own && !matches!(
        result,
        Some(Err(
            ConnectionError::RemoteClosed | ConnectionError::RemoteClosedWithError(_)
        ))
    )
}

/// Whether the link's end is what follows when this program closes the connection. Everything else
/// has another cause: the peer, or an error after which the library closes the link itself.
fn is_own_closing(error: &RecvError) -> bool {
    matches!(
        error,
        RecvError::LinkStateError(LinkStateError::SessionStopped(
            SessionStopReason::ConnectionStopped(ConnectionStopReason::Closed)
        ))
    )
}

/// Adds the reason that the peer's description gives, by kind and listed words only.
fn add_reason(fields: &mut Value, error: Option<&AmqpError>) {
    let (kind, words) = reason::of(error.and_then(|e| e.description.as_deref()));
    fields["reason"] = kind.into();
    fields["reasonWords"] = words.into();
}

/// An accepted token's expiry, or how the exchange failed.
pub type Put = Result<OffsetDateTime, &'static str>;

pub struct SpikeReceiver {
    shared: Arc<Shared>,
    cbs: CbsClient,
    tokens: TokenSource,
    audience: String,
    timeout: Duration,
    link: Option<(Receiver, String)>,
    receiving: Option<JoinHandle<()>>,
    close: Option<oneshot::Sender<()>>,
    watching: Option<JoinHandle<()>>,
    // Dropping a session handle ends the session, and the link with it.
    _sessions: [SessionHandle<()>; 2],
}

impl SpikeReceiver {
    /// Connects, puts the first token and attaches the link. The error is why the run is
    /// inconclusive.
    pub async fn open(
        o: &Options,
        tokens: TokenSource,
        log: Arc<Log>,
    ) -> Result<(Self, OffsetDateTime), String> {
        let failed = |what: &str| format!("the run could not go on: {what}");
        let step = Step(Mutex::new("TCP"));
        let bounded = tokio::time::timeout(o.timeout, async {
            let mut connection = connect(&o.namespace, &step).await.map_err(|e| failed(&e))?;
            step.set("session of $cbs");
            let mut cbs_session = Session::begin(&mut connection)
                .await
                .map_err(|e| failed(&variant(&e)))?;
            step.set("session of the receiver");
            let session = Session::begin(&mut connection)
                .await
                .map_err(|e| failed(&variant(&e)))?;
            step.set("$cbs link");
            let cbs = CbsClient::attach(&mut cbs_session)
                .await
                .map_err(|e| failed(&variant(&e)))?;
            Ok::<_, String>((connection, cbs_session, session, cbs))
        });
        let (connection, cbs_session, session, cbs) = bounded
            .await
            .map_err(|_| failed(&format!("{}: timeout", step.name())))??;
        let shared = Arc::new(Shared {
            log,
            state: Mutex::default(),
            ended: watch::Sender::new(false),
        });
        let (close, closing) = oneshot::channel();
        let watching = tokio::spawn(watch_connection(connection, closing, Arc::clone(&shared)));
        let mut receiver = Self {
            shared,
            cbs,
            tokens,
            audience: o.audience(),
            timeout: o.timeout,
            link: None,
            receiving: None,
            close: Some(close),
            watching: Some(watching),
            _sessions: [cbs_session, session],
        };
        match receiver.authorise_and_attach(o).await {
            Ok(expires) => Ok((receiver, expires)),
            Err(why) => {
                // Why it could not open says more than how it closed.
                let _ = receiver.dispose().await;
                Err(why)
            }
        }
    }

    async fn authorise_and_attach(&mut self, o: &Options) -> Result<OffsetDateTime, String> {
        let expires = self
            .put_token()
            .await
            .map_err(|status| format!("the first put-token was not accepted: {status}"))?;
        let path = o.entity_path();
        let filter = Described {
            descriptor: Descriptor::Code(FILTER_CODE),
            value: AmqpValue::String(o.filter.clone()),
        };
        let mut link = Receiver::builder()
            .name(format!(
                "spike-d-{:x}",
                OffsetDateTime::now_utc().unix_timestamp_nanos()
            ))
            .source(
                Source::builder()
                    .address(path.as_str())
                    .add_to_filter(FILTER_NAME, filter)
                    .build(),
            )
            .sender_settle_mode(SenderSettleMode::Settled)
            .receiver_settle_mode(ReceiverSettleMode::First)
            .credit_mode(CreditMode::Manual);
        if let Some(epoch) = o.epoch {
            let mut properties = Fields::new();
            properties.insert(Symbol::from(EPOCH), AmqpValue::Long(epoch));
            link = link.properties(properties);
        }
        let attached =
            tokio::time::timeout(self.timeout, link.attach(&mut self._sessions[1])).await;
        let link = attached
            .map_err(|_| "the link's opening was not answered in time".to_owned())?
            .map_err(|e| format!("the link was not opened: {}", variant(&e)))?;
        let mut fields = json!({ "receiver": NAME, "library": "fe2o3-amqp", "entity": path });
        if let Some(epoch) = o.epoch {
            fields["epoch"] = epoch.into();
        }
        self.shared.log.record("link-open", Stamp::now(), fields);
        self.link = Some((link, path));
        Ok(expires)
    }

    /// Grants the first credit and starts to receive.
    pub fn start(&mut self) {
        if let Some((link, _)) = self.link.take() {
            self.receiving = Some(tokio::spawn(receive(link, Arc::clone(&self.shared))));
        }
    }

    pub fn ended(&self) -> watch::Receiver<bool> {
        self.shared.ended.subscribe()
    }

    /// Asks for a token and puts it on the open connection's CBS link. The outcome is recorded,
    /// and nothing is closed or opened again.
    pub async fn put_token(&mut self) -> Put {
        let log = Arc::clone(&self.shared.log);
        let asked = Stamp::now();
        let deadline = tokio::time::Instant::now() + self.timeout;
        let token = match tokio::time::timeout_at(deadline, self.tokens.get(&self.audience)).await {
            Ok(Ok(token)) => token,
            failure => {
                let why = failure.map_or("timeout", |r| r.err().unwrap_or("none"));
                log.record(
                    "credential",
                    Stamp::now(),
                    json!({
                        "receiver": NAME, "condition": why, "requestedAt": iso(asked.utc),
                    }),
                );
                return Err("credential");
            }
        };
        log.record(
            "credential-wait",
            Stamp::now(),
            json!({ "receiver": NAME, "askedAt": iso(asked.utc) }),
        );
        let expires = iso(token.expires);
        let requested = Stamp::now();
        log.record(
            "cbs-request",
            requested,
            json!({
                "receiver": NAME, "tokenType": token.kind, "expiresAt": expires,
            }),
        );
        let put = CbsToken::new(
            token.value,
            token.kind,
            Timestamp::from(milliseconds(token.expires)),
        );
        let reply =
            tokio::time::timeout_at(deadline, self.cbs.put_token(self.audience.clone(), put)).await;
        let at = Stamp::now();
        let (status, code, why) = outcome(&reply);
        let mut fields = json!({
            "receiver": NAME, "status": status, "replied": matches!(status, "accepted" | "refused"),
        });
        if let Some(code) = code {
            fields["statusCode"] = code.into();
        }
        fields["condition"] = why.into();
        fields["requestedAt"] = iso(requested.utc).into();
        fields["expiresAt"] = expires.into();
        log.record("cbs-reply", at, fields);
        if status == "accepted" {
            Ok(token.expires)
        } else {
            Err(status)
        }
    }

    /// The run's last look: samples the state, and says whether the link or its connection had
    /// ended. It comes a while after the window, and this program closes nothing before it. So an
    /// ending recorded before it is real, whatever its cause. One recorded later is marked
    /// `afterObservation`, and `dispose` says whether it was the peer's.
    pub async fn close_observation(&self) -> bool {
        tokio::time::sleep(LAST_LOOK_WAIT).await;
        let mut state = self.shared.state();
        state.observation_closed = true;
        self.shared.log.record("connection-state", Stamp::now(), json!({
            "receiver": NAME, "connectionOpen": !state.connection_closed, "linkEnded": state.link_ended, "final": true,
        }));
        state.link_ended || state.connection_closed
    }

    /// Closes the connection and waits a short while for both tasks to record it. The error is why
    /// the run is inconclusive: a task that failed, an ending with another cause that was
    /// recorded after the last look, or errors that left the link open.
    pub async fn dispose(mut self) -> Result<(), String> {
        self.shared.state().observation_closed = true;
        if let Some(close) = self.close.take() {
            // The task may have ended with the connection already.
            let _ = close.send(());
        }
        let mut failed = false;
        for task in [self.watching.take(), self.receiving.take()]
            .into_iter()
            .flatten()
        {
            let abort = task.abort_handle();
            match tokio::time::timeout(DISPOSE_WAIT, task).await {
                Ok(joined) => failed |= joined.is_err(),
                Err(_) => {
                    abort.abort();
                    failed = true;
                }
            }
        }
        let state = self.shared.state();
        match state.receive_errors {
            _ if failed => Err("a task of the run failed or did not finish".into()),
            _ if state.late_ending => Err(
                "an ending that isn't this program's own closing was recorded after the last look"
                    .into(),
            ),
            0 => Ok(()),
            n => Err(format!(
                "the receive call failed {n} times without an ending of the link"
            )),
        }
    }
}

pub fn milliseconds(at: OffsetDateTime) -> i64 {
    at.unix_timestamp() * 1000
}

pub type Reply = Result<Result<(), ManagementError>, tokio::time::error::Elapsed>;

/// The exchange's status, the reply's status code, and what went wrong, in the words the log knows.
pub fn outcome(reply: &Reply) -> (&'static str, Option<u16>, Option<String>) {
    match reply {
        Err(_) => ("timeout", None, None),
        Ok(Ok(())) => ("accepted", None, None),
        Ok(Err(ManagementError::Status(e))) => ("refused", Some(e.code.0.get()), None),
        Ok(Err(ManagementError::Recv(e))) => (
            "transport",
            None,
            Some(
                ending(e)
                    .0
                    .map_or_else(|| variant(e), |e| known(e).to_owned()),
            ),
        ),
        Ok(Err(ManagementError::Send(e))) => ("transport", None, Some(send_condition(e))),
        Ok(Err(e)) => ("unknown", None, Some(variant(e))),
    }
}

fn send_condition(error: &SendError) -> String {
    match error {
        SendError::LinkStateError(
            LinkStateError::RemoteDetachedWithError(e) | LinkStateError::RemoteClosedWithError(e),
        ) => known(e).to_owned(),
        e => variant(e),
    }
}

/// The step that opening the connection has reached, so that a timeout can name it.
pub struct Step(Mutex<&'static str>);

impl Step {
    fn set(&self, name: &'static str) {
        *self.0.lock().expect("no holder panics") = name;
    }

    fn name(&self) -> &'static str {
        *self.0.lock().expect("no holder panics")
    }
}

/// Where the connection goes, and what guards it.
#[derive(Clone, Debug, PartialEq)]
struct Route {
    address: (String, u16),
    guard: Guard,
}

#[derive(Clone, Debug, PartialEq)]
enum Guard {
    /// TLS that trusts the public roots, and, against a test's peer, the certificate in this file too.
    Tls(Option<String>),
    /// No TLS: against a test's peer only.
    Plain,
}

/// The hub on port 5671. Only a test's peer, always on loopback, may be reached in the clear or with a
/// certificate of its own: `ca` alone changes nothing.
fn route(namespace: &str, peer: Option<&str>, ca: Option<String>) -> Result<Route, String> {
    let Some(port) = peer else {
        return Ok(Route {
            address: (namespace.to_owned(), 5671),
            guard: Guard::Tls(None),
        });
    };
    Ok(Route {
        address: ("127.0.0.1".to_owned(), port.parse().map_err(|_| "no port")?),
        guard: ca.map_or(Guard::Plain, |path| Guard::Tls(Some(path))),
    })
}

pub async fn connect(namespace: &str, step: &Step) -> Result<ConnectionHandle<()>, String> {
    #[cfg(feature = "test-harness")]
    let route = route(
        namespace,
        std::env::var("SPIKE_AMQP_TEST_PEER").ok().as_deref(),
        std::env::var("SPIKE_AMQP_TEST_CA").ok(),
    )?;
    #[cfg(not(feature = "test-harness"))]
    let route = route(namespace, None, None)?;
    let stream = tcp((&route.address.0, route.address.1)).await?;
    match route.guard {
        Guard::Tls(trusted) => over_tls(namespace, stream, trusted.as_deref(), step).await,
        Guard::Plain => over(namespace, stream, step).await,
    }
}

async fn tcp(address: (&str, u16)) -> Result<TcpStream, String> {
    TcpStream::connect(address)
        .await
        .map_err(|e| format!("TCP: {}", variant(&e.kind())))
}

async fn over(
    namespace: &str,
    stream: impl AsyncRead + AsyncWrite + std::fmt::Debug + Send + Unpin + 'static,
    step: &Step,
) -> Result<ConnectionHandle<()>, String> {
    step.set("AMQP");
    Connection::builder()
        .container_id(format!(
            "spike-{:x}",
            OffsetDateTime::now_utc().unix_timestamp_nanos()
        ))
        .hostname(namespace)
        .sasl_hostname(namespace)
        .sasl_profile(SaslProfile::Anonymous)
        .idle_time_out(IDLE_TIMEOUT_MS)
        .open_with_stream(stream)
        .await
        .map_err(|e| format!("AMQP: {}", variant(&e)))
}

/// TLS from the first byte, as port 5671 expects it: the library's own way for an `amqps` address is
/// to ask for TLS with an AMQP header in the clear, which that port doesn't answer. Trusts the public
/// roots, or, when a test names one, that certificate too.
async fn over_tls(
    namespace: &str,
    stream: TcpStream,
    trusted: Option<&str>,
    step: &Step,
) -> Result<ConnectionHandle<()>, String> {
    step.set("TLS");
    let mut roots = RootCertStore::empty();
    roots.extend(webpki_roots::TLS_SERVER_ROOTS.iter().cloned());
    if let Some(path) = trusted {
        use rustls_pki_types::pem::PemObject as _;
        let certificate = rustls_pki_types::CertificateDer::from_pem_file(path)
            .map_err(|_| "no test certificate")?;
        roots.add(certificate).map_err(|e| variant(&e))?;
    }
    let settings = ClientConfig::builder_with_provider(Arc::new(aws_lc_rs::default_provider()))
        .with_safe_default_protocol_versions()
        .map_err(|e| variant(&e))?
        .with_root_certificates(roots)
        .with_no_client_auth();
    let name =
        ServerName::try_from(namespace.to_owned()).map_err(|_| "the namespace is no name")?;
    let stream = TlsConnector::from(Arc::new(settings))
        .connect(name, stream)
        .await
        .map_err(|e| format!("TLS: {}", variant(&e.kind())))?;
    over(namespace, stream, step).await
}

/// Receives until the link ends, granting more credit as it is used. A message that the library
/// cannot decode still arrived, so it counts.
async fn receive(mut link: Receiver, shared: Arc<Shared>) {
    let mut more = true;
    loop {
        if more {
            shared.grant();
            // If this fails, the link has ended and `recv` says how.
            if link.set_credit(CREDIT).await.is_err() {
                shared.grant_failed();
            }
        }
        let result = link.recv::<Body<AmqpValue>>().await;
        #[cfg(feature = "test-harness")]
        if result.is_err() {
            delay_publishing("SPIKE_DELAY_LINK_MS").await;
        }
        more = match result {
            Ok(_) => shared.delivery(true),
            Err(RecvError::MessageDecode(_)) => shared.delivery(false),
            Err(error) if error.recovery().link_is_usable() => {
                shared.receive_error(&error);
                false
            }
            Err(error) if is_unclear(&error) => {
                shared.receive_error(&error);
                shared.ended.send_replace(true);
                return;
            }
            Err(error) => {
                shared.link_ended(&error);
                return;
            }
        };
    }
}

/// Errors after which the library itself does not know the link's state: no evidence of an ending.
fn is_unclear(error: &RecvError) -> bool {
    matches!(
        error,
        RecvError::LinkStateError(
            LinkStateError::IllegalState | LinkStateError::ExpectImmediateDetach
        )
    )
}

/// Holds an ending back between seeing and recording it, for the test of the last look.
#[cfg(feature = "test-harness")]
async fn delay_publishing(name: &str) {
    let delay = std::env::var(name).ok().and_then(|ms| ms.parse().ok());
    tokio::time::sleep(Duration::from_millis(delay.unwrap_or(0))).await;
}

async fn watch_connection(
    mut connection: ConnectionHandle<()>,
    close: oneshot::Receiver<()>,
    shared: Arc<Shared>,
) {
    let ended = tokio::select! {
        biased;
        result = connection.on_close() => Some(result),
        _ = close => None,
    };
    let own = ended.is_none();
    #[cfg(feature = "test-harness")]
    if !own {
        delay_publishing("SPIKE_DELAY_CONNECTION_MS").await;
    }
    let result = match ended {
        Some(result) => Some(result),
        None => tokio::time::timeout(CLOSE_WAIT, connection.close())
            .await
            .ok(),
    };
    shared.connection_ended(result.as_ref(), own);
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn without_a_test_peer_the_connection_is_the_live_one() {
        let live = Route {
            address: ("ns.example".to_owned(), 5671),
            guard: Guard::Tls(None),
        };
        for ca in [None, Some("/some/file".to_owned())] {
            assert_eq!(route("ns.example", None, ca), Ok(live.clone()));
        }
        let peer =
            |ca: Option<&str>| route("ns.example", Some("7"), ca.map(str::to_owned)).unwrap();
        assert_eq!(peer(None).address, ("127.0.0.1".to_owned(), 7));
        assert_eq!(peer(None).guard, Guard::Plain);
        assert_eq!(peer(Some("f")).address, ("127.0.0.1".to_owned(), 7));
        assert_eq!(peer(Some("f")).guard, Guard::Tls(Some("f".to_owned())));
        assert!(route("ns.example", Some("x"), None).is_err());
    }

    /// Only the outcome of closing the connection here is this program's own.
    #[test]
    fn an_ending_with_another_cause_is_not_our_closing() {
        let stopped = |reason| RecvError::LinkStateError(LinkStateError::SessionStopped(reason));
        let connection = |reason| stopped(SessionStopReason::ConnectionStopped(reason));
        assert!(is_own_closing(&connection(ConnectionStopReason::Closed)));
        for other in [
            stopped(SessionStopReason::Ended),
            stopped(SessionStopReason::RemoteEnded),
            connection(ConnectionStopReason::RemoteClosed),
            RecvError::LinkStateError(LinkStateError::RemoteDetached),
            RecvError::LinkStateError(LinkStateError::RemoteClosed),
            RecvError::DeliveryTagIsNone,
        ] {
            assert!(!is_own_closing(&other), "{other:?}");
        }
    }

    #[test]
    fn a_connection_that_the_peer_closed_is_not_our_close() {
        assert!(is_own_close(true, Some(&Ok(()))));
        assert!(is_own_close(true, None));
        assert!(!is_own_close(false, Some(&Ok(()))));
        assert!(!is_own_close(
            true,
            Some(&Err(ConnectionError::RemoteClosed))
        ));
    }
}
