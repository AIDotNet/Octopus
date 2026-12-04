//! Tiny JSON-file persistence for the paired-device list (no SQLite in the MVP).

use serde::{Deserialize, Serialize};
use std::collections::HashSet;
use std::fs;
use std::path::{Path, PathBuf};

#[derive(Serialize, Deserialize, Default)]
struct DevicesFile {
    #[serde(default)]
    peers: Vec<Peer>,
}

#[derive(Serialize, Deserialize)]
struct Peer {
    id: String,
    name: String,
}

pub fn home_dir() -> PathBuf {
    std::env::var_os("USERPROFILE")
        .or_else(|| std::env::var_os("HOME"))
        .map(PathBuf::from)
        .unwrap_or_else(|| PathBuf::from("C:\\"))
}

pub struct Storage {
    pub data_dir: PathBuf,
}

impl Storage {
    pub fn new(data_dir: PathBuf) -> Self {
        Self { data_dir }
    }

    pub fn path(&self) -> PathBuf {
        self.data_dir.join("devices.json")
    }

    pub fn load_paired_ids(&self) -> HashSet<String> {
        let path = self.path();
        if !path.exists() {
            return HashSet::new();
        }
        let text = match fs::read_to_string(&path) {
            Ok(t) => t,
            Err(_) => return HashSet::new(),
        };
        let file: DevicesFile = match serde_json::from_str(&text) {
            Ok(f) => f,
            Err(_) => return HashSet::new(),
        };
        file.peers.into_iter().map(|p| p.id).collect()
    }

    pub fn add_paired(&self, id: &str, name: &str) {
        let path = self.path();
        let mut file: DevicesFile = if path.exists() {
            fs::read_to_string(&path)
                .ok()
                .and_then(|t| serde_json::from_str(&t).ok())
                .unwrap_or_default()
        } else {
            DevicesFile::default()
        };
        if file.peers.iter().any(|p| p.id == id) {
            return;
        }
        file.peers.push(Peer {
            id: id.to_string(),
            name: name.to_string(),
        });
        if let Some(parent) = path.parent() {
            let _ = fs::create_dir_all(parent);
        }
        if let Ok(text) = serde_json::to_string_pretty(&file) {
            let tmp = path.with_extension("json.tmp");
            if fs::write(&tmp, text).is_ok() {
                let _ = fs::rename(&tmp, &path);
            }
        }
    }

    /// Revoke a device when the relay reports `device-removed`, so a removed
    /// account device can no longer come in through a tunnel.
    pub fn remove_paired(&self, id: &str) -> bool {
        let path = self.path();
        let mut file: DevicesFile = match fs::read_to_string(&path).ok().and_then(|t| serde_json::from_str(&t).ok()) {
            Some(f) => f,
            None => return false,
        };
        let before = file.peers.len();
        file.peers.retain(|p| p.id != id);
        if file.peers.len() == before {
            return false;
        }
        if let Ok(text) = serde_json::to_string_pretty(&file) {
            let tmp = path.with_extension("json.tmp");
            if fs::write(&tmp, text).is_ok() {
                let _ = fs::rename(&tmp, &path);
            }
        }
        true
    }
}

pub fn is_hidden(path: &Path) -> bool {
    path.file_name()
        .and_then(|n| n.to_str())
        .map(|n| n.starts_with('.'))
        .unwrap_or(false)
}
