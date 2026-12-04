//! Relay cloud enrollment, token refresh and token persistence.
//!
//! Wire format follows `PROTOCOL-SPEC.md` §3.7 and the C# reference in
//! `src/Octopus.Remote/Relay/RelayAccount.cs`:
//!   - `POST /v1/auth/cloud-enroll`  {token, publicKey, signature, deviceName, platform, appVersion}
//!   - `POST /v1/auth/token`         {grantType:"refresh_token", refreshToken}
//!   - `GET  /v1/devices`            Bearer access token -> {devices:[{id,...}]}
//!   - `POST /v1/tunnels`            {hostDeviceId} -> 201 {tunnel}

use crate::crypto::{self, Identity};
use crate::http::{self, Url};
use base64::engine::general_purpose::STANDARD as B64;
use base64::Engine;
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::fs;
use std::path::{Path, PathBuf};
use std::time::{SystemTime, UNIX_EPOCH};

const CLOUD_ENROLL_LABEL: &[u8] = b"octopus-relay/1 cloud-enroll\n";
const PLATFORM: &str = "Windows";
const APP_VERSION: &str = "octopus-host-rs/0.1.0";

#[derive(Clone, Default, Serialize, Deserialize)]
pub struct Tokens {
    pub device_id: String,
    pub access_token: String,
    pub refresh_token: String,
    /// Unix seconds. 0 means the relay did not tell us.
    #[serde(default)]
    pub access_expires_at: u64,
    #[serde(default)]
    pub account_id: String,
}

fn now_secs() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_secs())
        .unwrap_or(0)
}

pub struct TokenStore {
    pub data_dir: PathBuf,
}

impl TokenStore {
    pub fn new(data_dir: PathBuf) -> Self {
        Self { data_dir }
    }

    /// Tokens live under `OCTOPUS_DATA_DIR/remote/tokens.json`, never next to
    /// the device key or the paired-device list.
    pub fn path(&self) -> PathBuf {
        self.data_dir.join("remote").join("tokens.json")
    }

    pub fn load(&self) -> Option<Tokens> {
        let text = fs::read_to_string(self.path()).ok()?;
        serde_json::from_str(&text).ok()
    }

    pub fn save(&self, tokens: &Tokens) -> Result<(), String> {
        let path = self.path();
        if let Some(parent) = path.parent() {
            fs::create_dir_all(parent).map_err(|e| format!("create remote dir: {e}"))?;
            #[cfg(unix)]
            {
                use std::os::unix::fs::PermissionsExt;
                let _ = fs::set_permissions(parent, fs::Permissions::from_mode(0o700));
            }
        }
        let text = serde_json::to_string_pretty(tokens).map_err(|e| format!("serialize tokens: {e}"))?;
        let tmp = path.with_extension("json.tmp");
        fs::write(&tmp, text).map_err(|e| format!("write tokens: {e}"))?;
        restrict_permissions(&tmp);
        fs::rename(&tmp, &path).map_err(|e| format!("rename tokens: {e}"))?;
        restrict_permissions(&path);
        Ok(())
    }
}

/// Make a secret file readable only by the current user (mode 0600 on Unix,
/// an ACL with inheritance removed and a single explicit grant on Windows).
fn restrict_permissions(path: &Path) {
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        if let Err(e) = fs::set_permissions(path, fs::Permissions::from_mode(0o600)) {
            eprintln!("[relay] warn: cannot set 0600 on {}: {e}", path.display());
        }
    }
    #[cfg(windows)]
    {
        let user = std::env::var("USERNAME").unwrap_or_default();
        if !user.is_empty() {
            let grant = format!("{user}:(F)");
            let result = std::process::Command::new("icacls")
                .arg(path)
                .arg("/inheritance:r")
                .arg("/grant:r")
                .arg(&grant)
                .output();
            match result {
                Ok(out) if out.status.success() => {}
                Ok(out) => eprintln!(
                    "[relay] warn: icacls on {} failed: {}",
                    path.display(),
                    String::from_utf8_lossy(&out.stderr).trim()
                ),
                Err(e) => eprintln!("[relay] warn: cannot run icacls: {e}"),
            }
        }
    }
}

fn parse_tokens(status: u16, bytes: &[u8]) -> Result<Tokens, String> {
    let value: Value = serde_json::from_slice(bytes).unwrap_or(Value::Null);
    if status == 401 || status == 403 {
        return Err(format!(
            "relay rejected credentials ({status}): {}",
            value.get("error").and_then(Value::as_str).unwrap_or("unauthorized")
        ));
    }
    if status != 200 {
        return Err(format!("relay answered {status} to token request"));
    }
    let access = value
        .get("accessToken")
        .and_then(Value::as_str)
        .ok_or("relay response has no accessToken")?;
    let refresh = value
        .get("refreshToken")
        .and_then(Value::as_str)
        .ok_or("relay response has no refreshToken")?;
    let expires_in = value.get("expiresIn").and_then(Value::as_i64).unwrap_or(0);
    let account_id = value
        .get("account")
        .and_then(|a| a.get("id"))
        .and_then(Value::as_str)
        .unwrap_or("")
        .to_string();
    Ok(Tokens {
        device_id: String::new(),
        access_token: access.to_string(),
        refresh_token: refresh.to_string(),
        access_expires_at: if expires_in > 0 {
            now_secs() + expires_in as u64
        } else {
            0
        },
        account_id,
    })
}

/// Redeem a single-use enrollment token. The signature is over the token
/// bytes themselves, so a relay cannot reuse it for a channel handshake.
pub async fn enroll(
    url: &Url,
    identity: &Identity,
    device_name: &str,
    enroll_token: &str,
) -> Result<Tokens, String> {
    let digest = crypto::sha256(&[CLOUD_ENROLL_LABEL, enroll_token.as_bytes()]);
    let body = json!({
        "token": enroll_token,
        "publicKey": B64.encode(identity.public),
        "signature": B64.encode(identity.sign(&digest)),
        "deviceName": device_name,
        "platform": PLATFORM,
        "appVersion": APP_VERSION,
    });
    let (status, bytes) = http::post_json(url, &url.endpoint("v1/auth/cloud-enroll"), None, &body).await?;
    let mut tokens = parse_tokens(status, &bytes)?;
    tokens.device_id = identity.device_id.clone();
    Ok(tokens)
}

pub async fn refresh(url: &Url, refresh_token: &str) -> Result<Tokens, String> {
    let body = json!({
        "grantType": "refresh_token",
        "refreshToken": refresh_token,
    });
    let (status, bytes) = http::post_json(url, &url.endpoint("v1/auth/token"), None, &body).await?;
    parse_tokens(status, &bytes)
}

/// Get a usable token pair: persisted refresh token first, enrollment token
/// only as fallback (first run or after the refresh token was revoked).
pub async fn obtain(
    url: &Url,
    identity: &Identity,
    device_name: &str,
    store: &TokenStore,
    enroll_token: Option<&str>,
) -> Result<Tokens, String> {
    if let Some(saved) = store.load() {
        if !saved.refresh_token.is_empty() {
            match refresh(url, &saved.refresh_token).await {
                Ok(mut next) => {
                    next.device_id = identity.device_id.clone();
                    store.save(&next)?;
                    return Ok(next);
                }
                Err(e) => eprintln!("[relay] refresh token rejected ({e}); trying enrollment token"),
            }
        }
    }
    let token = enroll_token.ok_or(
        "no usable refresh token and OCTOPUS_ENROLL_TOKEN is not set",
    )?;
    let tokens = enroll(url, identity, device_name, token).await?;
    store.save(&tokens)?;
    Ok(tokens)
}

/// Renew the access token in place. Called when a link fails with 401/403 or
/// shortly before expiry.
pub async fn renew(
    url: &Url,
    tokens: &mut Tokens,
    store: &TokenStore,
    identity: &Identity,
    device_name: &str,
    enroll_token: Option<&str>,
) -> Result<(), String> {
    if !tokens.refresh_token.is_empty() {
        match refresh(url, &tokens.refresh_token).await {
            Ok(mut next) => {
                next.device_id = identity.device_id.clone();
                *tokens = next;
                store.save(tokens)?;
                return Ok(());
            }
            Err(e) => eprintln!("[relay] refresh failed: {e}"),
        }
    }
    let token = enroll_token.ok_or("cannot renew: no refresh token and no OCTOPUS_ENROLL_TOKEN")?;
    *tokens = enroll(url, identity, device_name, token).await?;
    store.save(tokens)?;
    Ok(())
}

/// Device ids of every device signed in to the same account, as reported by
/// the relay. These are base32 ids of exactly the form our trust store uses.
pub async fn list_devices(url: &Url, access_token: &str) -> Result<Vec<String>, String> {
    let (status, bytes) =
        http::get_json(url, &url.endpoint("v1/devices"), Some(access_token)).await?;
    if status != 200 {
        return Err(format!("GET /v1/devices answered {status}"));
    }
    let value: Value = serde_json::from_slice(&bytes).map_err(|e| format!("bad /v1/devices JSON: {e}"))?;
    let devices = value
        .get("devices")
        .and_then(Value::as_array)
        .ok_or("/v1/devices has no devices array")?;
    Ok(devices
        .iter()
        .filter_map(|d| d.get("id").and_then(Value::as_str))
        .filter(|id| id.len() == 26 && id.chars().all(|c| c.is_ascii_alphanumeric()))
        .map(str::to_string)
        .collect())
}

/// Ask the relay for a tunnel to a host. This is the *device* side of §1.3 and
/// is exposed here so the mock relay can exercise the exact request format;
/// the host waits for the relay's `connect` event instead.
pub async fn open_tunnel(
    url: &Url,
    access_token: &str,
    host_device_id: &str,
) -> Result<String, String> {
    let body = json!({ "hostDeviceId": host_device_id });
    let (status, bytes) =
        http::post_json(url, &url.endpoint("v1/tunnels"), Some(access_token), &body).await?;
    let value: Value = serde_json::from_slice(&bytes).unwrap_or(Value::Null);
    match status {
        201 => value
            .get("tunnel")
            .and_then(Value::as_str)
            .map(str::to_string)
            .ok_or("201 response has no tunnel id".into()),
        202 => Err("relay is waking the host (202 starting)".into()),
        401 | 403 => Err("relay refused the access token".into()),
        404 => Err("host is not connected to the relay".into()),
        _ => Err(format!("POST /v1/tunnels answered {status}")),
    }
}
