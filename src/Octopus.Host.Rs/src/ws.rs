//! Minimal RFC 6455 codec: hand-written HTTP upgrade + frame codec.
//! A single WS message carries exactly one AES-GCM record; the message boundary is the record boundary.
//! The same code serves the LAN server side and the relay client side (`wss://`).

use crate::crypto::random_bytes;
use crate::tls::AnyStream;
use base64::engine::general_purpose::STANDARD as B64;
use base64::Engine;
use sha1::{Digest, Sha1};
use tokio::io::{AsyncReadExt, AsyncWriteExt, ReadHalf, WriteHalf};
use tokio::net::TcpStream;
use tokio::sync::mpsc::UnboundedSender;

const GUID: &[u8] = b"258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
pub const MAX_MESSAGE: usize = (1 << 20) + 64;

/// Frames queued to the dedicated writer task.
pub enum OutMsg {
    Binary(Vec<u8>),
    /// Text frame (relay control messages are JSON).
    Text(Vec<u8>),
    Pong(Vec<u8>),
    Close,
}

pub struct WsStream {
    stream: AnyStream,
    read_buf: Vec<u8>,
    /// true when we are the WebSocket client (relay side); client frames are masked.
    client: bool,
}

pub struct WsReader {
    stream: ReadHalf<AnyStream>,
    read_buf: Vec<u8>,
    fragments: Vec<u8>,
    client: bool,
}

pub struct WsWriter {
    stream: WriteHalf<AnyStream>,
    client: bool,
}

impl WsStream {
    /// Server side: accept an incoming LAN client upgrade.
    pub async fn upgrade(stream: TcpStream) -> Result<Self, String> {
        let mut stream: AnyStream = Box::new(stream);
        let mut buf = Vec::new();
        let mut tmp = [0u8; 4096];
        let header_end = loop {
            if let Some(pos) = buf.windows(4).position(|w| w == b"\r\n\r\n") {
                break pos + 4;
            }
            if buf.len() > 16 * 1024 {
                return Err("HTTP request too large".into());
            }
            let n = stream
                .read(&mut tmp)
                .await
                .map_err(|e| format!("read HTTP request: {e}"))?;
            if n == 0 {
                return Err("connection closed during HTTP upgrade".into());
            }
            buf.extend_from_slice(&tmp[..n]);
        };
        let request = String::from_utf8_lossy(&buf[..header_end]).to_string();
        let mut lines = request.lines();
        let request_line = lines.next().ok_or("empty HTTP request")?;
        let mut parts = request_line.split_whitespace();
        let method = parts.next().unwrap_or("");
        let path = parts.next().unwrap_or("");
        if method != "GET" || path != "/octopus/v1" {
            return Err(format!("unexpected upgrade request: {method} {path}"));
        }
        let mut headers = std::collections::HashMap::new();
        for line in lines {
            if let Some((k, v)) = line.split_once(':') {
                headers.insert(k.trim().to_ascii_lowercase(), v.trim().to_string());
            }
        }
        if !headers
            .get("upgrade")
            .map(|v| v.eq_ignore_ascii_case("websocket"))
            .unwrap_or(false)
        {
            return Err("missing Upgrade: websocket".into());
        }
        if !headers
            .get("connection")
            .map(|v| v.to_ascii_lowercase().contains("upgrade"))
            .unwrap_or(false)
        {
            return Err("missing Connection: Upgrade".into());
        }
        if headers.get("sec-websocket-version").map(String::as_str) != Some("13") {
            return Err("unsupported Sec-WebSocket-Version".into());
        }
        let key = headers
            .get("sec-websocket-key")
            .ok_or("missing Sec-WebSocket-Key")?;
        let mut sha = Sha1::new();
        sha.update(key.as_bytes());
        sha.update(GUID);
        let accept = B64.encode(sha.finalize());

        let response = format!(
            "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"
        );
        stream
            .write_all(response.as_bytes())
            .await
            .map_err(|e| format!("write HTTP response: {e}"))?;
        stream
            .flush()
            .await
            .map_err(|e| format!("flush HTTP response: {e}"))?;

        Ok(Self {
            stream,
            read_buf: buf[header_end..].to_vec(),
            client: false,
        })
    }

    /// Client side: perform a WebSocket upgrade on an already-connected stream
    /// (plain TCP for `ws://`, TLS for `wss://`). `path` includes the query string.
    pub async fn connect_client(
        mut stream: AnyStream,
        host_header: &str,
        path: &str,
        token: Option<&str>,
    ) -> Result<Self, String> {
        let key = B64.encode(random_bytes::<16>());
        let mut req = format!(
            "GET {path} HTTP/1.1\r\nHost: {host_header}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\n"
        );
        if let Some(t) = token {
            req.push_str(&format!("Authorization: Bearer {t}\r\n"));
        }
        req.push_str("\r\n");
        stream
            .write_all(req.as_bytes())
            .await
            .map_err(|e| format!("write WS upgrade: {e}"))?;
        stream
            .flush()
            .await
            .map_err(|e| format!("flush WS upgrade: {e}"))?;

        let mut buf = Vec::new();
        let end = loop {
            if let Some(p) = buf.windows(4).position(|w| w == b"\r\n\r\n") {
                break p + 4;
            }
            if buf.len() > 64 * 1024 {
                return Err("WS upgrade response too large".into());
            }
            let mut tmp = [0u8; 4096];
            let n = stream
                .read(&mut tmp)
                .await
                .map_err(|e| format!("read WS upgrade response: {e}"))?;
            if n == 0 {
                return Err("connection closed during WS upgrade".into());
            }
            buf.extend_from_slice(&tmp[..n]);
        };
        let head = String::from_utf8_lossy(&buf[..end]);
        if !head.contains("101") {
            return Err(format!("WS upgrade rejected: {}", head.lines().next().unwrap_or("")));
        }
        let mut sha = Sha1::new();
        sha.update(key.as_bytes());
        sha.update(GUID);
        let expect = B64.encode(sha.finalize());
        if !head.contains(&expect) {
            return Err("bad Sec-WebSocket-Accept".into());
        }
        Ok(Self {
            stream,
            read_buf: buf[end..].to_vec(),
            client: true,
        })
    }

    pub fn split(self) -> (WsReader, WsWriter) {
        let client = self.client;
        let (r, w) = tokio::io::split(self.stream);
        (
            WsReader {
                stream: r,
                read_buf: self.read_buf,
                fragments: Vec::new(),
                client,
            },
            WsWriter { stream: w, client },
        )
    }
}

impl WsReader {
    /// Read until at least `n` bytes are buffered. Previously the parser could spin
    /// forever when an extended-length header arrived split across TCP reads.
    async fn ensure(&mut self, n: usize) -> Option<()> {
        while self.read_buf.len() < n {
            let mut tmp = [0u8; 8192];
            let got = self.stream.read(&mut tmp).await.ok()?;
            if got == 0 {
                return None;
            }
            self.read_buf.extend_from_slice(&tmp[..got]);
        }
        Some(())
    }

    pub async fn recv_message(&mut self, pong_tx: Option<&UnboundedSender<OutMsg>>) -> Option<Vec<u8>> {
        loop {
            self.ensure(2).await?;
            let b0 = self.read_buf[0];
            let b1 = self.read_buf[1];
            let fin = b0 & 0x80 != 0;
            let opcode = b0 & 0x0f;
            let masked = b1 & 0x80 != 0;
            if !masked && !self.client {
                // Server side: RFC 6455 requires clients to mask their frames.
                if let Some(tx) = pong_tx { let _ = tx.send(OutMsg::Close); }
                return None;
            }
            let mut len = (b1 & 0x7f) as usize;
            let mut header_len = 2;
            if len == 126 {
                self.ensure(4).await?;
                let l = &self.read_buf[2..4];
                len = u16::from_be_bytes([l[0], l[1]]) as usize;
                header_len = 4;
            } else if len == 127 {
                self.ensure(10).await?;
                let l = &self.read_buf[2..10];
                let v = u64::from_be_bytes(l.try_into().unwrap());
                if v > MAX_MESSAGE as u64 {
                    if let Some(tx) = pong_tx { let _ = tx.send(OutMsg::Close); }
                    return None;
                }
                len = v as usize;
                header_len = 10;
            }
            if len > MAX_MESSAGE {
                if let Some(tx) = pong_tx { let _ = tx.send(OutMsg::Close); }
                return None;
            }
            // Client frames carry a 4-byte mask; server frames (seen by our client side) do not.
            let mask_len = if masked { 4 } else { 0 };
            self.ensure(header_len + mask_len + len).await?;
            let header: Vec<u8> = self.read_buf[..header_len].to_vec();
            let mask: [u8; 4] = if masked {
                self.read_buf[header_len..header_len + 4].try_into().unwrap()
            } else {
                [0u8; 4]
            };
            let body: Vec<u8> =
                self.read_buf[header_len + mask_len..header_len + mask_len + len].to_vec();
            self.read_buf.drain(..header_len + mask_len + len);
            let mut plain = Vec::with_capacity(len);
            for (i, b) in body.iter().enumerate() {
                plain.push(b ^ mask[i & 3]);
            }
            match opcode {
                0x0 | 0x1 | 0x2 => {
                    if header[0] & 0x70 != 0 {
                        if let Some(tx) = pong_tx { let _ = tx.send(OutMsg::Close); }
                        return None;
                    }
                    self.fragments.extend_from_slice(&plain);
                    if self.fragments.len() > MAX_MESSAGE {
                        if let Some(tx) = pong_tx { let _ = tx.send(OutMsg::Close); }
                        return None;
                    }
                    if fin {
                        return Some(std::mem::take(&mut self.fragments));
                    }
                }
                0x8 => {
                    if let Some(tx) = pong_tx { let _ = tx.send(OutMsg::Close); }
                    return None;
                }
                0x9 => {
                    if let Some(tx) = pong_tx { let _ = tx.send(OutMsg::Pong(plain)); }
                }
                0xA => {}
                _ => {
                    if let Some(tx) = pong_tx { let _ = tx.send(OutMsg::Close); }
                    return None;
                }
            }
        }
    }
}

impl WsWriter {
    pub async fn send(&mut self, msg: OutMsg) -> Result<(), String> {
        match msg {
            OutMsg::Binary(p) => self.send_frame(0x2, &p).await,
            OutMsg::Text(p) => self.send_frame(0x1, &p).await,
            OutMsg::Pong(p) => self.send_frame(0xA, &p).await,
            OutMsg::Close => self.send_frame(0x8, &1000u16.to_be_bytes()).await,
        }
    }

    async fn send_frame(&mut self, opcode: u8, payload: &[u8]) -> Result<(), String> {
        let len = payload.len();
        // WebSocket clients MUST mask every frame; servers MUST NOT.
        let mask = if self.client { Some(random_bytes::<4>()) } else { None };
        let mask_bit = if mask.is_some() { 0x80 } else { 0 };
        let mut header = Vec::with_capacity(14);
        header.push(0x80 | opcode);
        if len < 126 {
            header.push(mask_bit | len as u8);
        } else if len <= u16::MAX as usize {
            header.push(mask_bit | 126);
            header.extend_from_slice(&(len as u16).to_be_bytes());
        } else {
            header.push(mask_bit | 127);
            header.extend_from_slice(&(len as u64).to_be_bytes());
        }
        if let Some(m) = mask {
            header.extend_from_slice(&m);
        }
        self.stream
            .write_all(&header)
            .await
            .map_err(|e| format!("write WS header: {e}"))?;
        let wire: Vec<u8> = match mask {
            Some(m) => payload.iter().enumerate().map(|(i, b)| b ^ m[i & 3]).collect(),
            None => payload.to_vec(),
        };
        self.stream
            .write_all(&wire)
            .await
            .map_err(|e| format!("write WS payload: {e}"))?;
        self.stream
            .flush()
            .await
            .map_err(|e| format!("flush WS: {e}"))?;
        Ok(())
    }
}
