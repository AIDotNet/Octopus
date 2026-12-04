//! Frame layer: 6-byte header + payload, inside a GCM record, inside a WS message.

pub const FT_REQUEST: u8 = 0x01;
pub const FT_RESPONSE: u8 = 0x02;
pub const FT_NOTIFICATION: u8 = 0x03;
pub const FT_PING: u8 = 0x04;
pub const FT_PONG: u8 = 0x05;
pub const FT_OUTPUT: u8 = 0x10;
pub const FT_RECORD: u8 = 0x11;
pub const FT_INPUT: u8 = 0x12;
pub const FT_ACK: u8 = 0x13;
pub const FT_SNAPSHOT: u8 = 0x14;

pub const FLAG_NONE: u8 = 0;
pub const FLAG_DROPPABLE: u8 = 0x01;
pub const FLAG_HIGH_PRIORITY: u8 = 0x04;

#[derive(Clone, Debug)]
pub struct Frame {
    pub typ: u8,
    pub flags: u8,
    pub channel: u32,
    pub payload: Vec<u8>,
}

impl Frame {
    pub fn new(typ: u8, channel: u32, payload: Vec<u8>) -> Self {
        Self {
            typ,
            flags: FLAG_NONE,
            channel,
            payload,
        }
    }

    pub fn encode(&self) -> Vec<u8> {
        let mut out = Vec::with_capacity(6 + self.payload.len());
        out.push(self.typ);
        out.push(self.flags);
        out.extend_from_slice(&self.channel.to_le_bytes());
        out.extend_from_slice(&self.payload);
        out
    }

    pub fn decode(msg: &[u8]) -> Result<Self, String> {
        if msg.len() < 6 {
            return Err("frame too short".into());
        }
        Ok(Self {
            typ: msg[0],
            flags: msg[1],
            channel: u32::from_le_bytes([msg[2], msg[3], msg[4], msg[5]]),
            payload: msg[6..].to_vec(),
        })
    }

    pub fn is_known(typ: u8) -> bool {
        matches!(
            typ,
            FT_REQUEST
                | FT_RESPONSE
                | FT_NOTIFICATION
                | FT_PING
                | FT_PONG
                | FT_OUTPUT
                | FT_RECORD
                | FT_INPUT
                | FT_ACK
                | FT_SNAPSHOT
                | 0x15 | 0x16 | 0x17
        )
    }
}

/// Build an Output frame payload: LE u64 position, then raw terminal bytes.
pub fn output_payload(pos: u64, data: &[u8]) -> Vec<u8> {
    let mut p = Vec::with_capacity(8 + data.len());
    p.extend_from_slice(&pos.to_le_bytes());
    p.extend_from_slice(data);
    p
}

/// Build a Record frame payload: LE u64 position, kind, then kind-specific bytes.
pub fn record_resize_payload(pos: u64, cols: u16, rows: u16) -> Vec<u8> {
    let mut p = Vec::with_capacity(13);
    p.extend_from_slice(&pos.to_le_bytes());
    p.push(1); // kind = Resize
    p.extend_from_slice(&cols.to_le_bytes());
    p.extend_from_slice(&rows.to_le_bytes());
    p
}

pub fn record_reset_payload(pos: u64) -> Vec<u8> {
    let mut p = Vec::with_capacity(9);
    p.extend_from_slice(&pos.to_le_bytes());
    p.push(2); // kind = Reset
    p
}

/// Build one Snapshot frame payload: `[u8 last][bytes...]` (max 256 KiB per frame).
pub fn snapshot_payload(last: bool, bytes: &[u8]) -> Vec<u8> {
    let mut p = Vec::with_capacity(1 + bytes.len());
    p.push(if last { 1 } else { 0 });
    p.extend_from_slice(bytes);
    p
}

pub fn error_payload(id: serde_json::Value, code: i32, message: &str) -> Vec<u8> {
    serde_json::json!({
        "id": id,
        "error": { "code": code, "message": message }
    })
    .to_string()
    .into_bytes()
}

pub fn result_payload(id: serde_json::Value, result: serde_json::Value) -> Vec<u8> {
    serde_json::json!({ "id": id, "result": result })
        .to_string()
        .into_bytes()
}
