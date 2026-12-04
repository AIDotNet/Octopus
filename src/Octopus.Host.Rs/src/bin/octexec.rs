//! In-tree protocol self-test: emulates the Octopus desktop client's handshake and
//! exercises the MVP RPC + terminal path against a running octopus-host-rs.
//! Usage: OCTOPUS_ACCESS_PASSWORD=SAMPLEPW cargo run --bin selftest -- <port>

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
use std::time::Duration;
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::TcpStream;

struct ClientWs {
    stream: TcpStream,
    buf: Vec<u8>,
}

impl ClientWs {
    async fn connect(host: &str, port: u16) -> io::Result<Self> {
        let mut stream = TcpStream::connect((host, port)).await?;
        let key = B64.encode(random_bytes::<16>());
        let req = format!(
            "GET /octopus/v1 HTTP/1.1\r\nHost: {host}:{port}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\n\r\n"
        );
        stream.write_all(req.as_bytes()).await?;
        let mut buf = Vec::new();
        let mut tmp = [0u8; 4096];
        let end = loop {
            if let Some(p) = buf.windows(4).position(|w| w == b"\r\n\r\n") {
                break p + 4;
            }
            let n = stream.read(&mut tmp).await?;
            if n == 0 {
                return Err(io::Error::new(io::ErrorKind::UnexpectedEof, "upgrade"));
            }
            buf.extend_from_slice(&tmp[..n]);
        };
        let head = String::from_utf8_lossy(&buf[..end]);
        if !head.contains("101 Switching Protocols") {
            return Err(io::Error::new(io::ErrorKind::Other, head.to_string()));
        }
        let mut sha = Sha1::new();
        sha.update(key.as_bytes());
        sha.update(b"258EAFA5-E914-47DA-95CA-C5AB0DC85B11");
        let expect = B64.encode(sha.finalize());
        if !head.contains(&expect) {
            return Err(io::Error::new(io::ErrorKind::Other, "bad Sec-WebSocket-Accept"));
        }
        Ok(Self { stream, buf: buf[end..].to_vec() })
    }

    async fn send(&mut self, opcode: u8, data: &[u8]) -> io::Result<()> {
        let mask = random_bytes::<4>();
        let mut head = Vec::new();
        head.push(0x80 | opcode);
        let len = data.len();
        if len < 126 {
            head.push(0x80 | len as u8);
        } else if len <= u16::MAX as usize {
            head.push(0x80 | 126);
            head.extend_from_slice(&(len as u16).to_be_bytes());
        } else {
            head.push(0x80 | 127);
            head.extend_from_slice(&(len as u64).to_be_bytes());
        }
        head.extend_from_slice(&mask);
        self.stream.write_all(&head).await?;
        let masked: Vec<u8> = data.iter().enumerate().map(|(i, b)| b ^ mask[i & 3]).collect();
        self.stream.write_all(&masked).await?;
        self.stream.flush().await?;
        Ok(())
    }

    async fn ensure(&mut self, n: usize) -> io::Result<()> {
        while self.buf.len() < n {
            let mut tmp = [0u8; 8192];
            let got = self.stream.read(&mut tmp).await?;
            if got == 0 {
                return Err(io::Error::new(io::ErrorKind::UnexpectedEof, "ws frame"));
            }
            self.buf.extend_from_slice(&tmp[..got]);
        }
        Ok(())
    }

    async fn recv(&mut self) -> io::Result<Option<Vec<u8>>> {
        loop {
            self.ensure(2).await?;
            let b0 = self.buf[0];
            let b1 = self.buf[1];
            let fin = b0 & 0x80 != 0;
            let opcode = b0 & 0x0f;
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
            // Server frames are unmasked.
            self.ensure(hl + len).await?;
            let data = self.buf[hl..hl + len].to_vec();
            self.buf.drain(..hl + len);
            match opcode {
                0x2 => {
                    if fin { return Ok(Some(data)); }
                }
                0x8 => return Ok(None),
                0x9 => {
                    self.send(0xA, &data).await?;
                }
                _ => {}
            }
        }
    }
}

fn hash(parts: &[&[u8]]) -> [u8; 32] {
    sha256(parts)
}

async fn read_record(ws: &mut ClientWs, recv: &Direction) -> Result<Vec<u8>, String> {
    let msg = ws.recv().await.map_err(|e| e.to_string())?.ok_or("closed")?;
    recv.open(&msg, &[]).map_err(|e| format!("decrypt: {e}"))
}

async fn read_frame(ws: &mut ClientWs, recv: &Direction) -> Result<Frame, String> {
    let plain = read_record(ws, recv).await?;
    Frame::decode(&plain)
}

async fn read_response(ws: &mut ClientWs, recv: &Direction, id: i64) -> Result<Value, String> {
    let deadline = tokio::time::Instant::now() + Duration::from_secs(5);
    loop {
        if tokio::time::Instant::now() > deadline {
            return Err(format!("timeout waiting for response id={id}"));
        }
        let frame = read_frame(ws, recv).await?;
        if frame.typ != FT_RESPONSE || frame.channel != 0 {
            continue;
        }
        let v: Value = serde_json::from_slice(&frame.payload).map_err(|e| e.to_string())?;
        if v.get("id").and_then(Value::as_i64) == Some(id) {
            return Ok(v);
        }
    }
}


async fn send_request(ws: &mut ClientWs, send: &Direction, id: i64, method: &str, params: Value) {
    let plain = Frame::new(
        FT_REQUEST,
        0,
        json!({"id":id,"method":method,"params":params}).to_string().into_bytes(),
    )
    .encode();
    ws.send(0x2, &send.seal(&plain, &[])).await.unwrap();
}

#[tokio::main]
async fn main() {
    let mut args = std::env::args().skip(1);
    let host = args.next().unwrap_or_else(|| "127.0.0.1".to_string());
    let port: u16 = args.next().and_then(|s| s.parse().ok()).unwrap_or(47600);
    let command = args.collect::<Vec<_>>().join(" ");
    if command.trim().is_empty() {
        eprintln!("usage: octexec <host> <port> <command...>");
        std::process::exit(2);
    }
    let marker = format!("__OCTEXEC_DONE_{}__", rand::random::<u32>());

    let signer = SigningKey::random(&mut OsRng);
    let client_pub = signer.verifying_key().to_encoded_point(false).as_bytes().to_vec();
    let mut client_public = [0u8; POINT_LEN];
    client_public.copy_from_slice(&client_pub);

    let mut ws = match ClientWs::connect(&host, port).await {
        Ok(w) => w,
        Err(e) => {
            eprintln!("[FAIL] connect {host}:{port}: {e}");
            std::process::exit(1);
        }
    };

    // Handshake: request headless pairing (no password needed).
    let (eph_secret, eph_pub) = new_ephemeral();
    let nonce = random_bytes::<NONCE_LEN>();
    let mut m1 = vec![0x01u8, 1, 0x01]; // flags: RequestPairing
    m1.extend_from_slice(&hash(&[label("octopus-remote/1 commit"), &eph_pub, &nonce, &client_public]));
    ws.send(0x2, &m1).await.unwrap();

    let m2 = ws.recv().await.unwrap().ok_or("closed before M2").unwrap();
    if m2.len() != 228 || m2[0] != 0x02 || m2[1] != 1 {
        eprintln!("[FAIL] malformed M2 len={}", m2.len());
        std::process::exit(1);
    }
    let host_eph = &m2[2..67];
    let host_nonce = &m2[67..99];
    let mut host_public = [0u8; POINT_LEN];
    host_public.copy_from_slice(&m2[99..164]);
    let host_sig = &m2[164..228];
    let auth_digest = hash(&[label("octopus-remote/1 auth responder"), &m1, host_eph, host_nonce, &host_public]);
    if !verify(&host_public, &auth_digest, host_sig) {
        eprintln!("[FAIL] host signature invalid");
        std::process::exit(1);
    }
    let transcript = hash(&[label("octopus-remote/1 transcript"), &m1, &m2, &eph_pub, &nonce]);
    let (i2r, r2i) = derive_keys(eph_secret, host_eph, &transcript).unwrap();
    let send = Direction::new(&i2r);
    let recv = Direction::new(&r2i);

    let init_digest = hash(&[label("octopus-remote/1 auth initiator"), &transcript, &client_public]);
    let sig: p256::ecdsa::Signature = signer.sign_prehash(&init_digest).unwrap();
    let name = b"octexec";
    let mut proof = Vec::new();
    proof.extend_from_slice(&client_public);
    proof.extend_from_slice(&sig.to_bytes());
    proof.push(1); // Desktop
    proof.push(name.len() as u8);
    proof.extend_from_slice(name);
    proof.push(0); // empty pairing token
    let sealed = send.seal(&proof, &transcript);
    let mut m3 = vec![0x03u8];
    m3.extend_from_slice(&eph_pub);
    m3.extend_from_slice(&nonce);
    m3.extend_from_slice(&sealed);
    ws.send(0x2, &m3).await.unwrap();

    let m4 = read_record(&mut ws, &recv).await.unwrap_or_else(|e| {
        eprintln!("[FAIL] M4: {e}");
        std::process::exit(1);
    });
    if m4.len() < 4 || m4[0] != 0x04 {
        eprintln!("[FAIL] malformed M4");
        std::process::exit(1);
    }
    if m4[1] != 0 {
        eprintln!("[FAIL] handshake rejected, status={} (0=accepted,2=unknown,5=wrong password)", m4[1]);
        std::process::exit(1);
    }
    eprintln!("[ok] authenticated to {host}:{port}, SAS={}", compute_sas(&transcript, &client_public));

    // Minimal P0/P1 sanity checks through the same channel.
    send_request(&mut ws, &send, 1, "hello", json!({
        "protocol":1,"minProtocol":1,"maxProtocol":2,"appVersion":"octexec/1",
        "capabilities":[],"terminalBuild":"octexec-build"
    })).await;
    let hello = read_response(&mut ws, &recv, 1).await.unwrap_or_else(|e| {
        eprintln!("[FAIL] hello: {e}"); std::process::exit(1);
    });
    eprintln!("[ok] hello -> v{}", hello["result"]["protocol"]);

    send_request(&mut ws, &send, 2, "project/list", json!({})).await;
    let projects = read_response(&mut ws, &recv, 2).await.unwrap_or_else(|e| {
        eprintln!("[FAIL] project/list: {e}"); std::process::exit(1);
    });
    let n = projects["result"]["projects"].as_array().map(|a| a.len()).unwrap_or(0);
    eprintln!("[ok] project/list -> {n} project(s)");

    send_request(&mut ws, &send, 3, "item/create", json!({"projectId":"default","kind":"terminal","title":"octexec"})).await;
    let item = read_response(&mut ws, &recv, 3).await.unwrap_or_else(|e| {
        eprintln!("[FAIL] item/create: {e}"); std::process::exit(1);
    });
    let item_id = item["result"]["id"].as_str().unwrap_or("").to_string();

    send_request(&mut ws, &send, 4, "session/attach", json!({
        "itemId":item_id,"channel":7,"columns":120,"rows":32,"snapshot":"vt","claimSize":true
    })).await;
    let attached = read_response(&mut ws, &recv, 4).await.unwrap_or_else(|e| {
        eprintln!("[FAIL] session/attach: {e}"); std::process::exit(1);
    });
    eprintln!("[ok] session/attach -> running={}", attached["result"]["isRunning"]);

    // Remote terminal: run the command, append a marker so we know it finished.
    let cmdline = format!("{} & echo {}\r", command, marker);
    let input = Frame::new(FT_INPUT, 7, cmdline.into_bytes()).encode();
    ws.send(0x2, &send.seal(&input, &[])).await.unwrap();

    let deadline = tokio::time::Instant::now() + Duration::from_secs(25);
    let mut out = Vec::new();
    let mut done = false;
    while tokio::time::Instant::now() < deadline {
        let frame = match read_frame(&mut ws, &recv).await { Ok(f) => f, Err(_) => break };
        if frame.typ == FT_OUTPUT && frame.channel == 7 && frame.payload.len() > 8 {
            out.extend_from_slice(&frame.payload[8..]);
            if String::from_utf8_lossy(&out).matches(&marker).count() >= 2 {
                done = true;
                break;
            }
        }
    }
    let text = String::from_utf8_lossy(&out);
    // The first marker is part of the terminal's echo of our input line;
    // real command output sits between the first and second markers.
    let segments: Vec<&str> = text.split(&marker).collect();
    let shown = if segments.len() >= 2 { segments[1] } else { segments[0] };
    print!("{shown}");
    if !done {
        eprintln!("[warn] command marker not seen within 25s (partial output shown)");
    }
}
