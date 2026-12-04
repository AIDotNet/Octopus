//! Relay host link: standing `v1/host` WebSocket with challenge-register,
//! tunnel fan-out, account device trust and automatic reconnection.
//!
//! The tunnel reuses the LAN code path verbatim: `rpc::run_stream` performs the
//! exact same §1.2 M1–M4 handshake and AES-GCM framing, only the transport is a
//! `wss://v1/tunnel/<id>?role=host` socket instead of a LAN TCP socket.

use crate::channel::Policy;
use crate::cloud::{self, TokenStore, Tokens};
use crate::crypto::{self, Identity};
use crate::http::Url;
use crate::pairing::PairingWindow;
use crate::storage::Storage;
use crate::tls;
use crate::ws::{OutMsg, WsStream};
use base64::engine::general_purpose::STANDARD as B64;
use base64::Engine;
use serde_json::{json, Value};
use std::path::PathBuf;
use std::sync::{Arc, Mutex};
use std::time::Duration;

const REGISTRATION_LABEL: &[u8] = b"octopus-relay/1 host\n";

#[derive(Clone)]
pub struct Config {
    pub url: Url,
    pub data_dir: PathBuf,
    pub identity: Arc<Identity>,
    pub host_name: String,
    pub password: Option<String>,
    pub allow_all: bool,
    pub shell: String,
    pub cwd: PathBuf,
    pub enroll_token: Option<String>,
    /// `OCTOPUS_CLOUD_TRUST_ACCOUNT`, default true.
    pub trust_account: bool,
}

/// Run the relay link forever, reconnecting with backoff. Returns only on a
/// fatal configuration error (e.g. no token and no enrollment token).
pub async fn run(config: Config) -> Result<(), String> {
    let store = TokenStore::new(config.data_dir.clone());
    let mut tokens = cloud::obtain(
        &config.url,
        &config.identity,
        &config.host_name,
        &store,
        config.enroll_token.as_deref(),
    )
    .await?;
    let mut failures = 0u32;
    loop {
        if tokens.access_token.is_empty()
            || (tokens.access_expires_at != 0
                && tokens.access_expires_at < now_secs() + 30)
        {
            if let Err(e) = cloud::renew(
                &config.url,
                &mut tokens,
                &store,
                &config.identity,
                &config.host_name,
                config.enroll_token.as_deref(),
            )
            .await
            {
                eprintln!("[relay] cannot renew access token: {e}");
            }
        }
        match link_once(&config, &store, &mut tokens).await {
            Ok(()) => failures = 0,
            Err(e) => {
                eprintln!("[relay] host link failed: {e}");
                failures += 1;
                let lower = e.to_ascii_lowercase();
                if lower.contains("401") || lower.contains("403") || lower.contains("unauthorized") {
                    tokens.access_token.clear();
                }
            }
        }
        let pauses = [1u64, 2, 5, 10, 30, 60];
        let pause = pauses[(failures as usize).saturating_sub(1).min(pauses.len() - 1)];
        tokio::time::sleep(Duration::from_secs(pause)).await;
    }
}

fn now_secs() -> u64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_secs())
        .unwrap_or(0)
}

async fn connect_ws(config: &Config, path: &str, token: &str) -> Result<WsStream, String> {
    let stream = tls::connect(&config.url.host, config.url.port, config.url.is_tls()).await?;
    WsStream::connect_client(
        stream,
        &config.url.host_header(),
        &config.url.endpoint(path),
        Some(token),
    )
    .await
}

async fn link_once(
    config: &Config,
    _store: &TokenStore,
    tokens: &mut Tokens,
) -> Result<(), String> {
    let ws = connect_ws(config, "v1/host", &tokens.access_token).await?;
    let (mut reader, mut writer) = ws.split();
    let (out_tx, mut out_rx) = tokio::sync::mpsc::unbounded_channel::<OutMsg>();
    let writer_task = tokio::spawn(async move {
        while let Some(msg) = out_rx.recv().await {
            if writer.send(msg).await.is_err() {
                break;
            }
        }
    });

    let result = async {
        // challenge: {"type":"challenge","nonce":"<base64 of 32 bytes>"}
        let raw = reader
            .recv_message(Some(&out_tx))
            .await
            .ok_or("relay closed before challenge")?;
        let challenge: Value =
            serde_json::from_slice(&raw).map_err(|e| format!("bad challenge JSON: {e}"))?;
        if challenge.get("type").and_then(Value::as_str) != Some("challenge") {
            return Err("relay did not send a challenge".into());
        }
        let nonce = B64
            .decode(challenge.get("nonce").and_then(Value::as_str).unwrap_or(""))
            .map_err(|e| format!("bad challenge nonce: {e}"))?;
        if nonce.len() != 32 {
            return Err(format!("relay nonce is {} bytes, expected 32", nonce.len()));
        }
        let digest = crypto::sha256(&[REGISTRATION_LABEL, &nonce]);
        let mut features = Vec::new();
        if config.password.is_some() {
            features.push("password-access");
        }
        let register = json!({
            "type": "register",
            "publicKey": B64.encode(config.identity.public),
            "name": config.host_name,
            "signature": B64.encode(config.identity.sign(&digest)),
            "features": features,
        });
        let text = serde_json::to_vec(&register).map_err(|e| format!("serialize register: {e}"))?;
        out_tx
            .send(OutMsg::Text(text))
            .map_err(|_| "host link writer died".to_string())?;

        // registered: {"type":"registered","deviceId":"..."}
        let raw = reader
            .recv_message(Some(&out_tx))
            .await
            .ok_or("relay closed before registered")?;
        let answer: Value =
            serde_json::from_slice(&raw).map_err(|e| format!("bad registered JSON: {e}"))?;
        if answer.get("type").and_then(Value::as_str) != Some("registered") {
            return Err(format!(
                "registration refused: {}",
                answer.get("error").and_then(Value::as_str).unwrap_or("unknown")
            ));
        }
        let device_id = answer.get("deviceId").and_then(Value::as_str).unwrap_or("");
        if device_id != config.identity.device_id {
            return Err(format!(
                "relay registered us as {device_id:?}, expected {:?}",
                config.identity.device_id
            ));
        }
        println!("[relay] registered as {device_id} via {}", config.url.host);

        // Account device trust: id from the relay is the same base32 id the
        // secure-channel policy uses, so we can feed it straight into storage.
        if config.trust_account {
            match cloud::list_devices(&config.url, &tokens.access_token).await {
                Ok(ids) => {
                    let storage = Storage::new(config.data_dir.clone());
                    for id in ids {
                        storage.add_paired(&id, "relay-account-device");
                    }
                    println!("[relay] account device trust list refreshed");
                }
                Err(e) => eprintln!("[relay] GET /v1/devices failed: {e}"),
            }
        }

        loop {
            let raw = reader
                .recv_message(Some(&out_tx))
                .await
                .ok_or("relay closed the host link")?;
            let msg: Value = match serde_json::from_slice(&raw) {
                Ok(v) => v,
                Err(_) => continue,
            };
            match msg.get("type").and_then(Value::as_str) {
                Some("connect") => {
                    let tunnel = msg.get("tunnel").and_then(Value::as_str).unwrap_or("");
                    if !is_tunnel_id(tunnel) {
                        eprintln!("[relay] ignoring malformed tunnel id {tunnel:?}");
                        continue;
                    }
                    let cfg = config.clone();
                    let token = tokens.access_token.clone();
                    let id = tunnel.to_string();
                    tokio::spawn(async move {
                        if let Err(e) = serve_tunnel(cfg, &id, token).await {
                            eprintln!("[relay] tunnel {id}: {e}");
                        }
                    });
                }
                Some("device-removed") => {
                    let id = msg.get("deviceId").and_then(Value::as_str).unwrap_or("");
                    if !id.is_empty() {
                        let storage = Storage::new(config.data_dir.clone());
                        if storage.remove_paired(id) {
                            println!("[relay] device-removed: revoked {id}");
                        }
                    }
                }
                Some("idle-warning") => {}
                _ => {}
            }
        }
    }
    .await;

    drop(out_tx);
    let _ = writer_task.await;
    result
}

fn is_tunnel_id(id: &str) -> bool {
    id.len() >= 16 && id.len() <= 64 && id.chars().all(|c| c.is_ascii_alphanumeric())
}

async fn serve_tunnel(config: Config, tunnel: &str, token: String) -> Result<(), String> {
    let path = format!("v1/tunnel/{tunnel}?role=host");
    let ws = connect_ws(&config, &path, &token).await?;
    let (reader, writer) = ws.split();

    let storage = Storage::new(config.data_dir.clone());
    let paired_ids = storage.load_paired_ids();
    // The relay already authenticated the account; the device still proves its
    // key in the M1–M4 handshake, and account-trusted ids are in paired_ids.
    let policy = Policy {
        password: config.password.clone(),
        paired_ids,
        allow_all: config.allow_all,
        pairing: Some(Arc::new(Mutex::new(PairingWindow::new()))),
    };
    let opts = crate::rpc::Options {
        identity: config.identity.clone(),
        host_name: config.host_name.clone(),
        data_dir: config.data_dir.clone(),
        cwd: config.cwd.clone(),
        policy,
        shell: config.shell.clone(),
    };
    println!("[relay] serving tunnel {tunnel}");
    let result = crate::rpc::run_stream((reader, writer), opts).await;
    println!("[relay] tunnel {tunnel} closed");
    result
}
