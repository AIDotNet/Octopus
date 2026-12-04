//! TLS transport shared by the relay HTTP and WebSocket clients.
//!
//! Uses rustls with the `ring` provider and webpki roots; the resulting boxed
//! stream is the same type regardless of whether TLS is in play, so the WS
//! codec in `ws.rs` can serve both a LAN TCP socket and a relay `wss://` socket.

use rustls::pki_types::ServerName;
use rustls::{ClientConfig, RootCertStore};
use std::sync::Arc;
use tokio::io::{AsyncRead, AsyncWrite};
use tokio::net::TcpStream;

/// A boxed duplex stream: plain TCP for `ws://`, TLS for `wss://`.
/// A dedicated supertrait is needed because a trait object may only have one
/// non-auto trait as its principal trait.
pub trait AsyncStream: AsyncRead + AsyncWrite + Unpin + Send {}
impl<T: AsyncRead + AsyncWrite + Unpin + Send> AsyncStream for T {}

pub type AnyStream = Box<dyn AsyncStream>;

/// Connect to `host:port`, wrapping in TLS when requested.
pub async fn connect(host: &str, port: u16, tls: bool) -> Result<AnyStream, String> {
    let tcp = TcpStream::connect((host, port))
        .await
        .map_err(|e| format!("connect {host}:{port}: {e}"))?;
    if !tls {
        return Ok(Box::new(tcp));
    }
    let mut roots = RootCertStore::empty();
    roots.extend(webpki_roots::TLS_SERVER_ROOTS.iter().cloned());
    let config = ClientConfig::builder()
        .with_root_certificates(roots)
        .with_no_client_auth();
    let server_name = ServerName::try_from(host.to_string())
        .map_err(|_| format!("invalid TLS server name: {host}"))?;
    let connector = tokio_rustls::TlsConnector::from(Arc::new(config));
    let stream = connector
        .connect(server_name, tcp)
        .await
        .map_err(|e| format!("TLS handshake with {host}: {e}"))?;
    Ok(Box::new(stream))
}
