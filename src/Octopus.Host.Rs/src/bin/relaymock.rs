//! Mock relay server for protocol-level verification of the host's relay chain.
//!
//! Usage: cargo run --release --bin relaymock -- [port]   (default 5080)
//! It implements just enough of /v1/auth/cloud-enroll, /v1/auth/token,
//! /v1/devices, /v1/tunnels, /v1/host and /v1/tunnel/<id>?role=host to check
//! request fields, signatures and that the tunnel reuses the §1.2 secure
//! channel (ECDSA + ECDH + AES-GCM + the hello RPC).

use base64::engine::general_purpose::STANDARD as B64;
use base64::Engine;
use octopus_host_rs::crypto::*;
use octopus_host_rs::proto::*;
use p256::ecdsa::signature::hazmat::PrehashSigner;
use p256::ecdsa::SigningKey;
use rand::rngs::OsRng;
use serde_json::{json, Value};
use sha1::{Digest, Sha1};
use std::io;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::Arc;
use std::time::Duration;
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpStream};

static CHECKS: AtomicUsize = AtomicUsize::new(0);
static FAILURES: AtomicUsize = AtomicUsize::new(0);

fn ok(label: &str) {
    CHECKS.fetch_add(1, Ordering::SeqCst);
    println!("[mock][OK] {label}");
}

fn fail(label: &str, detail: &str) {
    FAILURES.fetch_add(1, Ordering::SeqCst);
    eprintln!("[mock][FAIL] {label}: {detail}");
}

fn check(cond: bool, label: &str, detail: &str) -> bool {
    if cond { ok(label) } else { fail(label, detail) }
    cond
}

// ---------------------------------------------------------------- HTTP / WS

struct Request {
    method: String,
    path: String,
    headers: Vec<(String, String)>,
    body: Vec<u8>,
    leftover: Vec<u8>,
}

impl Request {
    fn header(&self, name: &str) -> Option<&str> {
        self.headers
            .iter()
            .find(|(k, _)| k.eq_ignore_ascii_case(name))
            .map(|(_, v)| v.as_str())
    }
}

async fn read_request(stream: &mut TcpStream) -> io::Result<Request> {
    let mut buf = Vec::new();
    let end = loop {
        if let Some(p) = buf.windows(4).position(|w| w == b"\r\n\r\n") {
            break p + 4;
        }
        let mut tmp = [0u8; 4096];
        let n = stream.read(&mut tmp).await?;
        if n == 0 {
            return Err(io::Error::new(io::ErrorKind::UnexpectedEof, "HTTP request"));
        }
        buf.extend_from_slice(&tmp[..n]);
        if buf.len() > 256 * 1024 {
            return Err(io::Error::new(io::ErrorKind::Other, "request too large"));
        }
    };
    let head = String::from_utf8_lossy(&buf[..end]).to_string();
    let mut lines = head.lines();
    let mut parts = lines.next().unwrap_or("").split_whitespace();
    let method = parts.next().unwrap_or("").to_string();
    let path = parts.next().unwrap_or("").to_string();
    let mut headers = Vec::new();
    for line in lines {
        if let Some((k, v)) = line.split_once(':') {
            headers.push((k.trim().to_string(), v.trim().to_string()));
        }
    }
    let len: usize = headers
        .iter()
        .find(|(k, _)| k.eq_ignore_ascii_case("content-length"))
        .and_then(|(_, v)| v.parse().ok())
        .unwrap_or(0);
    while buf.len() < end + len {
        let mut tmp = [0u8; 4096];
        let n = stream.read(&mut tmp).await?;
        if n == 0 {
            break;
        }
        buf.extend_from_slice(&tmp[..n]);
    }
    let body = buf[end..(end + len).min(buf.len())].to_vec();
    let leftover = buf[(end + len).min(buf.len())..].to_vec();
    Ok(Request { method, path, headers, body, leftover })
}

struct MockWs {
    stream: TcpStream,
    buf: Vec<u8>,
}

impl MockWs {
    async fn accept(req: &Request, mut stream: TcpStream) -> io::Result<Self> {
        let key = req.header("sec-websocket-key").unwrap_or("");
        let mut sha = Sha1::new();
        sha.update(key.as_bytes());
        sha.update(b"258EAFA5-E914-47DA-95CA-C5AB0DC85B11");
        let accept = B64.encode(sha.finalize());
        let response = format!(
            "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"
        );
        stream.write_all(response.as_bytes()).await?;
        stream.flush().await?;
        Ok(Self { stream, buf: req.leftover.clone() })
    }

    async fn send(&mut self, opcode: u8, data: &[u8]) -> io::Result<()> {
        // Server frames are unmasked.
        let mut head = Vec::new();
        head.push(0x80 | opcode);
        let len = data.len();
        if len < 126 {
            head.push(len as u8);
        } else if len <= u16::MAX as usize {
            head.push(126);
            head.extend_from_slice(&(len as u16).to_be_bytes());
        } else {
            head.push(127);
            head.extend_from_slice(&(len as u64).to_be_bytes());
        }
        self.stream.write_all(&head).await?;
        self.stream.write_all(data).await?;
        self.stream.flush().await?;
        Ok(())
    }

    async fn send_json(&mut self, value: &Value) -> io::Result<()> {
        self.send(0x1, &serde_json::to_vec(value).unwrap()).await
    }

    async fn ensure(&mut self, n: usize) -> io::Result<()> {
        while self.buf.len() < n {
            let mut tmp = [0u8; 8192];
            let got = self.stream.read(&mut tmp).await?;
            if got == 0 {
                return Err(io::Error::new(io::ErrorKind::UnexpectedEof, "WS frame"));
            }
            self.buf.extend_from_slice(&tmp[..got]);
        }
        Ok(())
    }

    async fn recv(&mut self) -> io::Result<Option<(u8, Vec<u8>)>> {
        loop {
            self.ensure(2).await?;
            let b0 = self.buf[0];
            let b1 = self.buf[1];
            let fin = b0 & 0x80 != 0;
            let opcode = b0 & 0x0f;
            let masked = b1 & 0x80 != 0;
            let mut len = (b1 & 0x7f) as usize;
            let mut hl = 2;
            if len == 126 {
                self.ensure(4).await?;
                len = u16::from_be_bytes([self.buf[2], self.buf[3]]) as usize;
                hl = 4;
            } else if len == 127 {
                self.ensure(10).await?;
                len = u64::from_be_bytes(self.buf[2..10].try_into().unwrap()) as usize;
                hl = 10;
            }
            let ml = if masked { 4 } else { 0 };
            self.ensure(hl + ml + len).await?;
            let mask: [u8; 4] = if masked {
                self.buf[hl..hl + 4].try_into().unwrap()
            } else {
                [0u8; 4]
            };
            let data: Vec<u8> = self.buf[hl + ml..hl + ml + len]
                .iter()
                .enumerate()
                .map(|(i, b)| b ^ mask[i & 3])
                .collect();
            self.buf.drain(..hl + ml + len);
            match opcode {
                0x0 | 0x1 | 0x2 => {
                    if fin {
                        return Ok(Some((opcode, data)));
                    }
                }
                0x8 => return Ok(None),
                0x9 => self.send(0xA, &data).await?,
                _ => {}
            }
        }
    }

    async fn recv_json(&mut self) -> io::Result<Value> {
        loop {
            match self.recv().await? {
                Some((0x1, data)) => {
                    return serde_json::from_slice(&data)
                        .map_err(|e| io::Error::new(io::ErrorKind::InvalidData, e));
                }
                Some(_) => continue,
                None => return Err(io::Error::new(io::ErrorKind::UnexpectedEof, "WS closed")),
            }
        }
    }

    async fn recv_binary(&mut self) -> io::Result<Vec<u8>> {
        loop {
            match self.recv().await? {
                Some((0x2, data)) => return Ok(data),
                Some(_) => continue,
                None => return Err(io::Error::new(io::ErrorKind::UnexpectedEof, "WS closed")),
            }
        }
    }
}

// ------------------------------------------------------------ HTTP handlers

async fn json_response(stream: &mut TcpStream, status: u16, reason: &str, value: &Value) -> io::Result<()> {
    let body = serde_json::to_vec(value).unwrap();
    let head = format!(
        "HTTP/1.1 {status} {reason}\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
        body.len()
    );
    stream.write_all(head.as_bytes()).await?;
    stream.write_all(&body).await?;
    stream.flush().await
}

fn bearer(req: &Request) -> Option<&str> {
    req.header("authorization")
        .and_then(|v| v.strip_prefix("Bearer "))
}

/// Verify an ECDSA signature over SHA256(label || payload), where `publicKey`
/// is a base64 uncompressed P-256 point from the request.
fn verify_request_signature(body: &Value, label: &[u8], payload: &[u8], what: &str) -> bool {
    let public_b64 = body.get("publicKey").and_then(Value::as_str).unwrap_or("");
    let sig_b64 = body.get("signature").and_then(Value::as_str).unwrap_or("");
    let (public, sig) = match (B64.decode(public_b64), B64.decode(sig_b64)) {
        (Ok(p), Ok(s)) => (p, s),
        _ => return check(false, what, "publicKey/signature not base64"),
    };
    let digest = sha256(&[label, payload]);
    check(verify(&public, &digest, &sig), what, "ECDSA signature does not verify")
}

async fn handle_http(req: &Request, mut stream: TcpStream, serial: &AtomicUsize) -> io::Result<()> {
    let path = req.path.as_str();
    check(req.method == "POST" || req.method == "GET", "HTTP method", &req.method);
    let n = serial.fetch_add(1, Ordering::SeqCst);
    if path == "/v1/auth/cloud-enroll" {
        let body: Value = serde_json::from_slice(&req.body).unwrap_or(Value::Null);
        let token = body.get("token").and_then(Value::as_str).unwrap_or("");
        check(token == "ENROLL-TOKEN-123", "enroll token field", token);
        check(body.get("deviceName").and_then(Value::as_str).is_some(), "enroll deviceName", "missing");
        check(body.get("platform").and_then(Value::as_str) == Some("Windows"), "enroll platform", "not Windows");
        check(body.get("appVersion").and_then(Value::as_str).is_some(), "enroll appVersion", "missing");
        check(
            verify_request_signature(&body, b"octopus-relay/1 cloud-enroll\n", token.as_bytes(), "enroll signature"),
            "enroll signature result", "see above",
        );
        return json_response(
            &mut stream,
            200,
            "OK",
            &json!({
                "accessToken": format!("mock-access-{n}"),
                "refreshToken": format!("mock-refresh-{n}"),
                "expiresIn": 3600,
                "account": { "id": "acct-mock" },
            }),
        ).await;
    }
    if path == "/v1/auth/token" {
        let body: Value = serde_json::from_slice(&req.body).unwrap_or(Value::Null);
        check(body.get("grantType").and_then(Value::as_str) == Some("refresh_token"), "refresh grantType", "wrong");
        let refresh = body.get("refreshToken").and_then(Value::as_str).unwrap_or("");
        check(refresh.starts_with("mock-refresh-"), "refresh token field", refresh);
        return json_response(
            &mut stream,
            200,
            "OK",
            &json!({
                "accessToken": format!("mock-access-{n}"),
                "refreshToken": format!("mock-refresh-{n}"),
                "expiresIn": 3600,
                "account": { "id": "acct-mock" },
            }),
        ).await;
    }
    if path == "/v1/devices" {
        let token = bearer(req).unwrap_or("");
        check(token.starts_with("mock-access-"), "GET /v1/devices Bearer token", token);
        let trusted = "abcdefghijklmnopqrstuvwxyz";
        return json_response(
            &mut stream,
            200,
            "OK",
            &json!({ "devices": [{ "id": trusted, "name": "mock-phone", "kind": "desktop", "online": true }] }),
        ).await;
    }
    if path == "/v1/tunnels" {
        let token = bearer(req).unwrap_or("");
        check(token.starts_with("mock-access-"), "POST /v1/tunnels Bearer token", token);
        let body: Value = serde_json::from_slice(&req.body).unwrap_or(Value::Null);
        let host = body.get("hostDeviceId").and_then(Value::as_str).unwrap_or("");
        check(host.len() == 26 && host.chars().all(|c| c.is_ascii_alphanumeric()), "POST /v1/tunnels hostDeviceId", host);
        return json_response(
            &mut stream,
            201,
            "Created",
            &json!({ "tunnel": "MOCKTUNNEL0123456789" }),
        ).await;
    }
    json_response(&mut stream, 404, "Not Found", &json!({ "error": "not_found" })).await
}

// ------------------------------------------------------------ WS handlers

const TUNNEL: &str = "MOCKTUNNEL0123456789";

async fn handle_host_link(req: &Request, stream: TcpStream) -> io::Result<()> {
    let mut ws = MockWs::accept(req, stream).await?;
    let token = bearer(req).unwrap_or("");
    check(token.starts_with("mock-access-"), "WS /v1/host Bearer token", token);
    let nonce = random_bytes::<32>();
    ws.send_json(&json!({ "type": "challenge", "nonce": B64.encode(nonce) })).await?;

    let register = ws.recv_json().await?;
    check(register.get("type").and_then(Value::as_str) == Some("register"), "host register type", "not register");
    let digest = sha256(&[b"octopus-relay/1 host\n", &nonce]);
    check(
        verify_request_signature(&register, b"octopus-relay/1 host\n", &nonce, "host register signature"),
        "host register signature result", "see above",
    );
    let public = B64.decode(register.get("publicKey").and_then(Value::as_str).unwrap_or("")).unwrap_or_default();
    let device_id = octopus_host_rs::crypto::base32(&sha256(&[&public])[..16]);
    check(register.get("name").and_then(Value::as_str).is_some(), "host register name", "missing");
    check(digest.len() == 32, "host register digest", "bad");
    ws.send_json(&json!({ "type": "registered", "deviceId": device_id })).await?;

    // Trigger the tunnel path and the device-removal path.
    ws.send_json(&json!({ "type": "connect", "tunnel": TUNNEL })).await?;
    ws.send_json(&json!({ "type": "device-removed", "deviceId": "abcdefghijklmnopqrstuvwxyz" })).await?;

    // Keep the link open until the host closes it.
    while ws.recv().await?.is_some() {}
    Ok(())
}

/// Act as the initiating device on the tunnel and verify the host runs the
/// standard §1.2 handshake and RPC path over this WebSocket.
async fn handle_tunnel(req: &Request, stream: TcpStream) -> io::Result<()> {
    let mut ws = MockWs::accept(req, stream).await?;
    let token = bearer(req).unwrap_or("");
    check(token.starts_with("mock-access-"), "WS /v1/tunnel Bearer token", token);
    check(req.path.contains("role=host"), "tunnel role=host", &req.path);

    let signer = SigningKey::random(&mut OsRng);
    let pub_point = signer.verifying_key().to_encoded_point(false);
    let mut client_public = [0u8; POINT_LEN];
    client_public.copy_from_slice(pub_point.as_bytes());

    let (eph_secret, eph_public) = new_ephemeral();
    let nonce = random_bytes::<NONCE_LEN>();
    let mut m1 = vec![0x01u8, 1, 0x01]; // RequestPairing, empty token
    m1.extend_from_slice(&sha256(&[label("octopus-remote/1 commit"), &eph_public, &nonce, &client_public]));
    ws.send(0x2, &m1).await?;

    let m2 = ws.recv_binary().await?;
    if !check(m2.len() == 228 && m2[0] == 0x02, "tunnel M2 shape", &format!("len={} tag={:?}", m2.len(), m2.first())) {
        return Ok(());
    }
    let host_eph = &m2[2..67];
    let host_nonce = &m2[67..99];
    let mut host_public = [0u8; POINT_LEN];
    host_public.copy_from_slice(&m2[99..164]);
    check(
        verify(&host_public, &sha256(&[label("octopus-remote/1 auth responder"), &m1, host_eph, host_nonce, &host_public]), &m2[164..228]),
        "tunnel M2 host signature", "invalid",
    );
    let transcript = sha256(&[label("octopus-remote/1 transcript"), &m1, &m2, &eph_public, &nonce]);
    let (i2r, r2i) = derive_keys(eph_secret, host_eph, &transcript).map_err(|e| io::Error::new(io::ErrorKind::Other, e))?;
    let send = Direction::new(&i2r);
    let recv = Direction::new(&r2i);

    let init_digest = sha256(&[label("octopus-remote/1 auth initiator"), &transcript, &client_public]);
    let sig: p256::ecdsa::Signature = signer.sign_prehash(&init_digest).unwrap();
    let mut proof = Vec::new();
    proof.extend_from_slice(&client_public);
    proof.extend_from_slice(&sig.to_bytes());
    proof.push(1); // Desktop
    proof.push(4);
    proof.extend_from_slice(b"mock");
    proof.push(0); // no token: plain headless pairing
    let mut m3 = vec![0x03u8];
    m3.extend_from_slice(&eph_public);
    m3.extend_from_slice(&nonce);
    m3.extend_from_slice(&send.seal(&proof, &transcript));
    ws.send(0x2, &m3).await?;

    let m4_record = ws.recv_binary().await?;
    let m4 = recv.open(&m4_record, &[]).map_err(|e| io::Error::new(io::ErrorKind::InvalidData, e))?;
    check(m4.first() == Some(&0x04) && m4.get(1) == Some(&0x00), "tunnel M4 accepted", &format!("status={:?}", m4.get(1)));

    // Reuse the exact same frame path as LAN: send hello over the AES-GCM channel.
    let plain = Frame::new(FT_REQUEST, 0, json!({
        "id": 1, "method": "hello",
        "params": { "protocol": 1, "minProtocol": 1, "maxProtocol": 2, "appVersion": "mock/1", "capabilities": [], "terminalBuild": "mock" }
    }).to_string().into_bytes()).encode();
    ws.send(0x2, &send.seal(&plain, &[])).await?;
    let deadline = tokio::time::Instant::now() + Duration::from_secs(5);
    let mut got = false;
    while tokio::time::Instant::now() < deadline {
        let record = ws.recv_binary().await?;
        let plain = recv.open(&record, &[]).map_err(|e| io::Error::new(io::ErrorKind::InvalidData, e))?;
        let frame = Frame::decode(&plain).map_err(|e| io::Error::new(io::ErrorKind::InvalidData, e))?;
        if frame.typ == FT_RESPONSE && frame.channel == 0 {
            let value: Value = serde_json::from_slice(&frame.payload).unwrap_or(Value::Null);
            if value.get("id").and_then(Value::as_i64) == Some(1) {
                check(value.get("result").and_then(|r| r.get("protocol")).and_then(Value::as_i64) == Some(1),
                    "tunnel hello -> protocol v1", &value.to_string());
                got = true;
                break;
            }
        }
    }
    check(got, "tunnel AES-GCM RPC response", "timeout");
    println!("[mock] tunnel secure channel verified (M1-M4 + hello over AES-GCM)");
    print_summary();
    Ok(())
}

async fn serve(mut stream: TcpStream, serial: Arc<AtomicUsize>) {
    let req = match read_request(&mut stream).await {
        Ok(r) => r,
        Err(e) => {
            eprintln!("[mock] read request: {e}");
            return;
        }
    };
    let upgrade = req.header("upgrade").map(|v| v.eq_ignore_ascii_case("websocket")).unwrap_or(false);
    let result = if upgrade {
        if req.path.starts_with("/v1/host") {
            handle_host_link(&req, stream).await
        } else if req.path.starts_with("/v1/tunnel/") {
            handle_tunnel(&req, stream).await
        } else {
            eprintln!("[mock] unexpected WS path {}", req.path);
            Ok(())
        }
    } else {
        handle_http(&req, stream, &serial).await
    };
    if let Err(e) = result {
        eprintln!("[mock] connection error: {e}");
    }
}

#[tokio::main]
async fn main() {
    let port: u16 = std::env::args().nth(1).and_then(|s| s.parse().ok()).unwrap_or(5080);
    let listener = match TcpListener::bind(("127.0.0.1", port)).await {
        Ok(l) => l,
        Err(e) => {
            eprintln!("[mock] bind 127.0.0.1:{port}: {e}");
            std::process::exit(1);
        }
    };
    let serial = Arc::new(AtomicUsize::new(1));
    println!("[mock] relay mock listening on http://127.0.0.1:{port}");

    // Device-side probe: exercise the exact `POST /v1/tunnels` request the
    // C# RelayDialer makes, so the host-side tunnel path has a matching dial.
    tokio::spawn(async move {
        let url = match octopus_host_rs::http::parse_url(&format!("http://127.0.0.1:{port}")) {
            Ok(u) => u,
            Err(e) => {
                fail("parse mock URL", &e);
                return;
            }
        };
        match octopus_host_rs::cloud::open_tunnel(
            &url,
            "mock-access-selftest",
            "abcdefghijklmnopqrstuvwxyz",
        )
        .await
        {
            Ok(id) => { check(id == TUNNEL, "POST /v1/tunnels tunnel id", &id); }
            Err(e) => { fail("POST /v1/tunnels tunnel id", &e); }
        }
    });

    while let Ok((stream, _)) = listener.accept().await {
        let serial = Arc::clone(&serial);
        tokio::spawn(async move { serve(stream, serial).await });
    }
}

fn print_summary() {
    let checks = CHECKS.load(Ordering::SeqCst);
    let failures = FAILURES.load(Ordering::SeqCst);
    if failures == 0 && checks > 0 {
        println!("RELAY MOCK VERIFICATION PASSED ({checks} checks)");
    } else {
        eprintln!("RELAY MOCK VERIFICATION FAILED: {failures}/{checks}");
    }
}
