//! Connections to a server in the test, with certificates that are made in the run. Their keys never leave the memory.

use std::collections::VecDeque;
use std::io;
use std::net::SocketAddr;
use std::num::NonZeroUsize;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::{Arc, mpsc};
use std::time::{Duration, SystemTime};

use rcgen::{
    BasicConstraints, Certificate, CertificateParams, DnType, ExtendedKeyUsagePurpose, IsCa,
    Issuer, KeyPair, KeyUsagePurpose,
};
use rustls::pki_types::PrivatePkcs8KeyDer;
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::TcpStream;
use tokio::sync::Notify;
use tokio::task::JoinHandle;
use tokio_rustls::TlsAcceptor;

use super::lookup::Lookup;
use super::{Connection, Connector, Host};
use crate::live::hub::{Ending, EndingKind, HubPartition, HubReceiver, Place, Room, Step};
use crate::live::hub_names::HubNames;
use crate::live::hub_receiver::{RealPartition, TlsDial};
use crate::live::progress::Progress;
use crate::live::tests::speaking_hub::{self, SpeakingHub};
use crate::live::tests::stand_in::{HandsOver, StandIn};
use crate::storage::tests::own_callers::{OwnCallers, is_a_stranger};
use crate::storage::tests::server::RefusingPort;

const NAMESPACE: &str = "namespace.example";
const GATEWAY: &str = "gateway.example";
/// Stands in what the other side says and shows, and may come out nowhere.
const SECRET: &str = "made-up-secret";

/// What a test waits for comes at once, or a fault keeps it from coming. Then the test fails here, and doesn't hang.
pub(in crate::live) async fn soon<T>(what: &str, waits: impl Future<Output = T>) -> T {
    tokio::time::timeout(Duration::from_secs(60), waits)
        .await
        .unwrap_or_else(|_| panic!("still waiting for {what}"))
}

/// Whoever signs certificates in a test.
pub(in crate::live) struct Root {
    pub(in crate::live) certificate: Certificate,
    issuer: Issuer<'static, KeyPair>,
}

/// So many hours before now and after now, as `rcgen` wants it.
fn valid(params: &mut CertificateParams, from: i64, to: i64) {
    #[expect(
        clippy::disallowed_methods,
        reason = "the check of a certificate goes by the machine's own clock"
    )]
    let now = SystemTime::now();
    let at = |hours: i64| {
        let distance = Duration::from_secs(hours.unsigned_abs() * 3600);
        if hours < 0 {
            now - distance
        } else {
            now + distance
        }
    };
    params.not_before = at(from).into();
    params.not_after = at(to).into();
}

impl Root {
    pub(in crate::live) fn new() -> Self {
        Self::named("A root of Spruit's tests")
    }

    fn named(name: &str) -> Self {
        let mut params = CertificateParams::new(vec![]).unwrap();
        params.is_ca = IsCa::Ca(BasicConstraints::Unconstrained);
        params.key_usages = vec![KeyUsagePurpose::KeyCertSign, KeyUsagePurpose::CrlSign];
        params.distinguished_name.push(DnType::CommonName, name);
        valid(&mut params, -1, 48);
        let key = KeyPair::generate().unwrap();
        let certificate = params.self_signed(&key).unwrap();
        Self {
            certificate,
            issuer: Issuer::new(params, key),
        }
    }

    /// A server with a certificate for `name`, valid between these hours.
    pub(in crate::live) fn server(&self, name: &str, from: i64, to: i64) -> TlsAcceptor {
        let mut params = CertificateParams::new(vec![name.to_owned()]).unwrap();
        params.distinguished_name.push(DnType::CommonName, name);
        params
            .distinguished_name
            .push(DnType::OrganizationName, SECRET);
        params.key_usages = vec![KeyUsagePurpose::DigitalSignature];
        params.extended_key_usages = vec![ExtendedKeyUsagePurpose::ServerAuth];
        params.use_authority_key_identifier_extension = true;
        valid(&mut params, from, to);
        let key = KeyPair::generate().unwrap();
        let certificate = params.signed_by(&key, &self.issuer).unwrap();
        let library = Arc::new(rustls::crypto::aws_lc_rs::default_provider());
        let settings = rustls::ServerConfig::builder_with_provider(library)
            .with_safe_default_protocol_versions()
            .unwrap()
            .with_no_client_auth()
            .with_single_cert(
                vec![certificate.der().clone()],
                PrivatePkcs8KeyDer::from(key.serialize_der()).into(),
            )
            .unwrap();
        TlsAcceptor::from(Arc::new(settings))
    }
}

/// What a server has seen of one connection.
#[derive(Debug, PartialEq, Eq)]
pub(in crate::live) enum Seen {
    /// The end, before any byte.
    Nothing,
    /// The handshake began and failed.
    BrokenOff {
        /// The client said that it was its own wish.
        with_an_alert: bool,
    },
    /// The server's side of the handshake went well.
    Secured {
        /// The name that the client asked for in the handshake.
        asked_for: String,
        /// The bytes that came out of TLS until the end of the connection.
        bytes: Vec<u8>,
    },
}

/// A port of this machine, and what a server with TLS sees there of its first connection. The server speaks at once.
pub(in crate::live) async fn serves(acceptor: TlsAcceptor) -> (SocketAddr, JoinHandle<Seen>) {
    serves_behind(acceptor, b"").await
}

/// The same, but the server speaks only if it has heard something that ends so.
pub(in crate::live) async fn serves_behind(
    acceptor: TlsAcceptor,
    end: &'static [u8],
) -> (SocketAddr, JoinHandle<Seen>) {
    let listener = OwnCallers::new().await;
    let address = listener.address();
    let seen = tokio::spawn(async move {
        let socket = listener.next().await;
        if socket.peek(&mut [0]).await.unwrap() == 0 {
            return Seen::Nothing;
        }
        let mut stream = match acceptor.accept(socket).await {
            Ok(stream) => stream,
            Err(error) => {
                let inner = error.get_ref().and_then(|inner| inner.downcast_ref());
                let with_an_alert = matches!(inner, Some(rustls::Error::AlertReceived(_)));
                return Seen::BrokenOff { with_an_alert };
            }
        };
        let asked_for = stream.get_ref().1.server_name().unwrap_or_default();
        let (asked_for, mut bytes) = (asked_for.to_owned(), Vec::new());
        while !bytes.ends_with(end)
            && stream
                .read_buf(&mut bytes)
                .await
                .is_ok_and(|count| count > 0)
        {}
        if bytes.ends_with(end) {
            // The end of the connection can be an error here. What has come before it stays.
            drop(stream.write_all(SECRET.as_bytes()).await);
            drop(stream.read_to_end(&mut bytes).await);
        }
        Seen::Secured { asked_for, bytes }
    });
    (address, seen)
}

/// Finds every name at `address`, and trusts `root`.
fn connector(address: SocketAddr, root: Option<&Root>) -> Connector {
    Connector {
        root: root.map(|root| root.certificate.der().to_vec()),
        ..asking(move |_, _| Ok(vec![address]))
    }
}

/// `ask` answers in the place of the system.
fn asking(
    ask: impl Fn(&str, u16) -> io::Result<Vec<SocketAddr>> + Send + Sync + 'static,
) -> Connector {
    Connector {
        lookup: Lookup::asking(ask),
        ..Connector::new()
    }
}

/// The whole way: the name, TCP, TLS, the login, a token, and an event.
#[tokio::test(flavor = "multi_thread")]
async fn an_event_comes_over_tls() {
    let hub = SpeakingHub::new(StandIn::new(HandsOver::One, 1));
    hub.stand_in.gets(0, vec![7]);
    let root = Root::new();
    let acceptor = root.server(speaking_hub::NAMESPACE, -1, 48);
    let listener = OwnCallers::new().await;
    let address = listener.address();
    let hubs_side = hub.clone();
    let talks = tokio::spawn(async move {
        let socket = listener.next().await;
        let stream = acceptor.accept(socket).await.unwrap();
        hubs_side.talks_over(stream).await;
    });
    let names = HubNames::of(speaking_hub::NAMESPACE, None, "readings", "$Default", "3").unwrap();
    let dial = TlsDial::new(connector(address, Some(&root)), &names);
    let room = Room {
        messages: NonZeroUsize::MIN,
        bytes: usize::MAX,
    };
    let partition = RealPartition::new(dial, names, speaking_hub::good_tokens(), room);
    let mut receiver = soon("the receiver", partition.open(Place::Beginning))
        .await
        .unwrap();
    let mut messages = VecDeque::new();
    soon("the event", receiver.receive(&mut messages))
        .await
        .unwrap();
    assert_eq!(messages[0].bytes(), [7]);
    drop(receiver);
    soon("the goodbye", talks).await.unwrap();
    assert_eq!(hub.seen().closes, 1);
}

fn namespace() -> Host {
    Host::of(NAMESPACE.to_owned(), None)
}

fn through_the_gateway() -> Host {
    Host::of(NAMESPACE.to_owned(), Some(GATEWAY.to_owned()))
}

/// Nobody looks at the steps.
async fn connects(connector: &Connector, host: &Host) -> Result<Connection, Ending> {
    connector.connect(host, &Progress::default()).await
}

/// Why no connection opened, and whether it had a number by then.
async fn refused(connector: &Connector, host: &Host) -> (EndingKind, Step, bool) {
    let Err(ending) = soon("the failure", connects(connector, host)).await else {
        panic!("it has connected");
    };
    let shown = format!("{ending} {ending:?}");
    assert!(!shown.contains(SECRET));
    let Ending {
        kind,
        step,
        condition,
        connection,
    } = ending;
    assert_eq!(condition, None);
    (kind, step, connection.is_some())
}

#[tokio::test(flavor = "multi_thread")]
async fn a_connection_is_for_the_namespace_wherever_it_goes() {
    let root = Root::new();
    let mut numbers = Vec::new();
    for host in [namespace(), through_the_gateway()] {
        let (address, seen) = serves(root.server(NAMESPACE, -1, 48)).await;
        let connector = connector(address, Some(&root));
        let mut connection = soon("the connection", connects(&connector, &host))
            .await
            .unwrap();
        numbers.push(connection.number.0);
        // Windows' stream shows its socket in another way. The code that sets it is the same.
        #[cfg(not(windows))]
        assert!(connection.bytes.get_ref().0.nodelay().unwrap());
        let mut heard = vec![0; SECRET.len()];
        soon(
            "the server's bytes",
            connection.bytes.read_exact(&mut heard),
        )
        .await
        .unwrap();
        assert_eq!(heard, SECRET.as_bytes());
        soon("room for ours", async {
            connection.bytes.write_all(b"ours").await?;
            connection.bytes.flush().await
        })
        .await
        .unwrap();
        let shown = format!("{connection:?}");
        let number = connection.number;
        assert_eq!(shown, format!("Connection {{ number: {number:?}, .. }}"));
        drop(connection);
        let expected = Seen::Secured {
            asked_for: NAMESPACE.to_owned(),
            bytes: b"ours".to_vec(),
        };
        assert_eq!(soon("the server", seen).await.unwrap(), expected);
    }
    assert_ne!(numbers[0], numbers[1]);
}

/// `rustls` breaks the handshake off, so the server never gets to read. Windows looks at the certificate only when its last part of the
/// handshake has gone out, and the server can take that for a good one. Then no byte may come after it.
#[tokio::test(flavor = "multi_thread")]
async fn a_false_certificate_gets_nothing_of_ours() {
    let (root, stranger, impostor) = (Root::new(), Root::named("A stranger"), Root::new());
    for (case, acceptor, host) in [
        (
            "one that nobody trusts",
            stranger.server(NAMESPACE, -1, 48),
            namespace(),
        ),
        (
            "one by somebody who took the root's name",
            impostor.server(NAMESPACE, -1, 48),
            namespace(),
        ),
        (
            "one for the gateway's own name",
            root.server(GATEWAY, -1, 48),
            through_the_gateway(),
        ),
        (
            "one that has run out",
            root.server(NAMESPACE, -48, -1),
            namespace(),
        ),
        (
            "one that isn't valid yet",
            root.server(NAMESPACE, 24, 48),
            namespace(),
        ),
    ] {
        let (address, seen) = serves(acceptor).await;
        let found = refused(&connector(address, Some(&root)), &host).await;
        let expected = (
            EndingKind::ConnectionFailed,
            Step::SecuringTheConnection,
            true,
        );
        assert_eq!(found, expected, "{case}");
        was_refused(seen, case).await;
    }
}

/// The client had looked at the server's certificate, and sent nothing.
pub(in crate::live) async fn was_refused(seen: JoinHandle<Seen>, case: &str) {
    match soon("the server", seen).await.unwrap() {
        #[cfg(windows)]
        Seen::BrokenOff { .. } => {}
        #[cfg(windows)]
        Seen::Secured { bytes, .. } if bytes.is_empty() => {}
        #[cfg(not(windows))]
        Seen::BrokenOff {
            with_an_alert: true,
        } => {}
        _ => panic!("{case}: the client didn't refuse it as it should"),
    }
}

/// The same certificate and the same name, once with the root of the tests and once without. The connector is the product's own, with the
/// system's lookup.
#[tokio::test(flavor = "multi_thread")]
async fn the_machine_does_not_trust_the_tests_root() {
    let root = Root::new();
    let acceptor = root.server(NAMESPACE, -1, 48);
    let at = |address: SocketAddr| Host {
        port: address.port(),
        ..Host::of(NAMESPACE.to_owned(), Some("127.0.0.1".to_owned()))
    };

    let (address, _seen) = serves(acceptor.clone()).await;
    let trusts = Connector {
        root: Some(root.certificate.der().to_vec()),
        ..Connector::new()
    };
    soon("the connection", connects(&trusts, &at(address)))
        .await
        .unwrap();

    let (address, seen) = serves(acceptor).await;
    let (_, step, _) = refused(&Connector::new(), &at(address)).await;
    assert_eq!(step, Step::SecuringTheConnection);
    was_refused(seen, "without the root").await;
}

#[tokio::test(flavor = "multi_thread")]
async fn each_failure_has_its_own_step() {
    let nowhere = asking(|_, _| Err(io::Error::other(SECRET)));
    let not_found = (EndingKind::NotFound, Step::FindingTheName, false);
    assert_eq!(refused(&nowhere, &namespace()).await, not_found);
    let empty = asking(|_, _| Ok(vec![]));
    assert_eq!(refused(&empty, &namespace()).await, not_found);
    let panics = asking(|_, _| panic!("{SECRET}"));
    let not_asked = (EndingKind::ConnectionFailed, Step::FindingTheName, false);
    assert_eq!(refused(&panics, &namespace()).await, not_asked);

    let refuses = RefusingPort::new().await;
    let address = SocketAddr::from(([127, 0, 0, 1], refuses.port));
    let nobody = (EndingKind::ConnectionFailed, Step::Connecting, false);
    let found = refused(&connector(address, None), &namespace()).await;
    assert_eq!(found, nobody);

    let not_secured = (
        EndingKind::ConnectionFailed,
        Step::SecuringTheConnection,
        true,
    );
    for says in [&b""[..], SECRET.as_bytes(), b"AMQP\x03\x01\x00\x00"] {
        let listener = OwnCallers::new().await;
        let address = listener.address();
        let server = tokio::spawn(async move {
            let mut socket = listener.next().await;
            first_byte(&mut socket).await;
            socket.write_all(says).await.unwrap();
            socket.shutdown().await.unwrap();
            // What the client has still sent is read, or the system could throw the answer away.
            drop(socket.read_to_end(&mut Vec::new()).await);
        });
        let found = refused(&connector(address, None), &namespace()).await;
        assert_eq!(found, not_secured, "{says:?}");
        soon("the server", server).await.unwrap();
    }
}

#[tokio::test(flavor = "multi_thread")]
async fn the_addresses_are_tried_in_their_order_until_one_connects() {
    let root = Root::new();
    let acceptor = root.server(NAMESPACE, -1, 48);
    let refuses = RefusingPort::new().await;
    let nobody = SocketAddr::from(([127, 0, 0, 1], refuses.port));
    let (first, seen_first) = serves(acceptor.clone()).await;
    let (second, seen_second) = serves(acceptor).await;
    for (addresses, seen) in [
        (vec![first, second], seen_first),
        (vec![nobody, second], seen_second),
    ] {
        let connector = Connector {
            root: Some(root.certificate.der().to_vec()),
            ..asking(move |_, _| Ok(addresses.clone()))
        };
        soon("the connection", connects(&connector, &namespace()))
            .await
            .unwrap();
        let seen = soon("the server", seen).await.unwrap();
        assert!(matches!(seen, Seen::Secured { .. }), "the handshake failed");
    }
}

/// It has only characters that a name may have, so the check of the settings lets it through.
#[tokio::test(flavor = "multi_thread")]
async fn a_name_that_no_server_can_have_ends_the_opening() {
    let root = Root::new();
    let (address, seen) = serves(root.server(NAMESPACE, -1, 48)).await;
    let host = Host::of("namespace..example".to_owned(), None);
    let (_, step, _) = refused(&connector(address, Some(&root)), &host).await;
    assert_eq!(step, Step::SecuringTheConnection);
    let seen = soon("the server", seen).await.unwrap();
    assert!(!matches!(seen, Seen::Secured { .. }), "it was taken");
}

#[tokio::test(flavor = "multi_thread")]
async fn a_false_certificate_does_not_lead_to_the_next_address() {
    let root = Root::new();
    let (first, seen) = serves(root.server(GATEWAY, -1, 48)).await;
    let next = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
    next.set_nonblocking(true).unwrap();
    let second = next.local_addr().unwrap();
    let connector = Connector {
        root: Some(root.certificate.der().to_vec()),
        ..asking(move |_, _| Ok(vec![first, second]))
    };
    let (_, step, _) = refused(&connector, &namespace()).await;
    assert_eq!(step, Step::SecuringTheConnection);
    was_refused(seen, "at the first address").await;
    // Nobody of ours has come.
    let came = loop {
        match next.accept() {
            Ok((_, caller)) if is_a_stranger(caller, second, None) => {}
            came => break came,
        }
    };
    assert_eq!(came.unwrap_err().kind(), io::ErrorKind::WouldBlock);
}

/// Reading the machine's certificates takes one of the places too. Here, no more work begins once the name is found.
#[tokio::test(flavor = "multi_thread")]
async fn the_settings_for_tls_need_a_place() {
    let root = Root::new();
    let (address, seen) = serves(root.server(NAMESPACE, -1, 48)).await;
    let connector = connector(address, Some(&root));
    let threads = connector.threads.clone();
    let connector = Connector {
        lookup: Lookup::asking(move |_, _| {
            threads.close();
            Ok(vec![address])
        }),
        ..connector
    };
    let expected = (
        EndingKind::ConnectionFailed,
        Step::SecuringTheConnection,
        true,
    );
    assert_eq!(refused(&connector, &namespace()).await, expected);
    assert_eq!(soon("the server", seen).await.unwrap(), Seen::Nothing);
}

/// Which name and which port the system is asked for.
#[tokio::test(flavor = "multi_thread")]
async fn the_name_that_is_looked_up_is_that_of_the_host_to_connect_to() {
    for (host, expected) in [(namespace(), NAMESPACE), (through_the_gateway(), GATEWAY)] {
        let (tells, told) = mpsc::sync_channel(1);
        let connector = asking(move |name, port| {
            tells.send((name.to_owned(), port)).unwrap();
            Ok(vec![])
        });
        refused(&connector, &host).await;
        assert_eq!(told.try_recv().unwrap(), (expected.to_owned(), 5671));
    }
}

/// The other side never answers the handshake. It sees the end once the opening is dropped.
#[tokio::test(flavor = "multi_thread")]
async fn an_opening_that_is_dropped_closes_its_socket() {
    let listener = OwnCallers::new().await;
    let address = listener.address();
    let has_begun = Arc::new(Notify::new());
    let begins = Arc::clone(&has_begun);
    let silent = tokio::spawn(async move {
        let mut socket = listener.next().await;
        first_byte(&mut socket).await;
        begins.notify_one();
        // Until the end of the connection.
        drop(socket.read_to_end(&mut Vec::new()).await);
    });
    let connector = connector(address, None);
    let host = namespace();
    tokio::select! {
        _ = connects(&connector, &host) => panic!("nobody has answered"),
        () = soon("the handshake", has_begun.notified()) => {}
    }
    soon("the end of the socket", silent).await.unwrap();
}

async fn first_byte(socket: &mut TcpStream) {
    assert_eq!(socket.read(&mut [0]).await.unwrap(), 1);
}

/// Openings that are given up leave their lookups behind, and those hold their places until the system answers.
/// The four is written out here, so that nobody changes it without this test.
#[tokio::test(flavor = "multi_thread")]
async fn no_more_than_four_lookups_wait_for_the_system() {
    let (asked, (lets_go, waits)) = (Arc::new(AtomicUsize::new(0)), mpsc::sync_channel::<()>(0));
    let waits = std::sync::Mutex::new(waits);
    let (tells, mut told) = tokio::sync::mpsc::channel(8);
    let counts = Arc::clone(&asked);
    let connector = asking(move |_, _| {
        counts.fetch_add(1, Ordering::Relaxed);
        tells.blocking_send(()).unwrap();
        // Ends as the test lets go of its side.
        assert!(waits.lock().unwrap().recv().is_err());
        Ok(vec![])
    });
    for _ in 0..4 {
        let host = namespace();
        tokio::select! {
            _ = connects(&connector, &host) => panic!("the system hasn't answered"),
            _ = soon("the lookup", told.recv()) => {}
        }
    }
    // Nobody waits for them any more, and they still hold their places.
    assert_eq!(connector.threads.free(), 0);
    let host = namespace();
    let mut fifth = std::pin::pin!(connects(&connector, &host));
    // All that can happen has happened after one poll: the places are taken.
    let waker = std::task::Waker::noop();
    let mut context = std::task::Context::from_waker(waker);
    assert!(fifth.as_mut().poll(&mut context).is_pending());
    assert_eq!(asked.load(Ordering::Relaxed), 4);
    drop(lets_go);
    let ending = soon("the fifth", fifth).await.unwrap_err();
    assert_eq!(ending.kind, EndingKind::NotFound);
    assert_eq!(asked.load(Ordering::Relaxed), 5);
    assert!(connector.threads.free() > 0);
}

#[test]
fn a_host_does_not_show_its_names() {
    let host = Host::of(SECRET.to_owned(), Some(SECRET.to_owned()));
    assert_eq!(format!("{host:?}"), "Host { port: 5671, .. }");
}
