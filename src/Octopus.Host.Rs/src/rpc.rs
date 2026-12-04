//! Connection loop: records -> frames -> JSON-RPC, plus PTY event forwarding.

use crate::channel::{self, Policy, SecureChannel};
use crate::crypto::Identity;
use crate::proto::*;
use crate::session::{PtyCommand, PtyEvent, SessionManager};
use crate::storage::Storage;
use crate::ws::{OutMsg, WsReader, WsWriter, WsStream};
use base64::engine::general_purpose::STANDARD as B64;
use base64::Engine;
use serde_json::{json, Value};
use std::fs::{self, File};
use std::io::{Read as IoRead, Seek, SeekFrom, Write as IoWrite};
use std::path::{Component, Path, PathBuf};
use std::sync::Arc;
use std::time::Duration;
use tokio::sync::mpsc::{unbounded_channel, UnboundedSender};

type RpcResult = Result<Value, (i32, String)>;

const ERR_METHOD_NOT_FOUND: i32 = -32601;
const ERR_INVALID_PARAMS: i32 = -32602;
const ERR_INTERNAL: i32 = -32603;
const ERR_NOT_FOUND: i32 = -33010;
const ERR_START_FAILED: i32 = -33020;
const APP_VERSION: &str = "octopus-host-rs/0.1.0";

pub struct Options {
    pub identity: Arc<Identity>,
    pub host_name: String,
    pub data_dir: PathBuf,
    pub cwd: PathBuf,
    pub policy: Policy,
    pub shell: String,
}

/// LAN entry point: accept the client's WS upgrade, then serve the connection.
pub async fn run(ws: WsStream, opts: Options) -> Result<(), String> {
    run_stream(ws.split(), opts).await
}

/// Serve an already-established WebSocket: used by both the LAN listener and
/// the relay tunnel (which runs the exact same §1.2 handshake over `wss://`).
pub async fn run_stream(stream: (WsReader, WsWriter), opts: Options) -> Result<(), String> {
    let storage = Storage::new(opts.data_dir.clone());
    let policy = opts.policy;
    let (mut reader, mut writer) = stream;
    let channel = channel::accept(&mut reader, &mut writer, &opts.identity, &policy, &opts.host_name).await?;
    if channel.was_paired {
        storage.add_paired(&channel.peer_id, &channel.peer_name);
    }
    println!(
        "[auth] device={} name={:?} sas={} paired={}",
        channel.peer_id, channel.peer_name, channel.sas, channel.was_paired
    );

    let (out_tx, mut out_rx) = unbounded_channel::<OutMsg>();
    let writer_task = tokio::spawn(async move {
        while let Some(msg) = out_rx.recv().await {
            if writer.send(msg).await.is_err() {
                break;
            }
        }
    });

    // Real VT snapshots are opt-in: the FFI is byte-compatible with .NET's
    // FormatVt(), but Octopus 1.0.3009 renders the initial snapshot with
    // artifacts in GUI testing. Ring replay (P0) stays the safe default.
    let vt = if std::env::var("OCTOPUS_VT_SNAPSHOT").as_deref() == Ok("1") {
        crate::vt::Vt::load()
    } else {
        None
    };
    let (event_tx, mut event_rx) = unbounded_channel::<(String, PtyEvent)>();
    let mut conn = Connection {
        channel,
        out_tx: out_tx.clone(),
        host_name: opts.host_name,
        cwd: opts.cwd.clone(),
        storage_path: storage.path(),
        sessions: SessionManager::new(opts.shell, opts.cwd, vt),
        event_tx,
    };

    let result = loop {
        tokio::select! {
            msg = reader.recv_message(Some(&out_tx)) => {
                match msg {
                    None => break Ok(()),
                    Some(record) => {
                        if let Err(e) = conn.handle_record(&record) {
                            eprintln!("[error] {e}");
                            break Err(e);
                        }
                    }
                }
            }
            evt = event_rx.recv() => {
                if let Some((id, event)) = evt {
                    conn.handle_pty_event(&id, event);
                }
            }
        }
    };
    // Stop all PTYs and let the writer task see the channel close.
    for s in conn.sessions.sessions.values() {
        let _ = s.cmd_tx.send(PtyCommand::Shutdown);
    }
    drop(conn);
    drop(out_tx);
    let _ = writer_task.await;
    result
}

struct Connection {
    channel: SecureChannel,
    out_tx: UnboundedSender<OutMsg>,
    host_name: String,
    cwd: PathBuf,
    storage_path: PathBuf,
    sessions: SessionManager,
    event_tx: UnboundedSender<(String, PtyEvent)>,
}

impl Connection {
    fn send_frame(&self, frame: Frame) -> Result<(), String> {
        let record = self.channel.send.seal(&frame.encode(), &[]);
        self.out_tx
            .send(OutMsg::Binary(record))
            .map_err(|_| "writer task gone".to_string())
    }

    fn send_json(&self, typ: u8, value: &Value) -> Result<(), String> {
        self.send_frame(Frame::new(typ, 0, value.to_string().into_bytes()))
    }

    fn send_response(&self, id: &Value, result: Value) -> Result<(), String> {
        self.send_json(FT_RESPONSE, &json!({ "id": id, "result": result }))
    }

    fn send_error(&self, id: &Value, code: i32, message: &str) -> Result<(), String> {
        self.send_json(
            FT_RESPONSE,
            &json!({ "id": id, "error": { "code": code, "message": message } }),
        )
    }

    fn send_notification(&self, method: &str, params: Value) -> Result<(), String> {
        self.send_json(
            FT_NOTIFICATION,
            &json!({ "method": method, "params": params }),
        )
    }

    fn handle_record(&mut self, record: &[u8]) -> Result<(), String> {
        let plain = self
            .channel
            .recv
            .open(record, &[])
            .map_err(|e| format!("record decrypt: {e}"))?;
        let frame = Frame::decode(&plain)?;
        match frame.typ {
            FT_PING => self.send_frame(Frame::new(FT_PONG, frame.channel, frame.payload))?,
            FT_PONG | FT_ACK | FT_OUTPUT | FT_RECORD | FT_SNAPSHOT => {}
            FT_INPUT => {
                if let Some(s) = self
                    .sessions
                    .sessions
                    .values()
                    .find(|s| s.channel == Some(frame.channel))
                {
                    let _ = s.cmd_tx.send(PtyCommand::Input(frame.payload));
                }
            }
            FT_REQUEST | FT_NOTIFICATION => {
                let value: Value = serde_json::from_slice(&frame.payload)
                    .map_err(|e| format!("invalid JSON-RPC payload: {e}"))?;
                let id = value.get("id").cloned();
                let method = value
                    .get("method")
                    .and_then(Value::as_str)
                    .unwrap_or("")
                    .to_string();
                let params = value.get("params").cloned().unwrap_or_else(|| json!({}));
                let result = self.dispatch(&method, &params);
                if let Some(id) = id {
                    match result {
                        Ok((v, extra)) => {
                            self.send_response(&id, v)?;
                            for frame in extra {
                                self.send_frame(frame)?;
                            }
                        }
                        Err((code, msg)) => self.send_error(&id, code, &msg)?,
                    }
                }
            }
            _ => {
                if frame.flags & FLAG_DROPPABLE == 0 {
                    return Err(format!("unknown frame type 0x{:02x}", frame.typ));
                }
            }
        }
        Ok(())
    }

    fn dispatch(&mut self, method: &str, params: &Value) -> Result<(Value, Vec<Frame>), (i32, String)> {
        fn plain(v: Value) -> (Value, Vec<Frame>) {
            (v, Vec::new())
        }
        match method {
            "hello" => Ok(plain(self.hello(params))),
            "host/info" => Ok(plain(self.host_info())),
            "project/list" => Ok(plain(self.project_list())),
            "item/list" => Ok(plain(self.item_list())),
            "item/create" => self.item_create(params).map(plain),
            "item/remove" => self.item_remove(params).map(plain),
            "item/rename" => self.item_rename(params).map(plain),
            "agent/catalog" => Ok(plain(crate::agents::catalog_json(
                params.get("rescan").and_then(Value::as_bool).unwrap_or(false),
            ))),
            "session/attach" => self.session_attach(params),
            "session/detach" => self.session_detach(params).map(plain),
            "session/resize" => self.session_resize(params).map(plain),
            "session/restart" => self.session_restart(params).map(plain),
            "session/release" => Ok(plain(json!({}))),
            "fs/resolve" => Ok(plain(self.fs_resolve(params))),
            "fs/list" => self.fs_list(params).map(plain),
            "fs/read" => self.fs_read(params).map(plain),
            "fs/write" => self.fs_write(params).map(plain),
            "fs/exists" => Ok(plain(json!({ "exists": self.resolve(params).exists() }))),
            "Ping" | "ping" => Ok(plain(json!({}))),
            _ => Err((ERR_METHOD_NOT_FOUND, format!("unknown method: {method}"))),
        }
    }

    fn hello(&self, _params: &Value) -> Value {
        // Force v1 + vt, exactly the compatibility path described in PROTOCOL-SPEC §2.7.
        json!({
            "protocol": 1,
            "minProtocol": 1,
            "maxProtocol": 1,
            "appVersion": APP_VERSION,
            "capabilities": [],
            "terminalBuild": "",
            "transport": null,
            "hostInfo": self.host_info()
        })
    }

    fn host_info(&self) -> Value {
        json!({
            "name": self.host_name,
            "os": "windows",
            "appVersion": APP_VERSION,
            "home": crate::storage::home_dir().to_string_lossy()
        })
    }

    fn project_list(&self) -> Value {
        json!({
            "projects": [{
                "id": "default",
                "name": "Home",
                "path": self.cwd.to_string_lossy(),
                "isGitRepository": false
            }],
            "groups": []
        })
    }

    fn item_list(&self) -> Value {
        let mut ids: Vec<_> = self.sessions.sessions.keys().collect();
        ids.sort();
        let items: Vec<Value> = ids
            .into_iter()
            .map(|id| self.item_value(&self.sessions.sessions[id]))
            .collect();
        json!({ "items": items })
    }

    fn item_value(&self, s: &crate::session::SessionEntry) -> Value {
        json!({
            "id": s.id,
            "projectId": s.project_id,
            "kind": s.kind,
            "title": s.title,
            "activity": if s.is_running { "idle" } else { "exited" },
            "isRunning": s.is_running,
            "surface": "terminal"
        })
    }

    fn item_create(&mut self, params: &Value) -> RpcResult {
        let project_id = params
            .get("projectId")
            .and_then(Value::as_str)
            .filter(|s| !s.is_empty())
            .unwrap_or("default")
            .to_string();
        let kind = params
            .get("kind")
            .and_then(Value::as_str)
            .filter(|s| !s.is_empty())
            .unwrap_or("terminal")
            .to_string();
        let title = params
            .get("title")
            .and_then(Value::as_str)
            .filter(|s| !s.is_empty())
            .map(str::to_string)
            .unwrap_or_else(|| {
                if kind == "agent" {
                    "Agent".to_string()
                } else {
                    "Terminal".to_string()
                }
            });
        let id = self.sessions.next_id();
        self.sessions
            .spawn(
                id.clone(),
                title.clone(),
                project_id.clone(),
                kind.clone(),
                80,
                24,
                if kind == "agent" {
                    params
                        .get("agentId")
                        .and_then(Value::as_str)
                        .and_then(crate::agents::command_for)
                        .map(str::to_string)
                } else {
                    None
                },
                self.event_tx.clone(),
            )
            .map_err(|e| (ERR_START_FAILED, e))?;

        // Agent surfaces are terminal-only in this MVP: feed the initial prompt as keystrokes.
        if let Some(prompt) = params.get("prompt").and_then(Value::as_str) {
            if !prompt.is_empty() {
                if let Some(s) = self.sessions.sessions.get(&id) {
                    let tx = s.cmd_tx.clone();
                    let bytes = format!("{prompt}\r").into_bytes();
                    tokio::spawn(async move {
                        tokio::time::sleep(Duration::from_millis(500)).await;
                        let _ = tx.send(PtyCommand::Input(bytes));
                    });
                }
            }
        }
        let value = self.item_value(&self.sessions.sessions[&id]);
        let _ = self.send_notification("workspace/changed", json!({}));
        Ok(value)
    }

    fn item_remove(&mut self, params: &Value) -> RpcResult {
        let id = params
            .get("itemId")
            .and_then(Value::as_str)
            .ok_or((ERR_INVALID_PARAMS, "itemId required".to_string()))?;
        if let Some(s) = self.sessions.sessions.remove(id) {
            let _ = s.cmd_tx.send(PtyCommand::Shutdown);
        }
        let _ = self.send_notification("workspace/changed", json!({}));
        Ok(json!({}))
    }

    fn item_rename(&mut self, params: &Value) -> RpcResult {
        let id = params
            .get("itemId")
            .and_then(Value::as_str)
            .ok_or((ERR_INVALID_PARAMS, "itemId required".to_string()))?;
        let title = params
            .get("title")
            .and_then(Value::as_str)
            .unwrap_or("")
            .to_string();
        if let Some(s) = self.sessions.sessions.get_mut(id) {
            s.title = title;
        }
        let _ = self.send_notification("workspace/changed", json!({}));
        Ok(json!({}))
    }

    fn session_attach(&mut self, params: &Value) -> Result<(Value, Vec<Frame>), (i32, String)> {
        let item_id = params
            .get("itemId")
            .and_then(Value::as_str)
            .ok_or((ERR_INVALID_PARAMS, "itemId required".to_string()))?;
        let channel = params
            .get("channel")
            .and_then(Value::as_u64)
            .ok_or((ERR_INVALID_PARAMS, "channel required".to_string()))?
            as u32;
        if channel == 0 || channel & 0x8000_0000 != 0 {
            return Err((ERR_INVALID_PARAMS, "invalid channel".to_string()));
        }
        let cols = params
            .get("columns")
            .and_then(Value::as_u64)
            .unwrap_or(80)
            .clamp(1, 500) as u16;
        let rows = params
            .get("rows")
            .and_then(Value::as_u64)
            .unwrap_or(24)
            .clamp(1, 200) as u16;
        let claim = params.get("claimSize").and_then(Value::as_bool).unwrap_or(false);

        let s = self
            .sessions
            .sessions
            .get_mut(item_id)
            .ok_or((ERR_NOT_FOUND, "unknown session".to_string()))?;
        if claim {
            let _ = s.cmd_tx.send(PtyCommand::Resize { cols, rows });
            s.owns_size = true;
        }
        s.cols = cols;
        s.rows = rows;
        s.channel = Some(channel);
        s.vt_resize(cols, rows);

        // Real VT snapshot when ghostty-vt.dll is available; otherwise keep the P0
        // ring-replay fallback. A snapshot means resumed=false and position=current head.
        let snapshot = s.snapshot_vt();
        let (position, snapshot_length, resumed) = if snapshot.is_some() {
            (s.position, snapshot.as_ref().unwrap().len(), false)
        } else {
            let replay = s.replay();
            (
                replay.as_ref().map(|(p, _)| *p).unwrap_or(s.position),
                0,
                true,
            )
        };
        let attached = json!({
            "channel": channel,
            "position": position,
            "snapshot": "vt",
            "snapshotLength": snapshot_length,
            "resumed": resumed,
            "columns": cols,
            "rows": rows,
            "title": s.title,
            "isRunning": s.is_running,
            "ownsSize": s.owns_size
        });
        let mut extra = Vec::new();
        if let Some(snapshot) = snapshot {
            let chunks: Vec<_> = snapshot.chunks(256 * 1024).collect();
            let last = chunks.len().saturating_sub(1);
            for (i, chunk) in chunks.into_iter().enumerate() {
                extra.push(Frame::new(
                    FT_SNAPSHOT,
                    channel,
                    snapshot_payload(i == last, chunk),
                ));
            }
            eprintln!(
                "[vt] attach channel={} snapshot={snapshot_length}B frames={}",
                channel,
                extra.len()
            );
        } else if let Some((pos, data)) = s.replay() {
            let mut offset = 0u64;
            for chunk in data.chunks(256 * 1024) {
                extra.push(Frame::new(
                    FT_OUTPUT,
                    channel,
                    output_payload(pos + offset, chunk),
                ));
                offset += chunk.len() as u64;
            }
        }
        Ok((attached, extra))
    }

    /// Response for attach is sent inside session_attach (needs the request id);
    /// detach/resize/restart use the normal dispatch path. `params` here must carry `id`.
    fn session_detach(&mut self, params: &Value) -> RpcResult {
        let channel = params
            .get("channel")
            .and_then(Value::as_u64)
            .unwrap_or(0) as u32;
        if let Some(s) = self
            .sessions
            .sessions
            .values_mut()
            .find(|s| s.channel == Some(channel))
        {
            s.channel = None;
            s.owns_size = false;
        }
        Ok(json!({}))
    }

    fn session_resize(&mut self, params: &Value) -> RpcResult {
        let channel = params
            .get("channel")
            .and_then(Value::as_u64)
            .unwrap_or(0) as u32;
        let cols = params
            .get("columns")
            .and_then(Value::as_u64)
            .unwrap_or(80)
            .clamp(1, 500) as u16;
        let rows = params
            .get("rows")
            .and_then(Value::as_u64)
            .unwrap_or(24)
            .clamp(1, 200) as u16;
        let claim = params.get("claim").and_then(Value::as_bool).unwrap_or(false);
        let s = self
            .sessions
            .sessions
            .values_mut()
            .find(|s| s.channel == Some(channel))
            .ok_or((ERR_NOT_FOUND, "unknown channel".to_string()))?;
        if claim {
            s.owns_size = true;
        }
        if !s.owns_size {
            return Ok(json!({ "applied": false, "columns": s.cols, "rows": s.rows }));
        }
        let _ = s.cmd_tx.send(PtyCommand::Resize { cols, rows });
        s.cols = cols;
        s.rows = rows;
        Ok(json!({ "applied": true, "columns": cols, "rows": rows }))
    }

    fn session_restart(&mut self, params: &Value) -> RpcResult {
        let id = params
            .get("itemId")
            .and_then(Value::as_str)
            .ok_or((ERR_INVALID_PARAMS, "itemId required".to_string()))?
            .to_string();
        let old = self
            .sessions
            .sessions
            .remove(&id)
            .ok_or((ERR_NOT_FOUND, "unknown session".to_string()))?;
        let _ = old.cmd_tx.send(PtyCommand::Shutdown);
        self.sessions
            .spawn(
                id.clone(),
                old.title.clone(),
                old.project_id.clone(),
                old.kind.clone(),
                old.cols,
                old.rows,
                old.command.clone(),
                self.event_tx.clone(),
            )
            .map_err(|e| (ERR_START_FAILED, e))?;
        let _ = self.send_notification("workspace/changed", json!({}));
        Ok(json!({}))
    }

    fn handle_pty_event(&mut self, id: &str, event: PtyEvent) {
        let s = match self.sessions.sessions.get_mut(id) {
            Some(s) => s,
            None => return,
        };
        match event {
            PtyEvent::Output { pos, data } => {
                s.append(pos, &data);
                if let Some(ch) = s.channel {
                    let _ = self.send_frame(Frame::new(FT_OUTPUT, ch, output_payload(pos, &data)));
                }
            }
            PtyEvent::ResizeRecord { pos, cols, rows } => {
                s.vt_resize(cols, rows);
                if let Some(ch) = s.channel {
                    let _ = self.send_frame(Frame::new(
                        FT_RECORD,
                        ch,
                        record_resize_payload(pos, cols, rows),
                    ));
                }
            }
            PtyEvent::Exited { code } => {
                s.is_running = false;
                s.exit_code = code;
                if let Some(ch) = s.channel {
                    let _ = self.send_notification(
                        "session/exited",
                        json!({ "channel": ch, "exitCode": code }),
                    );
                }
            }
        }
    }

    // ---- file system -------------------------------------------------

    fn resolve(&self, params: &Value) -> PathBuf {
        let raw = params.get("path").and_then(Value::as_str).unwrap_or("");
        let expanded = if raw == "~" {
            crate::storage::home_dir()
        } else if let Some(rest) = raw.strip_prefix("~/") {
            crate::storage::home_dir().join(rest)
        } else {
            PathBuf::from(raw)
        };
        let joined = if expanded.is_absolute() {
            expanded
        } else {
            self.cwd.join(expanded)
        };
        normalize(&joined)
    }

    fn fs_resolve(&self, params: &Value) -> Value {
        json!({ "path": self.resolve(params).to_string_lossy() })
    }

    fn fs_list(&mut self, params: &Value) -> RpcResult {
        let path = self.resolve(params);
        let entries = fs::read_dir(&path)
            .map_err(|e| (ERR_NOT_FOUND, format!("cannot list {}: {e}", path.display())))?;
        let mut out = Vec::new();
        for entry in entries.flatten() {
            let p = entry.path();
            let meta = entry.metadata().ok();
            out.push(json!({
                "name": entry.file_name().to_string_lossy(),
                "path": p.to_string_lossy(),
                "isDirectory": meta.as_ref().map(|m| m.is_dir()).unwrap_or(false),
                "isHidden": crate::storage::is_hidden(&p)
            }));
        }
        Ok(json!({ "entries": out }))
    }

    fn fs_read(&mut self, params: &Value) -> RpcResult {
        let path = self.resolve(params);
        let offset = params.get("offset").and_then(Value::as_u64).unwrap_or(0);
        let length = params
            .get("length")
            .and_then(Value::as_u64)
            .unwrap_or(256 * 1024)
            .min(256 * 1024) as usize;
        let mut file = File::open(&path)
            .map_err(|e| (ERR_NOT_FOUND, format!("cannot open {}: {e}", path.display())))?;
        let size = file
            .metadata()
            .map(|m| m.len())
            .map_err(|e| (ERR_INTERNAL, e.to_string()))?;
        file.seek(SeekFrom::Start(offset))
            .map_err(|e| (ERR_INTERNAL, e.to_string()))?;
        let mut buf = vec![0u8; length];
        let n = file.read(&mut buf).map_err(|e| (ERR_INTERNAL, e.to_string()))?;
        buf.truncate(n);
        Ok(json!({ "size": size, "data": B64.encode(&buf) }))
    }

    fn fs_write(&mut self, params: &Value) -> RpcResult {
        let path = self.resolve(params);
        let upload = params
            .get("upload")
            .and_then(Value::as_str)
            .unwrap_or("")
            .chars()
            .filter(|c| c.is_ascii_alphanumeric())
            .collect::<String>();
        let upload = if upload.is_empty() {
            "anonymous".to_string()
        } else {
            upload
        };
        let data = params.get("data").and_then(Value::as_str).unwrap_or("");
        let bytes = B64.decode(data).map_err(|_| (ERR_INVALID_PARAMS, "bad base64".to_string()))?;
        let part = self.storage_path.parent().unwrap_or(Path::new(".")).join("uploads").join(format!("{upload}.part"));
        if let Some(parent) = part.parent() {
            fs::create_dir_all(parent).map_err(|e| (ERR_INTERNAL, e.to_string()))?;
        }
        let mut f = fs::OpenOptions::new()
            .create(true)
            .append(true)
            .open(&part)
            .map_err(|e| (ERR_INTERNAL, e.to_string()))?;
        f.write_all(&bytes)
            .map_err(|e| (ERR_INTERNAL, e.to_string()))?;
        drop(f);
        if params.get("last").and_then(Value::as_bool).unwrap_or(false) {
            if let Some(parent) = path.parent() {
                let _ = fs::create_dir_all(parent);
            }
            fs::rename(&part, &path)
                .map_err(|e| (ERR_INTERNAL, format!("cannot write {}: {e}", path.display())))?;
        }
        Ok(json!({}))
    }
}

fn normalize(path: &Path) -> PathBuf {
    let mut out = PathBuf::new();
    for c in path.components() {
        match c {
            Component::ParentDir => {
                out.pop();
            }
            Component::CurDir => {}
            other => out.push(other.as_os_str()),
        }
    }
    out
}
