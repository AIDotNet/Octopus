//! Crypto primitives for the Octopus secure channel.
//! Wire details mirror `src/Octopus.Remote/Security/*.cs` in the C# repo.

use aes_gcm::aead::{Aead, KeyInit, Payload};
use aes_gcm::{Aes256Gcm, Key, Nonce};
use hkdf::Hkdf;
use hmac::{Hmac, Mac};
use p256::ecdsa::signature::hazmat::{PrehashSigner, PrehashVerifier};
use p256::ecdsa::{Signature, SigningKey, VerifyingKey};
use p256::elliptic_curve::sec1::ToEncodedPoint;
use p256::{FieldBytes, PublicKey};
use rand::rngs::OsRng;
use rand::RngCore;
use sha2::{Digest, Sha256};
use std::fs;
use std::path::Path;
use std::sync::Mutex;

pub const POINT_LEN: usize = 65;
pub const SIG_LEN: usize = 64;
pub const NONCE_LEN: usize = 32;
pub const HASH_LEN: usize = 32;
pub const TAG_LEN: usize = 16;

pub fn label(s: &str) -> &[u8] {
    s.as_bytes()
}

pub fn sha256(parts: &[&[u8]]) -> [u8; 32] {
    let mut h = Sha256::new();
    for p in parts {
        h.update(p);
    }
    let out = h.finalize();
    let mut a = [0u8; 32];
    a.copy_from_slice(&out);
    a
}

pub fn random_bytes<const N: usize>() -> [u8; N] {
    let mut b = [0u8; N];
    OsRng.fill_bytes(&mut b);
    b
}

/// Long-lived ECDSA P-256 device identity. The private scalar is stored as 32 raw bytes
/// (our own on-disk format; the C# host uses PKCS#8 in the OS keystore).
pub struct Identity {
    signing: SigningKey,
    pub public: [u8; POINT_LEN],
    pub device_id: String,
    pub fingerprint: [u8; 32],
}

impl Identity {
    pub fn load_or_create(data_dir: &Path) -> Result<Self, String> {
        fs::create_dir_all(data_dir).map_err(|e| format!("create data dir: {e}"))?;
        let path = data_dir.join("device.key");
        let scalar = if path.exists() {
            let text = fs::read_to_string(&path).map_err(|e| format!("read device key: {e}"))?;
            let bytes = hex::decode(text.trim()).map_err(|e| format!("decode device key: {e}"))?;
            if bytes.len() != 32 {
                return Err("device.key must be 32 hex-encoded bytes".into());
            }
            let mut a = [0u8; 32];
            a.copy_from_slice(&bytes);
            a
        } else {
            let a = random_bytes::<32>();
            fs::write(&path, hex::encode(a)).map_err(|e| format!("write device key: {e}"))?;
            a
        };
        let signing = SigningKey::from_bytes(&FieldBytes::from(scalar))
            .map_err(|_| "invalid P-256 scalar in device.key".to_string())?;
        let verifying = signing.verifying_key();
        let point = verifying.to_encoded_point(false);
        let mut public = [0u8; POINT_LEN];
        public.copy_from_slice(point.as_bytes());
        let fingerprint = sha256(&[&public]);
        let device_id = base32(&fingerprint[..16]);
        Ok(Self {
            signing,
            public,
            device_id,
            fingerprint,
        })
    }

    /// Sign a 32-byte digest, P1363 fixed 64-byte r||s.
    pub fn sign(&self, hash: &[u8; 32]) -> [u8; SIG_LEN] {
        let sig: Signature = self
            .signing
            .sign_prehash(hash)
            .expect("P-256 signing cannot fail with a valid key");
        let mut out = [0u8; SIG_LEN];
        out.copy_from_slice(&sig.to_bytes());
        out
    }
}

pub fn verify(public: &[u8], hash: &[u8; 32], sig: &[u8]) -> bool {
    if public.len() != POINT_LEN || sig.len() != SIG_LEN {
        return false;
    }
    let key = match VerifyingKey::from_sec1_bytes(public) {
        Ok(k) => k,
        Err(_) => return false,
    };
    let sig = match Signature::from_slice(sig) {
        Ok(s) => s,
        Err(_) => return false,
    };
    key.verify_prehash(hash, &sig).is_ok()
}

pub fn base32(data: &[u8]) -> String {
    data_encoding::BASE32_NOPAD.encode(data).to_lowercase()
}

/// RFC 4648 base32 without padding, lower case (same as C# Base32.Encode).

pub fn new_ephemeral() -> (p256::ecdh::EphemeralSecret, [u8; POINT_LEN]) {
    let secret = p256::ecdh::EphemeralSecret::random(&mut OsRng);
    let public = PublicKey::from(&secret);
    let point = public.to_encoded_point(false);
    let mut bytes = [0u8; POINT_LEN];
    bytes.copy_from_slice(point.as_bytes());
    (secret, bytes)
}

pub fn public_from_bytes(bytes: &[u8]) -> Result<PublicKey, String> {
    PublicKey::from_sec1_bytes(bytes).map_err(|_| "not a P-256 point".to_string())
}

/// Derive i2r / r2i keys exactly as .NET DeriveKeyFromHash + HKDF do.
pub fn derive_keys(
    own_secret: p256::ecdh::EphemeralSecret,
    peer_public: &[u8],
    transcript: &[u8],
) -> Result<([u8; 32], [u8; 32]), String> {
    let peer = public_from_bytes(peer_public)?;
    let shared = own_secret.diffie_hellman(&peer);
    let z = shared.raw_secret_bytes();
    let ikm = sha256(&[z]);
    let hk = Hkdf::<Sha256>::new(Some(transcript), &ikm);
    let mut i2r = [0u8; 32];
    let mut r2i = [0u8; 32];
    hk.expand(label("octopus-remote/1 key i2r"), &mut i2r)
        .map_err(|_| "HKDF expand i2r failed".to_string())?;
    hk.expand(label("octopus-remote/1 key r2i"), &mut r2i)
        .map_err(|_| "HKDF expand r2i failed".to_string())?;
    Ok((i2r, r2i))
}

/// One direction of the channel: key plus a strictly increasing BE64 record counter.
pub struct Direction {
    cipher: Aes256Gcm,
    counter: Mutex<u64>,
}

impl Direction {
    pub fn new(key: &[u8; 32]) -> Self {
        Self {
            cipher: Aes256Gcm::new(&Key::<Aes256Gcm>::from(*key)),
            counter: Mutex::new(0),
        }
    }

    fn nonce_for(counter: u64) -> [u8; 12] {
        let mut n = [0u8; 12];
        n[4..].copy_from_slice(&counter.to_be_bytes());
        n
    }

    pub fn seal(&self, plaintext: &[u8], aad: &[u8]) -> Vec<u8> {
        let mut counter = self.counter.lock().unwrap();
        let nonce = Self::nonce_for(*counter);
        *counter += 1;
        let mut out = self
            .cipher
            .encrypt(&Nonce::from(nonce), Payload {
                msg: plaintext,
                aad,
            })
            .expect("AES-GCM encrypt cannot fail with a 12-byte nonce");
        // aes-gcm returns ciphertext || tag, exactly what the C# format wants.
        out.shrink_to_fit();
        out
    }

    pub fn open(&self, record: &[u8], aad: &[u8]) -> Result<Vec<u8>, String> {
        if record.len() < TAG_LEN {
            return Err("record too short".into());
        }
        let mut counter = self.counter.lock().unwrap();
        let nonce = Self::nonce_for(*counter);
        let plain = self
            .cipher
            .decrypt(&Nonce::from(nonce), Payload {
                msg: record,
                aad,
            })
            .map_err(|_| "AES-GCM authentication failed".to_string())?;
        *counter += 1;
        Ok(plain)
    }
}

pub fn password_key(password: &str, host_public: &[u8; POINT_LEN]) -> [u8; 32] {
    let mut salt = Vec::with_capacity(31 + POINT_LEN);
    salt.extend_from_slice(label("octopus-remote/1 access password"));
    salt.extend_from_slice(host_public);
    let mut out = [0u8; 32];
    pbkdf2::pbkdf2_hmac::<Sha256>(password.as_bytes(), &salt, 600_000, &mut out);
    out
}

pub fn password_proof(
    key: &[u8; 32],
    initiator: bool,
    transcript: &[u8],
    initiator_public: &[u8],
) -> [u8; 32] {
    let mut mac = <Hmac<Sha256> as Mac>::new_from_slice(key).expect("HMAC accepts any key length");
    mac.update(if initiator {
        label("octopus-remote/1 password initiator")
    } else {
        label("octopus-remote/1 password responder")
    });
    mac.update(transcript);
    mac.update(initiator_public);
    let out = mac.finalize().into_bytes();
    let mut a = [0u8; 32];
    a.copy_from_slice(&out);
    a
}

pub fn constant_time_eq(a: &[u8], b: &[u8]) -> bool {
    if a.len() != b.len() {
        return false;
    }
    let mut diff = 0u8;
    for (x, y) in a.iter().zip(b.iter()) {
        diff |= x ^ y;
    }
    diff == 0
}

pub fn compute_sas(transcript: &[u8], initiator_public: &[u8]) -> String {
    let h = sha256(&[label("octopus-remote/1 sas"), transcript, initiator_public]);
    let n = u32::from_be_bytes([h[0], h[1], h[2], h[3]]) % 1_000_000;
    format!("{n:06}")
}
