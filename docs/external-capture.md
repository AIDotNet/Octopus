# External capture drafts

On macOS, turn on **Settings → General → Accept external captures** to let local
screenshot tools add images and context to a chat draft. The listener is off by
default so users explicitly opt in to accepting draft content from programs
running under their account. Turning the setting off closes the listener.
Linux and Windows currently do not support this feature.

## Transport and request (version 1)

Open a Unix stream socket at `~/.octopus/capture/draft.sock`. For an instance
using `OCTOPUS_DATA_DIR`, use `$OCTOPUS_DATA_DIR/capture/draft.sock`. The
directory is private (`0700`), the socket is owner-only (`0600`), and Octopus
checks the peer's user ID. A connection carries one request. The listener
handles each connection within a five-second deadline for stream I/O.

Send two 32-bit big-endian lengths (JSON byte count, then PNG byte count),
followed by the UTF-8 JSON and then the raw PNG bytes. For example:

```json
{"version":1,"source":"Screenshot tool","context":"Window: Example\nSelected text: …","cardBounds":true}
```

- `version` must be the integer `1`.
- `source` and `context` are nonblank strings. `source` is the card label
  (up to 256 UTF-16 code units). `context` is plain text, for example the
  window title, URL, accessibility text or OCR output.
- `cardBounds` is optional and defaults to `false`.
- The JSON limit is 2,000,000 bytes. The image must be a decodable PNG, up to
  40,000,000 bytes and 24,000,000 pixels. A draft accepts up to four capture
  cards and about 40 MB of combined PNG data.

## Reply and draft behavior

The first reply byte is:

| Byte | Meaning |
| --- | --- |
| `0` | Rejected. This includes malformed requests and a lack of an eligible draft. |
| `1` | Added to a draft. No coordinates follow. |
| `2` | Added to a draft. Four 64-bit big-endian IEEE 754 doubles follow, in x, y, width, height order. |

The optional rectangle describes the thumbnail in global macOS screen
coordinates (points, top-left origin). It is available when requested and the
card lays out in time. Octopus closes the connection after the reply.

Octopus chooses the most recently used, still-open local GUI conversation that
accepts images. It preserves existing draft text and attachments. Removing the
card removes its context. Sending the draft sends the original PNG as an image
attachment and appends the full context to the prompt text.

Octopus does not queue rejected captures. If the listener is off or there is no
eligible conversation, the client can retain the capture or offer it via the
clipboard. A connection that closes without a reply can be ambiguous if the
card was already added. Avoid automatically retrying it.
