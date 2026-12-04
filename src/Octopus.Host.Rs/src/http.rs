//! Minimal HTTP/1.1 client for relay endpoints (cloud-enroll, token, devices, tunnels).
//!
//! Deliberately hand-written on top of `tokio-rustls` rather than pulling in
//! reqwest/hyper: it keeps the release binary small and hands us the very same
//! `AnyStream` that the WebSocket client needs for `wss://`.

use crate::tls::{connect, AnyStream};
use tokio::io::{AsyncReadExt, AsyncWriteExt};

#[derive(Clone, Debug)]
pub struct Url {
    pub scheme: String,
    pub host: String,
    pub port: u16,
    pub path: String,
}

pub fn parse_url(url: &str) -> Result<Url, String> {
    let (scheme, rest) = url
        .split_once("://")
        .ok_or("relay URL must be absolute (http:// or https://)")?;
    let scheme = scheme.trim().to_ascii_lowercase();
    if scheme != "http" && scheme != "https" {
        return Err(format!("unsupported relay URL scheme: {scheme}"));
    }
    let default_port = if scheme == "https" { 443 } else { 80 };
    let rest = rest.split(['#', '?']).next().unwrap_or(rest);
    let (authority, path) = match rest.find('/') {
        Some(i) => (&rest[..i], &rest[i..]),
        None => (rest, "/"),
    };
    let (host, port) = match authority.rsplit_once(':') {
        Some((h, p)) if !p.is_empty() && p.chars().all(|c| c.is_ascii_digit()) => {
            (h.to_string(), p.parse::<u16>().map_err(|e| format!("bad port: {e}"))?)
        }
        _ => (authority.to_string(), default_port),
    };
    if host.is_empty() {
        return Err("relay URL has no host".into());
    }
    Ok(Url {
        scheme,
        host,
        port,
        path: path.to_string(),
    })
}

impl Url {
    /// Build an absolute path for a relative endpoint such as `v1/auth/token`.
    pub fn endpoint(&self, relative: &str) -> String {
        let base = self.path.trim_end_matches('/');
        let suffix = relative.trim_start_matches('/');
        if base.is_empty() || base == "/" {
            format!("/{suffix}")
        } else {
            format!("{base}/{suffix}")
        }
    }

    pub fn is_tls(&self) -> bool {
        self.scheme == "https"
    }

    pub fn ws_scheme(&self) -> &'static str {
        if self.is_tls() { "wss" } else { "ws" }
    }

    /// The `Host` header value, including a non-default port.
    pub fn host_header(&self) -> String {
        let default = if self.is_tls() { 443 } else { 80 };
        if self.port == default {
            self.host.clone()
        } else {
            format!("{}:{}", self.host, self.port)
        }
    }
}

/// Perform one HTTP request. Returns `(status_code, body_bytes)`.
pub async fn request(
    url: &Url,
    method: &str,
    path: &str,
    token: Option<&str>,
    body: Option<&[u8]>,
) -> Result<(u16, Vec<u8>), String> {
    let mut stream = connect(&url.host, url.port, url.is_tls()).await?;

    let mut req = format!(
        "{method} {path} HTTP/1.1\r\nHost: {}\r\nUser-Agent: octopus-host-rs/0.1.0\r\nAccept: application/json\r\n",
        url.host_header()
    );
    if let Some(t) = token {
        req.push_str(&format!("Authorization: Bearer {t}\r\n"));
    }
    if let Some(b) = body {
        req.push_str(&format!(
            "Content-Type: application/json\r\nContent-Length: {}\r\n",
            b.len()
        ));
    }
    req.push_str("Connection: close\r\n\r\n");
    stream
        .write_all(req.as_bytes())
        .await
        .map_err(|e| format!("write HTTP request: {e}"))?;
    if let Some(b) = body {
        stream
            .write_all(b)
            .await
            .map_err(|e| format!("write HTTP body: {e}"))?;
    }
    stream
        .flush()
        .await
        .map_err(|e| format!("flush HTTP request: {e}"))?;

    let mut buf = Vec::new();
    let head_end = loop {
        if let Some(p) = buf.windows(4).position(|w| w == b"\r\n\r\n") {
            break p + 4;
        }
        let mut tmp = [0u8; 8192];
        let n = stream
            .read(&mut tmp)
            .await
            .map_err(|e| format!("read HTTP response: {e}"))?;
        if n == 0 {
            return Err("connection closed before HTTP response headers".into());
        }
        buf.extend_from_slice(&tmp[..n]);
        if buf.len() > 256 * 1024 {
            return Err("HTTP response headers too large".into());
        }
    };
    let head = String::from_utf8_lossy(&buf[..head_end]).to_string();
    let status = head
        .lines()
        .next()
        .and_then(|line| line.split_whitespace().nth(1))
        .and_then(|s| s.parse::<u16>().ok())
        .ok_or("malformed HTTP status line")?;

    let mut content_length = None;
    let mut chunked = false;
    for line in head.lines().skip(1) {
        if let Some((k, v)) = line.split_once(':') {
            let key = k.trim().to_ascii_lowercase();
            let val = v.trim();
            if key == "content-length" {
                content_length = val.parse::<usize>().ok();
            } else if key == "transfer-encoding" && val.to_ascii_lowercase().contains("chunked") {
                chunked = true;
            }
        }
    }

    let mut rest = buf[head_end..].to_vec();
    let body = if chunked {
        read_chunked(&mut stream, &mut rest).await?
    } else if let Some(n) = content_length {
        while rest.len() < n {
            read_more(&mut stream, &mut rest).await?;
        }
        rest.truncate(n);
        rest
    } else {
        // `Connection: close` makes EOF a valid body delimiter.
        loop {
            let mut tmp = [0u8; 8192];
            let got = stream
                .read(&mut tmp)
                .await
                .map_err(|e| format!("read HTTP body: {e}"))?;
            if got == 0 {
                break;
            }
            rest.extend_from_slice(&tmp[..got]);
            if rest.len() > 4 * 1024 * 1024 {
                return Err("HTTP response body too large".into());
            }
        }
        rest
    };
    Ok((status, body))
}

async fn read_more(stream: &mut AnyStream, buf: &mut Vec<u8>) -> Result<(), String> {
    let mut tmp = [0u8; 8192];
    let n = stream
        .read(&mut tmp)
        .await
        .map_err(|e| format!("read HTTP body: {e}"))?;
    if n == 0 {
        return Err("connection closed before HTTP body completed".into());
    }
    buf.extend_from_slice(&tmp[..n]);
    Ok(())
}

async fn read_chunked(stream: &mut AnyStream, buf: &mut Vec<u8>) -> Result<Vec<u8>, String> {
    let mut out = Vec::new();
    loop {
        let line_end = loop {
            if let Some(p) = buf.windows(2).position(|w| w == b"\r\n") {
                break p;
            }
            read_more(stream, buf).await?;
        };
        let size_text = String::from_utf8_lossy(&buf[..line_end]);
        let size_part = size_text.trim().split(';').next().unwrap_or("0");
        let size = usize::from_str_radix(size_part, 16)
            .map_err(|e| format!("bad chunk size {size_part:?}: {e}"))?;
        buf.drain(..line_end + 2);
        if size == 0 {
            break;
        }
        while buf.len() < size + 2 {
            read_more(stream, buf).await?;
        }
        out.extend_from_slice(&buf[..size]);
        buf.drain(..size + 2);
    }
    Ok(out)
}

pub async fn post_json(
    url: &Url,
    path: &str,
    token: Option<&str>,
    value: &serde_json::Value,
) -> Result<(u16, Vec<u8>), String> {
    let bytes = serde_json::to_vec(value).map_err(|e| format!("serialize JSON: {e}"))?;
    request(url, "POST", path, token, Some(&bytes)).await
}

pub async fn get_json(
    url: &Url,
    path: &str,
    token: Option<&str>,
) -> Result<(u16, Vec<u8>), String> {
    request(url, "GET", path, token, None).await
}
