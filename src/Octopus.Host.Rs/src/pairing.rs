//! Pairing link `octopus://pair?v=1&id&fp&t&n&a` and the one-time pairing window.
//! Mirrors `PairingLink.cs` and `RemoteHostService.PairingWindow` from the C# repo.

use base64::engine::general_purpose::URL_SAFE_NO_PAD as B64URL;
use base64::Engine;
use std::sync::Mutex;
use std::time::{Duration, Instant};

pub const WINDOW_DURATION: Duration = Duration::from_secs(5 * 60);
pub const MAX_ATTEMPTS: u32 = 3;
pub const TOKEN_LEN: usize = 16;

/// A parsed pairing link. `fp` is the *host's* public-key fingerprint.
#[derive(Clone, Debug)]
pub struct PairingLink {
    pub device_id: String,
    pub fingerprint: [u8; 32],
    pub token: Vec<u8>,
    pub name: String,
    pub addresses: Vec<String>,
}

/// Parse a link, tolerating whitespace inserted by chat apps. `None` for unknown
/// versions or incomplete/invalid fields (same rules as PairingLink.TryParse).
pub fn parse_link(text: &str) -> Option<PairingLink> {
    let cleaned: String = text.trim().trim_matches(['<', '>', '"', '\'']).chars()
        .filter(|c| !c.is_whitespace()).collect();
    let rest = cleaned
        .strip_prefix("octopus://pair?")
        .or_else(|| cleaned.strip_prefix("octopus://pair/?"))
        .or_else(|| cleaned.strip_prefix("OCTOPUS://PAIR?"))
        .or_else(|| cleaned.strip_prefix("OCTOPUS://PAIR/?"))?;
    let mut version = None;
    let mut id = None;
    let mut name = None;
    let mut fp = None;
    let mut token = None;
    let mut addresses = Vec::new();
    for pair in rest.split('&').filter(|p| !p.is_empty()) {
        let cut = pair.find('=')?;
        if cut == 0 {
            return None;
        }
        let key = &pair[..cut];
        let value = percent_decode(&pair[cut + 1..]);
        match key {
            "v" => version = Some(value),
            "id" => id = Some(value),
            "n" => name = Some(value),
            "a" => addresses.push(value),
            "fp" => fp = Some(decode_b64(&value)?),
            "t" => token = Some(decode_b64(&value)?),
            _ => {}
        }
    }
    if version.as_deref() != Some("1") || id.as_deref().unwrap_or("").is_empty() {
        return None;
    }
    let fp: [u8; 32] = fp?.try_into().ok()?;
    let token = token?;
    if token.is_empty() || token.len() > 32 {
        return None;
    }
    Some(PairingLink {
        device_id: id?,
        fingerprint: fp,
        token,
        name: name.unwrap_or_default(),
        addresses,
    })
}

/// Build the link text. Addresses are percent-encoded and appended as `&a=`.
pub fn format_link(
    device_id: &str,
    fingerprint: &[u8; 32],
    token: &[u8],
    name: &str,
    addresses: &[String],
) -> String {
    let mut s = format!(
        "octopus://pair?v=1&id={}&fp={}&t={}&n={}",
        device_id,
        B64URL.encode(fingerprint),
        B64URL.encode(token),
        percent_encode(name)
    );
    for a in addresses {
        s.push_str("&a=");
        s.push_str(&percent_encode(a));
    }
    s
}

fn decode_b64(s: &str) -> Option<Vec<u8>> {
    B64URL.decode(s).ok()
}

fn percent_encode(s: &str) -> String {
    let mut out = String::with_capacity(s.len());
    for b in s.bytes() {
        match b {
            b'A'..=b'Z' | b'a'..=b'z' | b'0'..=b'9' | b'-' | b'_' | b'.' | b'~' => {
                out.push(b as char)
            }
            _ => out.push_str(&format!("%{b:02X}")),
        }
    }
    out
}

fn percent_decode(s: &str) -> String {
    let bytes = s.as_bytes();
    let mut out = Vec::with_capacity(bytes.len());
    let mut i = 0;
    while i < bytes.len() {
        if bytes[i] == b'%' && i + 2 < bytes.len() {
            if let (Some(h), Some(l)) = (hexval(bytes[i + 1]), hexval(bytes[i + 2])) {
                out.push((h << 4) | l);
                i += 3;
                continue;
            }
        }
        out.push(bytes[i]);
        i += 1;
    }
    String::from_utf8_lossy(&out).into_owned()
}

fn hexval(b: u8) -> Option<u8> {
    match b {
        b'0'..=b'9' => Some(b - b'0'),
        b'a'..=b'f' => Some(b - b'a' + 10),
        b'A'..=b'F' => Some(b - b'A' + 10),
        _ => None,
    }
}

/// One-time pairing token with a 5-minute / 3-attempt window.
pub struct PairingWindow {
    token: Option<[u8; TOKEN_LEN]>,
    expires_at: Instant,
    attempts: u32,
}

impl PairingWindow {
    pub fn new() -> Self {
        Self {
            token: Some(crate::crypto::random_bytes::<TOKEN_LEN>()),
            expires_at: Instant::now() + WINDOW_DURATION,
            attempts: 0,
        }
    }

    pub fn token(&self) -> Option<[u8; TOKEN_LEN]> {
        self.token
    }

    pub fn is_open(&self) -> bool {
        self.token.is_some() && Instant::now() < self.expires_at
    }

    /// Constant-time check. A hit consumes the token; misses are capped at 3.
    /// Returns true only when the token is valid and still unused.
    pub fn try_token(&mut self, offered: &[u8]) -> bool {
        if !self.is_open() {
            return false;
        }
        if let Some(token) = self.token {
            if crate::crypto::constant_time_eq(&token, offered) {
                self.token = None;
                return true;
            }
        }
        if self.attempts >= MAX_ATTEMPTS {
            self.token = None; // closed after too many wrong tries
            return false;
        }
        self.attempts += 1;
        false
    }
}

/// Shared window used by the accept policy.
pub type SharedWindow = Arc<Mutex<PairingWindow>>;
use std::sync::Arc;

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn roundtrip_link() {
        let id = "abc123";
        let fp = [7u8; 32];
        let token = [9u8; 16];
        let link = format_link(id, &fp, &token, "My Host", &["127.0.0.1:47600".into()]);
        let parsed = parse_link(&link).unwrap();
        assert_eq!(parsed.device_id, id);
        assert_eq!(parsed.fingerprint, fp);
        assert_eq!(parsed.token, token.to_vec());
        assert_eq!(parsed.name, "My Host");
        assert_eq!(parsed.addresses, vec!["127.0.0.1:47600"]);
    }

    #[test]
    fn rejects_bad_links() {
        assert!(parse_link("octopus://pair?v=2&id=x").is_none());
        assert!(parse_link("octopus://pair?v=1&id=x").is_none());
        assert!(parse_link("http://pair?v=1&id=x").is_none());
    }

    #[test]
    fn token_one_shot_and_attempt_cap() {
        let mut w = PairingWindow::new();
        let token = w.token().unwrap();
        assert!(w.try_token(&token));
        assert!(!w.try_token(&token)); // consumed
        let mut w2 = PairingWindow::new();
        for _ in 0..3 {
            assert!(!w2.try_token(&[0u8; 16]));
        }
        assert!(!w2.try_token(&[0u8; 16])); // closed after 3 misses
    }
}
