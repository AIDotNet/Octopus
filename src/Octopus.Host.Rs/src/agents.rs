//! Lightweight agent catalog: detects agent CLIs actually present on PATH and
//! exposes them through `agent/catalog` so the client can launch them via a PTY.

use serde_json::{json, Value};
use std::path::PathBuf;

pub struct AgentDef {
    pub id: &'static str,
    pub name: &'static str,
    pub command: &'static str,
}

/// Candidates in the same order as the desktop client's built-in catalog.
const CANDIDATES: &[AgentDef] = &[
    AgentDef { id: "codebuddy", name: "CodeBuddy Code", command: "codebuddy" },
    AgentDef { id: "claude", name: "Claude Code", command: "claude" },
    AgentDef { id: "codex", name: "Codex CLI", command: "codex" },
    AgentDef { id: "gemini", name: "Gemini CLI", command: "gemini" },
    AgentDef { id: "copilot", name: "GitHub Copilot CLI", command: "copilot" },
    AgentDef { id: "aider", name: "Aider", command: "aider" },
];

fn find_on_path(name: &str) -> Option<PathBuf> {
    let path = std::env::var_os("PATH")?;
    let exts = std::env::var("PATHEXT")
        .unwrap_or_else(|_| ".COM;.EXE;.BAT;.CMD".into())
        .to_uppercase();
    for dir in std::env::split_paths(&path) {
        let direct = dir.join(name);
        if direct.is_file() {
            return Some(direct);
        }
        for ext in exts.split(';') {
            if ext.is_empty() {
                continue;
            }
            let candidate = dir.join(format!("{name}{}", ext.to_lowercase()));
            if candidate.is_file() {
                return Some(candidate);
            }
        }
    }
    None
}

/// Agents whose CLI executable is actually reachable from this host.
pub fn detect() -> Vec<&'static AgentDef> {
    CANDIDATES.iter().filter(|a| find_on_path(a.command).is_some()).collect()
}

/// `agent/catalog` response. `supportsAcp=false` and `defaultSurface="terminal"`
/// keep the client on the terminal surface (we do not implement ACP GUI).
pub fn catalog_json(rescan: bool) -> Value {
    let _ = rescan; // detection is cheap and always fresh
    let agents: Vec<Value> = detect()
        .into_iter()
        .map(|a| {
            json!({
                "id": a.id,
                "name": a.name,
                "models": [],
                "allowCustomModel": true,
                "effortLabel": null,
                "efforts": [],
                "takesPrompt": true,
                "isDefault": a.id == "codebuddy",
                "supportsAcp": false,
                "defaultSurface": "terminal"
            })
        })
        .collect();
    json!({ "agents": agents })
}

/// Resolve an `agentId` from `item/create` to the CLI command to launch.
pub fn command_for(agent_id: &str) -> Option<&'static str> {
    detect()
        .into_iter()
        .find(|a| a.id.eq_ignore_ascii_case(agent_id))
        .map(|a| a.command)
}
