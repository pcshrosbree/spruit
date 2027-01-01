//! A port of this machine that takes only the connections of the test's own process.
//!
//! Any program can call a port that a test has opened, and some call each new one that they find. Such a call must not count as a request, and must not take the answer that is meant
//! for the test's own client. It is told by who holds the other end and not by what it sends, so a wrong request of the own client still counts. Linux alone says who that is.
//! On other systems, every caller counts as the test's own.

use std::net::SocketAddr;
use std::sync::{Arc, OnceLock};

use tokio::net::{TcpListener, TcpStream};

/// See the module.
#[derive(Debug)]
pub(crate) struct OwnCallers {
    listener: TcpListener,
    child: Arc<OnceLock<u32>>,
}

impl OwnCallers {
    pub(crate) async fn new() -> Self {
        Self {
            child: Arc::default(),
            listener: TcpListener::bind(("127.0.0.1", 0)).await.unwrap(),
        }
    }

    pub(crate) fn address(&self) -> SocketAddr {
        self.listener.local_addr().unwrap()
    }

    /// The id of a process that the test has started. Once it is set, that one's connections count as the test's own.
    pub(crate) fn child(&self) -> Arc<OnceLock<u32>> {
        Arc::clone(&self.child)
    }

    /// The next connection of the test's own process. Others are closed without an answer.
    pub(crate) async fn next(&self) -> TcpStream {
        loop {
            let (connection, caller) = self.listener.accept().await.unwrap();
            if !is_a_stranger(caller, self.address(), self.child.get().copied()) {
                return connection;
            }
        }
    }
}

/// Whether another program holds the other end of this connection. The process with the id `child` is none.
///
/// If the caller has closed its end by now, the system no longer says whose it was. Then it counts as the test's own, since that can be so.
#[cfg(target_os = "linux")]
pub(crate) fn is_a_stranger(caller: SocketAddr, listener: SocketAddr, child: Option<u32>) -> bool {
    // Before the table: an end of our own that closes between the two is among these then, or the table no longer names its holder.
    // The child can have ended.
    let of_the_child = child.and_then(|id| std::fs::read_dir(format!("/proc/{id}/fd")).ok());
    let ours: Vec<_> = std::fs::read_dir("/proc/self/fd")
        .unwrap()
        .chain(of_the_child.into_iter().flatten())
        .filter_map(|file| std::fs::read_link(file.ok()?.path()).ok())
        .collect();
    let table = std::fs::read_to_string("/proc/self/net/tcp").unwrap();
    holder(&table, caller, listener)
        .is_some_and(|inode| !ours.contains(&format!("socket:[{inode}]").into()))
}

#[cfg(not(target_os = "linux"))]
pub(crate) fn is_a_stranger(_: SocketAddr, _: SocketAddr, _: Option<u32>) -> bool {
    false
}

/// The inode of the socket with this address, and the other one as its peer. `None` if no process holds it any more.
#[cfg(target_os = "linux")]
fn holder(table: &str, own: SocketAddr, peer: SocketAddr) -> Option<u64> {
    let [own, peer] = [own, peer].map(|address| {
        let SocketAddr::V4(address) = address else {
            panic!("the tests listen at 127.0.0.1");
        };
        // The system writes the four bytes as one number of its own order.
        let number = u32::from_ne_bytes(address.ip().octets());
        format!("{number:08X}:{:04X}", address.port())
    });
    let mut rows = table.lines().skip(1).map(|row| {
        let fields: Vec<_> = row.split_whitespace().collect();
        (fields[1], fields[2], fields[9].parse().unwrap())
    });
    let (.., inode) = rows.find(|&(local, remote, _)| local == own && remote == peer)?;
    (inode != 0).then_some(inode)
}

#[cfg(target_os = "linux")]
mod tests {
    use std::env;
    use std::io::{ErrorKind, Read, Write};
    use std::net::TcpStream;
    use std::process::Command;

    use tokio::io::{AsyncReadExt, AsyncWriteExt};
    use tokio::time::timeout;

    use super::*;
    use crate::storage::tests::asking::REAL_MINUTE;
    use crate::storage::tests::server::{Server, Step, answer};

    /// The port that the other program is to call.
    const PORT: &str = "SPRUIT_TEST_CALLS_PORT";
    const CALL: &[u8] = b"GET / HTTP/1.1\r\nHost: localhost\r\n\r\n";

    /// Another process runs `plays_another_program` alone, from beginning to end.
    async fn another_program_calls(port: u16) {
        let this = module_path!().split_once("::").unwrap().1;
        let mut program = Command::new(env::current_exe().unwrap());
        program
            .args(["--exact", &format!("{this}::plays_another_program")])
            .env(PORT, port.to_string());
        let ended = tokio::task::spawn_blocking(move || program.output().unwrap());
        let ended = ended.await.unwrap();
        let said = String::from_utf8_lossy(&ended.stdout);
        assert!(
            ended.status.success() && said.contains("1 passed"),
            "{said}"
        );
    }

    /// For the tests below. By itself, it does nothing.
    #[test]
    fn plays_another_program() {
        let Ok(port) = env::var(PORT) else {
            return;
        };
        let mut call = TcpStream::connect(("127.0.0.1", port.parse().unwrap())).unwrap();
        // The server can have closed the connection already.
        drop(call.write_all(CALL));
        call.set_read_timeout(Some(REAL_MINUTE)).unwrap();
        match call.read(&mut [0]) {
            Ok(count) => assert_eq!(count, 0, "a stranger has an answer"),
            Err(error) => assert_eq!(error.kind(), ErrorKind::ConnectionReset),
        }
    }

    /// Both send the same bytes, so only the process tells them apart.
    #[tokio::test]
    async fn another_program_gets_no_answer_and_takes_no_number() {
        let server = Server::with(|number| {
            let body = format!("the answer to number {number}");
            vec![Step::Send(answer("200 OK", body.as_bytes()))]
        })
        .await;
        for _ in 0..2 {
            another_program_calls(server.port()).await;
        }
        assert_eq!(server.requests(), Vec::<String>::new());

        let mut own = tokio::net::TcpStream::connect(("127.0.0.1", server.port()))
            .await
            .unwrap();
        own.write_all(CALL).await.unwrap();
        let expected = answer("200 OK", b"the answer to number 0");
        let mut heard = vec![0; expected.len()];
        let comes = timeout(REAL_MINUTE, own.read_exact(&mut heard)).await;
        comes.unwrap().unwrap();
        assert_eq!(heard, expected);
        assert_eq!(server.requests().len(), 1);
        assert_eq!(server.connections(), [0]);
    }

    /// A client of our own that is gone before the server looks is no stranger.
    #[tokio::test]
    async fn an_own_caller_that_has_gone_still_counts() {
        let own = OwnCallers::new().await;
        drop(TcpStream::connect(own.address()).unwrap());
        let comes = timeout(REAL_MINUTE, own.next()).await;
        assert!(comes.is_ok(), "it was turned away");
    }

    #[test]
    fn the_holder_is_that_of_the_end_that_calls() {
        let table = "  sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode
   0: 0100007F:1F90 00000000:0000 0A 00000000:00000000 00:00000000 00000000  1000        0 11 1 0 100 0 0 10 0
   1: 0100007F:1F90 0100007F:C350 01 00000000:00000000 00:00000000 00000000  1000        0 22 1 0 20 4 30 10 -1
   2: 0100007F:C350 0100007F:1F90 01 00000000:00000000 00:00000000 00000000  1000        0 33 1 0 20 4 30 10 -1
   3: 0100007F:C351 0100007F:1F90 06 00000000:00000000 03:00000F00 00000000     0        0 0 3 0
";
        // The machines that run this write the lowest byte first.
        if cfg!(target_endian = "big") {
            return;
        }
        let at = |port: u16| SocketAddr::from(([127, 0, 0, 1], port));
        for (caller, expected) in [(50_000, Some(33)), (50_001, None), (50_002, None)] {
            assert_eq!(holder(table, at(caller), at(8080)), expected, "{caller}");
        }
        assert_eq!(holder(table, at(50_000), at(8081)), None);
    }
}
