//! A server that answers each request from a script, and writes down each request that it gets.

use std::sync::{Arc, Mutex};

use azure_core::http::Url;
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpSocket, TcpStream};
use tokio::sync::Notify;
use tokio::task::{AbortHandle, JoinSet};
use tokio::time::timeout;

use super::asking::REAL_MINUTE;

/// Stands in every text that the server can write. Nothing that comes out of a request may hold it.
pub(super) const SECRET: &str = "sesame-4711";

/// What the server does next with a request.
#[derive(Debug, Clone)]
pub(super) enum Step {
    Send(Vec<u8>),
    /// Says that it has come here, and waits until the test lets it go on.
    StopAt(Arc<Gate>),
    /// Waits until the client has closed the connection, and opens the gate then.
    UntilClosed(Arc<Gate>),
    /// Without it, the connection is kept, and the next request can come on it.
    ///
    /// After a whole answer, the client can send its next request before it has heard of the end, and nobody writes that one down. If a test
    /// counts requests, the answer has to say `Connection: close`.
    Close,
    /// Closes once the next request comes, without reading it.
    CloseOnTheNext,
}

/// A place where the server waits for the test. Who waits for it to be reached or opened gives up after a minute.
#[derive(Debug, Default)]
pub(super) struct Gate {
    reached: Notify,
    open: Notify,
}

impl Gate {
    pub(super) async fn is_reached(&self) {
        timeout(REAL_MINUTE, self.reached.notified()).await.unwrap();
    }

    pub(super) async fn is_open(&self) {
        timeout(REAL_MINUTE, self.open.notified()).await.unwrap();
    }

    pub(super) fn opens(&self) {
        self.open.notify_one();
    }

    /// Something has come to the gate, and waits there.
    pub(super) async fn holds(&self) {
        self.reached.notify_one();
        self.open.notified().await;
    }
}

/// A request that has come.
#[derive(Debug, Clone)]
struct Seen {
    /// The number of its connection, from zero on.
    connection: usize,
    head: String,
}

/// Ends when it is dropped.
#[derive(Debug)]
pub(super) struct Server {
    port: u16,
    requests: Arc<Mutex<Vec<Seen>>>,
    accepting: AbortHandle,
}

impl Server {
    /// The script gets the number of the request, from zero on, over all connections.
    pub(super) async fn with(
        script: impl Fn(usize) -> Vec<Step> + Clone + Send + Sync + 'static,
    ) -> Self {
        let listener = TcpListener::bind(("127.0.0.1", 0)).await.unwrap();
        let port = listener.local_addr().unwrap().port();
        let requests = Arc::new(Mutex::new(Vec::new()));
        let seen = Arc::clone(&requests);
        let accepting = tokio::spawn(async move {
            // Dropped with this task, and all connections with it.
            let mut connections = JoinSet::new();
            let mut number = 0;
            loop {
                let (connection, _) = listener.accept().await.unwrap();
                connections.spawn(serve(number, connection, script.clone(), Arc::clone(&seen)));
                number += 1;
            }
        });
        Self {
            port,
            requests,
            accepting: accepting.abort_handle(),
        }
    }

    /// Gives this answer to every request.
    pub(super) async fn always(answer: Vec<u8>) -> Self {
        Self::with(move |_| vec![Step::Send(answer.clone())]).await
    }

    pub(super) fn port(&self) -> u16 {
        self.port
    }

    pub(super) fn container(&self) -> Url {
        container_at(self.port)
    }

    /// The head of each request, in the order in which they came.
    pub(super) fn requests(&self) -> Vec<String> {
        let requests = self.requests.lock().unwrap();
        requests.iter().map(|seen| seen.head.clone()).collect()
    }

    /// On which connection each request came.
    pub(super) fn connections(&self) -> Vec<usize> {
        let requests = self.requests.lock().unwrap();
        requests.iter().map(|seen| seen.connection).collect()
    }
}

impl Drop for Server {
    fn drop(&mut self) {
        self.accepting.abort();
    }
}

pub(super) fn container_at(port: u16) -> Url {
    format!("http://127.0.0.1:{port}/files").parse().unwrap()
}

async fn serve(
    of_connection: usize,
    mut connection: TcpStream,
    script: impl Fn(usize) -> Vec<Step>,
    seen: Arc<Mutex<Vec<Seen>>>,
) {
    while let Some(head) = head_of_request(&mut connection).await {
        let number = {
            let mut seen = seen.lock().unwrap();
            seen.push(Seen {
                connection: of_connection,
                head,
            });
            seen.len() - 1
        };
        for step in script(number) {
            match step {
                // The client may have gone.
                Step::Send(bytes) => {
                    if connection.write_all(&bytes).await.is_err() {
                        return;
                    }
                }
                Step::StopAt(gate) => gate.holds().await,
                Step::UntilClosed(gate) => {
                    while connection.read_u8().await.is_ok() {}
                    gate.opens();
                    return;
                }
                Step::Close => return,
                Step::CloseOnTheNext => {
                    // The client may have gone.
                    drop(connection.peek(&mut [0]).await);
                    return;
                }
            }
        }
    }
}

/// `None` if the client has closed the connection.
async fn head_of_request(connection: &mut TcpStream) -> Option<String> {
    let mut head = Vec::new();
    while !head.ends_with(b"\r\n\r\n") {
        head.push(connection.read_u8().await.ok()?);
    }
    Some(String::from_utf8(head).unwrap())
}

/// A port that refuses each connection as long as the value lives. It belongs to a connection to somewhere else, since a port that is
/// only bound does not refuse at once on every system.
pub(super) struct RefusingPort {
    pub(super) port: u16,
    _held: (TcpListener, TcpStream),
}

impl RefusingPort {
    pub(super) async fn new() -> Self {
        let elsewhere = TcpListener::bind(("127.0.0.1", 0)).await.unwrap();
        let socket = TcpSocket::new_v4().unwrap();
        socket.bind(([127, 0, 0, 1], 0).into()).unwrap();
        let connection = socket
            .connect(elsewhere.local_addr().unwrap())
            .await
            .unwrap();
        Self {
            port: connection.local_addr().unwrap().port(),
            _held: (elsewhere, connection),
        }
    }
}

/// An answer with this status and body, and a secret in its headers.
pub(super) fn answer(status: &str, body: &[u8]) -> Vec<u8> {
    answer_with("", status, body)
}

/// The same with further headers, each with its end of line.
pub(super) fn answer_with(headers: &str, status: &str, body: &[u8]) -> Vec<u8> {
    let mut answer = format!(
        "HTTP/1.1 {status}\r\nContent-Length: {}\r\nx-ms-error-code: {SECRET}\r\nSet-Cookie: id={SECRET}\r\n{headers}\r\n",
        body.len()
    )
    .into_bytes();
    answer.extend_from_slice(body);
    answer
}

/// A page of a listing as storage writes it, with these entries and the marker of the next page.
pub(super) fn page(entries: &str, next: &str) -> Vec<u8> {
    format!(
        "\u{feff}<?xml version=\"1.0\" encoding=\"utf-8\"?>\
         <EnumerationResults ServiceEndpoint=\"http://{SECRET}/\" ContainerName=\"files\">\
         <Prefix>a/</Prefix><MaxResults>1000</MaxResults><Blobs>{entries}</Blobs><NextMarker>{next}</NextMarker>\
         </EnumerationResults>"
    )
    .into_bytes()
}

/// An entry with this name and these properties.
pub(super) fn entry(name: &str, properties: &str) -> String {
    format!(
        "<Blob><Name>{name}</Name><Properties>{properties}<BlobType>BlockBlob</BlobType></Properties></Blob>"
    )
}

/// A page with one file, `a/0.avro`, and no next page.
pub(super) fn one_file() -> Vec<u8> {
    page(
        &entry(
            "a/0.avro",
            "<Content-Length>7</Content-Length><Etag>0x8D</Etag>",
        ),
        "",
    )
}
