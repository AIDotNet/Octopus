//! SecureChannel responder: the four-message handshake and record-level AES-GCM.

use crate::crypto::*;
use crate::pairing::SharedWindow;
use crate::ws::{OutMsg, WsReader, WsWriter};
use std::collections::HashSet;

pub const STATUS_ACCEPTED: u8 = 0;
pub const STATUS_UNKNOWN_DEVICE: u8 = 2;
pub const STATUS_PAIRING_CLOSED: u8 = 4;
pub const STATUS_WRONG_PASSWORD: u8 = 5;

/// Who may come in. For the MVP a single 8-char password plus a JSON paired-device list.
pub struct Policy {
    pub password: Option<String>,
    pub paired_ids: HashSet<String>,
    /// Development switch: accept any device that proves a key, even without password/pairing.
    pub allow_all: bool,
    /// Optional one-time pairing-link window (5 min / 3 attempts).
    pub pairing: Option<SharedWindow>,
}

pub struct SecureChannel {
    pub send: Direction,
    pub recv: Direction,
    pub peer_public: [u8; POINT_LEN],
    pub peer_id: String,
    pub peer_name: String,
    pub peer_kind: u8,
    pub sas: String,
    pub was_paired: bool,
}

pub async fn accept(
    reader: &mut WsReader,
    writer: &mut WsWriter,
    identity: &Identity,
    policy: &Policy,
    host_name: &str,
) -> Result<SecureChannel, String> {
    // M1: 0x01 | version | flags | commit[32]
    let m1 = reader
        .recv_message(None)
        .await
        .ok_or("connection closed before M1")?;
    if m1.len() != 3 + HASH_LEN || m1[0] != 0x01 || m1[1] != 1 {
        return Err("malformed M1".into());
    }
    if m1[2] & !0x03 != 0 {
        return Err("unknown M1 flags".into());
    }
    let wants_pairing = m1[2] & 0x01 != 0;
    let wants_password = m1[2] & 0x02 != 0;
    let commitment = &m1[3..3 + HASH_LEN];

    // M2: 0x02 | version | eph[65] | nonce[32] | id[65] | sig[64]
    let (eph_secret, eph_public) = new_ephemeral();
    let nonce = random_bytes::<NONCE_LEN>();
    let mut m2 = Vec::with_capacity(228);
    m2.push(0x02);
    m2.push(1);
    m2.extend_from_slice(&eph_public);
    m2.extend_from_slice(&nonce);
    m2.extend_from_slice(&identity.public);
    let digest = sha256(&[
        label("octopus-remote/1 auth responder"),
        &m1,
        &eph_public,
        &nonce,
        &identity.public,
    ]);
    m2.extend_from_slice(&identity.sign(&digest));
    writer.send(OutMsg::Binary(m2.clone())).await?;

    // M3: 0x03 | eph[65] | nonce[32] | sealed proof
    let m3 = reader
        .recv_message(None)
        .await
        .ok_or("connection closed before M3")?;
    if m3.len() < 1 + POINT_LEN + NONCE_LEN + POINT_LEN + SIG_LEN + TAG_LEN || m3[0] != 0x03 {
        return Err("malformed M3".into());
    }
    let peer_eph = &m3[1..1 + POINT_LEN];
    let peer_nonce = &m3[1 + POINT_LEN..1 + POINT_LEN + NONCE_LEN];
    let transcript = sha256(&[
        label("octopus-remote/1 transcript"),
        &m1,
        &m2,
        peer_eph,
        peer_nonce,
    ]);
    let (i2r, r2i) = derive_keys(eph_secret, peer_eph, &transcript)?;
    let recv = Direction::new(&i2r);
    let send = Direction::new(&r2i);
    let proof = recv
        .open(&m3[1 + POINT_LEN + NONCE_LEN..], &transcript)
        .map_err(|e| format!("M3 proof: {e}"))?;
    if proof.len() < POINT_LEN + SIG_LEN + 2 {
        return Err("M3 proof too short".into());
    }
    let peer_public: [u8; POINT_LEN] = proof[..POINT_LEN].try_into().unwrap();
    let peer_sig = &proof[POINT_LEN..POINT_LEN + SIG_LEN];
    let expect_commit = sha256(&[
        label("octopus-remote/1 commit"),
        peer_eph,
        peer_nonce,
        &peer_public,
    ]);
    if !constant_time_eq(commitment, &expect_commit) {
        return Err("commitment mismatch".into());
    }
    let init_digest = sha256(&[
        label("octopus-remote/1 auth initiator"),
        &transcript,
        &peer_public,
    ]);
    if !verify(&peer_public, &init_digest, peer_sig) {
        return Err("initiator signature does not verify".into());
    }

    // proof tail: kind | nameLen | name | tokenLen | token
    let tail = &proof[POINT_LEN + SIG_LEN..];
    let peer_kind = tail[0];
    let name_len = tail[1] as usize;
    if tail.len() < 2 + name_len + 1 {
        return Err("device description cut short".into());
    }
    let peer_name = String::from_utf8_lossy(&tail[2..2 + name_len]).to_string();
    let token_len = tail[2 + name_len] as usize;
    if token_len > 32 || tail.len() != 2 + name_len + 1 + token_len {
        return Err("pairing token malformed".into());
    }
    let token = &tail[3 + name_len..3 + name_len + token_len];
    let peer_fp = sha256(&[&peer_public]);
    let peer_id = base32(&peer_fp[..16]);
    let sas = compute_sas(&transcript, &peer_public);

    // Policy decision.
    let mut status = STATUS_UNKNOWN_DEVICE;
    let mut host_proof: Option<[u8; 32]> = None;
    let mut was_paired = false;
    if wants_password {
        if let Some(ref password) = policy.password {
            let key = password_key(password, &identity.public);
            let expect = password_proof(&key, true, &transcript, &peer_public);
            if constant_time_eq(token, &expect) {
                status = STATUS_ACCEPTED;
                host_proof = Some(password_proof(&key, false, &transcript, &peer_public));
                was_paired = true;
            } else {
                status = STATUS_WRONG_PASSWORD;
            }
        } else {
            status = STATUS_PAIRING_CLOSED;
        }
    } else if policy.allow_all || policy.paired_ids.contains(&peer_id) {
        status = STATUS_ACCEPTED;
        was_paired = policy.paired_ids.contains(&peer_id);
    } else if wants_pairing {
        // A pairing-link client sends the 16-byte one-time token in the M3 proof.
        // A plain LAN pairing sends an empty token; keep the P0 headless SAS path.
        let token_hit = if token.is_empty() {
            false
        } else if let Some(window) = policy.pairing.as_ref() {
            match window.lock() {
                Ok(mut guard) => guard.try_token(token),
                Err(_) => false,
            }
        } else {
            false
        };
        if token_hit {
            println!(
                "[pairing] device={} name={:?} -- pairing-link token accepted",
                peer_id, peer_name
            );
            status = STATUS_ACCEPTED;
            was_paired = true;
        } else {
            println!(
                "[pairing] device={} name={:?} sas={} -- auto-accepted (headless host)",
                peer_id, peer_name, sas
            );
            status = STATUS_ACCEPTED;
            was_paired = true;
        }
    }

    // M4: 0x04 | status | kind | nameLen | name [| proof32], sealed, aad empty.
    let name = host_name.as_bytes();
    let name_len = name.len().min(64);
    let mut m4 = vec![0x04, status, 1, name_len as u8];
    m4.extend_from_slice(&name[..name_len]);
    if let Some(proof) = host_proof {
        m4.extend_from_slice(&proof);
    }
    let sealed = send.seal(&m4, &[]);
    writer.send(OutMsg::Binary(sealed)).await?;

    if status != STATUS_ACCEPTED {
        return Err(format!("device rejected with status {status}"));
    }

    Ok(SecureChannel {
        send,
        recv,
        peer_public,
        peer_id,
        peer_name,
        peer_kind,
        sas,
        was_paired,
    })
}
