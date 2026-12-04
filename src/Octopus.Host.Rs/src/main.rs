//! octopus-host-rs -- minimal Rust remote host for the Octopus desktop client.
//! LAN direct connect only; protocol v1 subset. See README.md / PROGRESS.md.

mod service;

use octopus_host_rs::channel::Policy;
use octopus_host_rs::crypto::Identity;
use octopus_host_rs::pairing::{format_link, PairingWindow, SharedWindow};
use rand::{distributions::Slice, Rng};
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::time::Duration;
use tokio::net::TcpListener;

const PASSWORD_ALPHABET: &[u8] = b"ABCDEFGHJKMNPQRSTUVWXYZ23456789";

fn normalize_password(raw: &str) -> Option<String> {
    let mut s = String::new();
    for c in raw.chars() {
        if c.is_ascii_whitespace() || c == '-' {
            continue;
        }
        if !c.is_ascii_alphanumeric() {
            return None;
        }
        s.push(c.to_ascii_uppercase());
    }
    (s.len() == 8).then_some(s)
}

fn generate_password() -> String {
    let dist = Slice::new(PASSWORD_ALPHABET).unwrap();
    let mut rng = rand::thread_rng();
    (0..8)
        .map(|_| *rng.sample(dist) as char)
        .collect()
}

fn env_or(name: &str, default: &str) -> String {
    std::env::var(name).unwrap_or_else(|_| default.to_string())
}

/// Mode dispatch. No arguments = old foreground behaviour (unchanged).
fn main() {
    match std::env::args().nth(1).as_deref() {
        None => run_foreground(),
        Some("--service") => {
            if let Err(e) = service::run_service() {
                eprintln!("[fatal] service dispatcher: {e}");
                std::process::exit(1);
            }
        }
        Some("install") => {
            if let Err(e) = service::install_service() {
                eprintln!("[fatal] install: {e}");
                std::process::exit(1);
            }
        }
        Some("uninstall") => {
            if let Err(e) = service::uninstall_service() {
                eprintln!("[fatal] uninstall: {e}");
                std::process::exit(1);
            }
        }
        Some(other) => {
            eprintln!("unknown argument: {other}");
            eprintln!("usage: octopus-host-rs.exe [install|uninstall|--service]");
            std::process::exit(2);
        }
    }
}

#[tokio::main]
async fn run_foreground() {
    host_main(None).await;
}

/// The shared host loop. `shutdown` is None in foreground mode, and a shared
/// flag set by the SCM STOP handler in service mode.
async fn host_main(shutdown: Option<Arc<AtomicBool>>) {
    let port: u16 = env_or("OCTOPUS_PORT", "47600")
        .parse()
        .unwrap_or(47600);
    let data_dir = PathBuf::from(env_or(
        "OCTOPUS_DATA_DIR",
        &format!("{}\\octopus-host-rs", std::env::temp_dir().display()),
    ));
    let host_name = env_or(
        "OCTOPUS_DEVICE_NAME",
        &env_or("COMPUTERNAME", "octopus-host-rs"),
    );
    let shell = env_or("OCTOPUS_SHELL", "cmd.exe");
    let cwd = PathBuf::from(env_or("OCTOPUS_CWD", &std::env::current_dir().unwrap_or_default().display().to_string()));
    let allow_all = env_or("OCTOPUS_ALLOW_ALL", "0") == "1";

    // Relay is opt-in via OCTOPUS_RELAY_URL. LAN stays on by default for P0
    // compatibility, and is turned off by default only when running as a cloud
    // host (relay URL present), matching C# CloudHostOptions.
    let relay_url = std::env::var("OCTOPUS_RELAY_URL")
        .ok()
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty());
    let flag = |name: &str| -> Option<bool> {
        match std::env::var(name).ok().map(|s| s.trim().to_ascii_lowercase()) {
            Some(v) if v == "1" || v == "true" || v == "yes" => Some(true),
            Some(v) if v == "0" || v == "false" || v == "no" => Some(false),
            _ => None,
        }
    };
    let lan_enabled = flag("OCTOPUS_LAN_ENABLED").unwrap_or(relay_url.is_none());
    let trust_account = flag("OCTOPUS_CLOUD_TRUST_ACCOUNT").unwrap_or(true);
    let enroll_token = std::env::var("OCTOPUS_ENROLL_TOKEN")
        .ok()
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty());
    let relay_endpoint = match relay_url.as_deref() {
        Some(raw) => match octopus_host_rs::http::parse_url(raw) {
            Ok(url) => Some(url),
            Err(e) => {
                eprintln!("[fatal] OCTOPUS_RELAY_URL: {e}");
                std::process::exit(1);
            }
        },
        None => None,
    };

    let password = match std::env::var("OCTOPUS_ACCESS_PASSWORD") {
        Ok(raw) => normalize_password(&raw).unwrap_or_else(|| {
            eprintln!("[warn] OCTOPUS_ACCESS_PASSWORD is not a valid 8-character password; generating one");
            generate_password()
        }),
        Err(_) => generate_password(),
    };
    let generated = std::env::var("OCTOPUS_ACCESS_PASSWORD").is_err();

    let identity = match Identity::load_or_create(&data_dir) {
        Ok(id) => Arc::new(id),
        Err(e) => {
            eprintln!("[fatal] identity: {e}");
            std::process::exit(1);
        }
    };
    println!("octopus-host-rs 0.1.0 (LAN / relay, v1 subset)");
    println!("  device id : {}", identity.device_id);
    println!("  fingerprint: {}", hex::encode(identity.fingerprint));
    println!("  host name : {host_name}");
    println!("  data dir  : {}", data_dir.display());
    println!("  shell     : {shell}");
    println!("  cwd       : {}", cwd.display());
    if generated {
        println!("  password  : {}  (generated; set OCTOPUS_ACCESS_PASSWORD to keep it)", format_password(&password));
    } else {
        println!("  password  : {}  (from environment)", format_password(&password));
    }
    if allow_all {
        println!("  WARNING   : OCTOPUS_ALLOW_ALL=1 -- any device with a P-256 key is accepted");
    }
    if lan_enabled {
        println!("  listening : 0.0.0.0:{port}  (ws://<host-ip>:{port}/octopus/v1)");
    } else {
        println!("  listening : disabled (OCTOPUS_LAN_ENABLED=0)");
    }
    if let Some(url) = &relay_url {
        println!("  relay     : {} (enroll token {}, cloud trust {})", url,
            if enroll_token.is_some() { "set" } else { "not set" },
            if trust_account { "on" } else { "off" });
    }

    // One-time pairing link: valid 5 minutes / 3 attempts. Printed at startup
    // so it can be shared out-of-band (screen/QR/clipboard).
    let pairing: SharedWindow = Arc::new(std::sync::Mutex::new(PairingWindow::new()));
    let mut addresses = vec![format!("127.0.0.1:{port}")];
    if let Some(ip) = local_ip() {
        addresses.push(format!("{ip}:{port}"));
    }
    let link = {
        let guard = pairing.lock().unwrap();
        guard.token().map(|token| {
            format_link(
                &identity.device_id,
                &identity.fingerprint,
                &token,
                &host_name,
                &addresses,
            )
        })
    };
    if let Some(link) = link {
        println!("  pair link : {link}");
        println!("              (valid 5 min / 3 attempts, one-time token)");
    }
    println!();

    if let Some(url) = relay_endpoint.clone() {
        let cfg = octopus_host_rs::relay::Config {
            url,
            data_dir: data_dir.clone(),
            identity: identity.clone(),
            host_name: host_name.clone(),
            password: Some(password.clone()),
            allow_all,
            shell: shell.clone(),
            cwd: cwd.clone(),
            enroll_token: enroll_token.clone(),
            trust_account,
        };
        tokio::spawn(async move {
            if let Err(e) = octopus_host_rs::relay::run(cfg).await {
                eprintln!("[fatal] relay: {e}");
            }
        });
    }

    if !lan_enabled {
        println!("[relay] relay-only mode; set OCTOPUS_LAN_ENABLED=1 to also listen on LAN");
        wait_shutdown(shutdown).await;
        return;
    }

    let listener = match TcpListener::bind(("0.0.0.0", port)).await {
        Ok(l) => l,
        Err(e) => {
            eprintln!("[fatal] bind 0.0.0.0:{port}: {e}");
            std::process::exit(1);
        }
    };

    let storage = octopus_host_rs::storage::Storage::new(data_dir.clone());
    loop {
        let (socket, addr) = tokio::select! {
            _ = wait_shutdown(shutdown.clone()) => {
                println!("[service] shutdown requested; stopping listener");
                break;
            }
            accepted = listener.accept() => match accepted {
                Ok(v) => v,
                Err(e) => {
                    eprintln!("[warn] accept: {e}");
                    continue;
                }
            }
        };
        let identity = identity.clone();
        let host_name = host_name.clone();
        let data_dir = data_dir.clone();
        let cwd = cwd.clone();
        let shell = shell.clone();
        let password = password.clone();
        let paired = storage.load_paired_ids();
        let allow_all = allow_all;
        let pairing = Arc::clone(&pairing);
        tokio::spawn(async move {
            let opts = octopus_host_rs::rpc::Options {
                identity,
                host_name,
                data_dir,
                cwd,
                policy: Policy {
                    password: Some(password),
                    paired_ids: paired,
                    allow_all,
                    pairing: Some(pairing),
                },
                shell,
            };
            match octopus_host_rs::ws::WsStream::upgrade(socket).await {
                Ok(ws) => {
                    if let Err(e) = octopus_host_rs::rpc::run(ws, opts).await {
                        eprintln!("[conn {addr}] {e}");
                    }
                }
                Err(e) => eprintln!("[conn {addr}] upgrade failed: {e}"),
            }
        });
    }
}

/// Foreground: never completes. Service: completes when the SCM STOP handler
/// flips the shared flag (polled with a small interval, no extra signal deps).
async fn wait_shutdown(flag: Option<Arc<AtomicBool>>) {
    let Some(flag) = flag else {
        std::future::pending::<()>().await;
        return;
    };
    loop {
        if flag.load(Ordering::Relaxed) {
            return;
        }
        tokio::time::sleep(Duration::from_millis(200)).await;
    }
}

/// Best-effort local LAN address (no packets are actually sent).
fn local_ip() -> Option<std::net::IpAddr> {
    let s = std::net::UdpSocket::bind("0.0.0.0:0").ok()?;
    s.connect("8.8.8.8:80").ok()?;
    s.local_addr().ok().map(|a| a.ip())
}

fn format_password(p: &str) -> String {
    if p.len() == 8 {
        format!("{}-{}", &p[..4], &p[4..])
    } else {
        p.to_string()
    }
}
