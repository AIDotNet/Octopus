//! Smoke test for the ghostty-vt FFI snapshot path (not part of the selftest suite).
use octopus_host_rs::vt::Vt;

fn main() {
    let vt = match Vt::load() {
        Some(v) => v,
        None => {
            eprintln!("[FAIL] ghostty-vt.dll not loaded");
            std::process::exit(1);
        }
    };
    let term = match vt.terminal(80, 24) {
        Some(t) => t,
        None => {
            eprintln!("[FAIL] terminal_new");
            std::process::exit(1);
        }
    };
    term.write(b"\x1b[2J\x1b[HHello from ghostty FFI\r\n\x1b[31mRED\x1b[0m normal\x1b[2;5Hmoved");
    match term.snapshot_vt() {
        Some(b) => {
            println!("[ok] snapshot {} bytes", b.len());
            println!("HEX: {}", b.iter().map(|x| format!("{x:02x}")).collect::<Vec<_>>().join(" "));
            println!("TEXT: {:?}", String::from_utf8_lossy(&b));
        }
        None => {
            eprintln!("[FAIL] snapshot_vt");
            std::process::exit(1);
        }
    }
}
