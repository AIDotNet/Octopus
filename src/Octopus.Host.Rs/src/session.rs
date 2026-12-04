//! PTY sessions (portable-pty / ConPTY on Windows) with a full-output ring for replay.
//! NOTE: this is a replay-based snapshot substitute, not a real VT screen snapshot.

use crate::vt::{Vt, VtTerminal};
use portable_pty::{native_pty_system, Child, CommandBuilder, MasterPty, PtySize};
use std::collections::HashMap;
use std::sync::Arc;
use std::io::{Read as IoRead, Write as IoWrite};
use std::path::{Path, PathBuf};
use std::sync::mpsc::{self, Receiver, Sender};
use std::time::Duration;
use tokio::sync::mpsc::UnboundedSender;

/// Max bytes kept for replay. Beyond this the oldest bytes are dropped, so a very long
/// session re-attached after scrolling past this window will be incomplete.
pub const RING_LIMIT: usize = 8 * 1024 * 1024;

#[derive(Debug)]
pub enum PtyEvent {
    Output { pos: u64, data: Vec<u8> },
    ResizeRecord { pos: u64, cols: u16, rows: u16 },
    Exited { code: Option<i32> },
}

pub enum PtyCommand {
    Input(Vec<u8>),
    Resize { cols: u16, rows: u16 },
    Shutdown,
}

pub struct SessionEntry {
    pub id: String,
    pub title: String,
    pub project_id: String,
    pub kind: String,
    pub cmd_tx: Sender<PtyCommand>,
    pub ring: Vec<u8>,
    pub ring_start: u64,
    pub position: u64,
    pub cols: u16,
    pub rows: u16,
    pub is_running: bool,
    pub exit_code: Option<i32>,
    pub owns_size: bool,
    pub channel: Option<u32>,
    /// CLI command used for this session (agent sessions), else the shell.
    pub command: Option<String>,
    /// Real VT screen model feeding ghostty-vt; None when the DLL is unavailable.
    pub vt_term: Option<VtTerminal>,
}

impl SessionEntry {
    /// Real VT snapshot from ghostty-vt, when available.
    pub fn snapshot_vt(&self) -> Option<Vec<u8>> {
        self.vt_term.as_ref()?.snapshot_vt()
    }

    pub fn vt_resize(&self, cols: u16, rows: u16) {
        if let Some(vt) = self.vt_term.as_ref() {
            vt.resize(cols, rows);
        }
    }

    /// Full replay of everything still in the ring, tagged with its starting position.
    pub fn replay(&self) -> Option<(u64, Vec<u8>)> {
        if self.ring.is_empty() {
            return None;
        }
        Some((self.ring_start, self.ring.clone()))
    }

    pub fn append(&mut self, pos: u64, data: &[u8]) {
        if self.ring.is_empty() {
            self.ring_start = pos;
        }
        self.ring.extend_from_slice(data);
        if let Some(vt) = self.vt_term.as_ref() {
            vt.write(data);
        }
        self.position = pos + data.len() as u64;
        if self.ring.len() > RING_LIMIT {
            let drop = self.ring.len() - RING_LIMIT;
            self.ring.drain(..drop);
            self.ring_start += drop as u64;
        }
    }
}

pub struct SessionManager {
    pub sessions: HashMap<String, SessionEntry>,
    next: u64,
    pub shell: String,
    pub cwd: PathBuf,
    pub vt: Option<Arc<Vt>>,
}

impl SessionManager {
    pub fn new(shell: String, cwd: PathBuf, vt: Option<Arc<Vt>>) -> Self {
        Self {
            sessions: HashMap::new(),
            next: 1,
            shell,
            cwd,
            vt,
        }
    }

    pub fn next_id(&mut self) -> String {
        let id = format!("s{}", self.next);
        self.next += 1;
        id
    }

    #[allow(clippy::too_many_arguments)]
    pub fn spawn(
        &mut self,
        id: String,
        title: String,
        project_id: String,
        kind: String,
        cols: u16,
        rows: u16,
        command: Option<String>,
        events_tx: UnboundedSender<(String, PtyEvent)>,
    ) -> Result<(), String> {
        let vt_term = self.vt.as_ref().and_then(|v| v.terminal(cols, rows));
        let pty_system = native_pty_system();
        let pair = pty_system
            .openpty(PtySize {
                rows,
                cols,
                pixel_width: 0,
                pixel_height: 0,
            })
            .map_err(|e| format!("openpty: {e}"))?;

        let invocation = command.clone().unwrap_or_else(|| self.shell.clone());
        let mut parts = invocation.split_whitespace();
        let program = parts.next().unwrap_or("cmd.exe").to_string();
        let mut cmd = CommandBuilder::new(program);
        for arg in parts {
            cmd.arg(arg);
        }
        cmd.cwd(Path::new(&self.cwd));
        cmd.env("TERM", "xterm-256color");

        let mut child = pair
            .slave
            .spawn_command(cmd)
            .map_err(|e| format!("spawn shell: {e}"))?;
        drop(pair.slave);
        let master = pair.master;
        let (cmd_tx, cmd_rx): (Sender<PtyCommand>, Receiver<PtyCommand>) = mpsc::channel();
        let tag = id.clone();

        std::thread::Builder::new()
            .name(format!("pty-{id}"))
            .spawn(move || {
                pty_thread(tag, master, &mut *child, cmd_rx, events_tx);
            })
            .map_err(|e| format!("spawn pty thread: {e}"))?;

        self.sessions.insert(
            id.clone(),
            SessionEntry {
                id,
                title,
                project_id,
                kind,
                cmd_tx,
                ring: Vec::new(),
                ring_start: 0,
                position: 0,
                cols,
                rows,
                is_running: true,
                exit_code: None,
                owns_size: false,
                channel: None,
                command,
                vt_term,
            },
        );
        Ok(())
    }
}

fn pty_thread(
    tag: String,
    master: Box<dyn MasterPty + Send>,
    child: &mut dyn Child,
    cmd_rx: Receiver<PtyCommand>,
    events_tx: UnboundedSender<(String, PtyEvent)>,
) {
    let mut writer = match master.take_writer() {
        Ok(w) => w,
        Err(_) => return,
    };
    let mut reader = match master.try_clone_reader() {
        Ok(r) => r,
        Err(_) => return,
    };

    // One blocking reader thread owns the PTY read handle; the command thread owns the
    // write handle and assigns positions, so ordering stays consistent.
    let (out_tx, out_rx) = mpsc::channel::<Vec<u8>>();
    std::thread::Builder::new()
        .name(format!("pty-read-{tag}"))
        .spawn(move || {
            let mut buf = [0u8; 8192];
            loop {
                match reader.read(&mut buf) {
                    Ok(0) | Err(_) => break,
                    Ok(n) => {
                        if out_tx.send(buf[..n].to_vec()).is_err() {
                            break;
                        }
                    }
                }
            }
        })
        .ok();

    let mut position: u64 = 0;
    loop {
        while let Ok(data) = out_rx.try_recv() {
            let pos = position;
            position += data.len() as u64;
            if events_tx
                .send((tag.clone(), PtyEvent::Output { pos, data }))
                .is_err()
            {
                return;
            }
        }

        match cmd_rx.recv_timeout(Duration::from_millis(20)) {
            Ok(PtyCommand::Input(data)) => {
                let _ = writer.write_all(&data);
                let _ = writer.flush();
            }
            Ok(PtyCommand::Resize { cols, rows }) => {
                let _ = master.resize(PtySize {
                    rows,
                    cols,
                    pixel_width: 0,
                    pixel_height: 0,
                });
                let pos = position;
                position += 1;
                let _ = events_tx.send((
                    tag.clone(),
                    PtyEvent::ResizeRecord { pos, cols, rows },
                ));
            }
            Ok(PtyCommand::Shutdown) => break,
            Err(mpsc::RecvTimeoutError::Disconnected) => break,
            Err(mpsc::RecvTimeoutError::Timeout) => {}
        }

        if let Ok(Some(status)) = child.try_wait() {
            while let Ok(data) = out_rx.try_recv() {
                let pos = position;
                position += data.len() as u64;
                let _ = events_tx.send((tag.clone(), PtyEvent::Output { pos, data }));
            }
            let _ = events_tx.send((
                tag.clone(),
                PtyEvent::Exited {
                    code: Some(status.exit_code() as i32),
                },
            ));
            break;
        }
    }
}
