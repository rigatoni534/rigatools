# Rigatools wire protocol, version 1

This file is the contract between the Rigatools desktop app (the server, and later also a client) and every other client, starting with the Android app.

- Owner: `shared/`. Do not put app code here.
- Status: design fixed for version 1. No server or client implements it yet.
- Machine-readable copy: `protocol.schema.json`.

## 1. Design in one page

| Question | Answer |
| --- | --- |
| Port | TCP **6767** on one interface only. |
| Control channel | **WebSocket** on `ws://<host>:6767/ws`, text frames with JSON, UTF-8. |
| File bytes | **HTTP/1.1** `PUT` and `GET` on the same port. Not inside the WebSocket. |
| Why WebSocket, not raw TCP | One connection carries messages, file offers, call signalling, screen frames and input events in both directions. WebSocket gives framing, ordered delivery, ping/pong keepalive and standard close codes for free. Raw TCP would need a hand-written frame parser. HTTP-only would need polling. |
| Why files over HTTP | A file can be 8 GiB. Base64 inside JSON adds 33% and forces the whole control channel to wait. `PUT`/`GET` streams bytes, supports `Range` for resume and keeps memory flat. |
| Why not WebRTC for voice and screen in v1 | It needs an ICE/SDP stack on both sides. Version 1 sends audio and JPEG frames inside the WebSocket. `voice.ice` exists so a later version can switch to WebRTC without a new handshake shape. |
| Encoding | JSON objects with exact field names. Timestamps are ISO-8601 UTC with milliseconds. Binary data is base64 (standard alphabet, padded). |
| Versioning | Integer `v` in every envelope. Version 1 only, for now. Additive fields keep `v = 1`. Breaking changes bump `v`. |

## 2. Security and binding rules

These rules are part of the protocol, not a deployment note.

1. **Bind to the Tailscale interface only, by default.** On start the server lists the network interfaces, picks the one that owns a Tailscale address (`100.64.0.0/10`, usually `tailscale0` / "Tailscale"), and binds to that IPv4 address. Example: `100.101.102.103:6767`.
2. **Loopback fallback.** If Tailscale is not running, the server binds to `127.0.0.1` only and logs a warning. It never falls back to `0.0.0.0`.
3. **Never port-forward.** The server does not use UPnP, NAT-PMP or PCP. No firewall rule for a public or private LAN interface is created. The Tailscale tunnel is the only way in. This is a fixed rule: the server refuses a bind address outside `100.64.0.0/10` and `127.0.0.0/8` unless the user changes an explicit setting and restarts.
4. **Token on the first message.** After the WebSocket opens, the client must send `hello` with the shared `token` as its first message. The server compares the token in constant time. If the token is missing, wrong, or `hello` is not the first message, the server sends `reject` with code `auth_failed`, closes with WebSocket close code **4401**, and writes one log line with the remote address. It does not repeat the token in the error.
5. **Token shape.** 26 characters of lowercase base32 (130 bits, no padding). The desktop app generates it on first run, stores it in `%APPDATA%\Rigatools\token` with owner-only access, shows it as text and as a QR code, and has a "rotate" button that disconnects all peers.
6. **No TLS in v1.** Tailscale runs WireGuard, so the traffic is encrypted and authenticated on the wire. If someone changes the bind address to a non-Tailscale interface, the server must refuse to start until `tls = true` is configured. State this in the UI.
7. **No unauthenticated surface.** `/health` returns only the app name, protocol version and server version. It never returns the token, peer list, or file list. `/files/*` needs the token.
8. **File writes are contained.** The server cleans each name (no path separators, no `..`, no control characters, no reserved Windows names), caps length at 120 characters, saves into `%USERPROFILE%\Downloads\Rigatools\`, adds ` (2)` on collision, refuses a size above `maxFileBytes`, and never executes or opens a received file by itself.
9. **Remote control is off until the local user turns it on.** Screen sharing and input injection each have their own switch. While either is on, the desktop shows a visible indicator. `input.event` from a client without permission gets `error` with code `not_allowed`.
10. **Rate limits.** See section 7.

## 3. Transport details

### 3.1 Endpoints on port 6767

| Method | Path | Auth | Purpose |
| --- | --- | --- | --- |
| `GET` | `/health` | none | Liveness: `{ "v": 1, "app": "Rigatools", "version": "0.1.0", "status": "ok" }` |
| `GET` | `/ws` | `hello` token | WebSocket control channel. Subprotocol: none. |
| `PUT` | `/files/{transferId}` | `X-Rigatools-Token` header | Upload the bytes of an accepted transfer. `Content-Type: application/octet-stream`. `Content-Length` is required. |
| `GET` | `/files/{transferId}` | `X-Rigatools-Token` header | Download a server-offered transfer. Supports `Range: bytes=start-end`. |
| `GET` | `/files` | `X-Rigatools-Token` header | List transfers this session may see: `{ "files": [ { "transferId": string, "name": string, "size": integer, "sha256": string, "createdAt": ISO-8601 string, "direction": "upload" or "download" } ] }` |
| `DELETE` | `/files/{transferId}` | `X-Rigatools-Token` header | Delete a transfer this session owns. |

Anything else on the port returns `404` with JSON `{ "v": 1, "error": "not_found" }`.

Transfer TTL: the server deletes a file it offered 24 hours after the offer, or 1 hour after a successful download, whichever comes first. Uploaded files stay until the user deletes them with `DELETE /files/{transferId}`.

`/mcp` is reserved for the MCP endpoint. It is not part of this protocol version and gets its own document.

### 3.2 WebSocket use

- Every application message is one **text** frame that holds one JSON envelope. One frame, one message.
- **Binary** frames are reserved. Version 1 clients must ignore them and must not send them.
- Control frames: the server sends a WebSocket `ping` every 20 s and closes a connection that sends nothing for 90 s (close code `4408`).
- Message order is the order of the frames on the connection. There is no reordering and no per-message sequence number for control messages. `seq` exists only inside media streams (`screen.frame`, `voice.frame`).
- Maximum frame sizes: 64 KiB for control messages, 2 MiB for `screen.frame`, 4 KiB for `voice.frame`. A larger message is an error `limit_exceeded` and the message is dropped.

### 3.3 Envelope

Every message has this outer shape:

```json
{
  "v": 1,
  "type": "ack",
  "id": "0f8fad5b-d9cb-469f-a165-70867728950e",
  "ts": "2026-12-14T10:15:30.250Z",
  "replyTo": "3f1e2d3c-4b5a-4968-8776-655443322110",
  "payload": { "status": "ok" }
}
```

| Field | Type | Required | Notes |
| --- | --- | --- | --- |
| `v` | integer | yes | Protocol version. Must be `1`. |
| `type` | string | yes | One of the names in section 5. Case sensitive, dot separated. |
| `id` | string (UUID v4) | yes | Unique for the sender and the session. Used by `replyTo`. |
| `ts` | string (ISO-8601) | yes | Time the sender created the message, UTC, milliseconds. Informational only. |
| `replyTo` | string (UUID) | no | `id` of the message this one answers. |
| `payload` | object | yes | Type-specific. May be `{}`. |

Rules:

- A client ignores unknown fields inside `payload`. Payloads may grow new optional fields without a version bump.
- The envelope keeps a fixed set of fields. An extra field at the top level is `bad_message`, because that usually means the sender and receiver disagree about the protocol.
- An unknown `type` gets `error` with code `unsupported_type` and `replyTo` set to the offending `id`. The session stays open.
- A malformed envelope gets `error` with code `bad_message`, then close code `4400` if the client repeats it.
- The server sets `v` and `ts` on every message it sends. It never forwards a client envelope unchanged.

### 3.4 Identity objects

`device` describes the app that connects:

```json
{
  "kind": "android",
  "name": "Carter Pixel",
  "appVersion": "0.1.0",
  "capabilities": ["message", "file", "voice", "screen.view", "input"]
}
```

| Field | Type | Required | Notes |
| --- | --- | --- | --- |
| `kind` | string | yes | `desktop`, `android` or `cli`. |
| `name` | string | yes | Human name, 1-64 characters. Not trusted, only shown. |
| `appVersion` | string | yes | Semver of the app. |
| `capabilities` | string[] | yes | Subset of `message`, `file`, `voice`, `screen.share`, `screen.view`, `input`. Empty array allowed. |

`peer` is the server's view of a connected client:

```json
{
  "peerId": "a4b3c2d1-e5f6-4a7b-8c9d-0e1f2a3b4c5d",
  "device": {
    "kind": "android",
    "name": "Carter Pixel",
    "appVersion": "0.1.0",
    "capabilities": ["message", "file", "voice", "screen.view", "input"]
  },
  "connectedAt": "2026-12-14T10:15:30.250Z",
  "remoteAddress": "100.101.102.103"
}
```

## 4. Connection flow

```
client                                          server
  |  TCP + WebSocket upgrade to /ws  ------------> |
  |  hello {token, device} ----------------------> |  check token, constant time
  |  <------------------------------ welcome {..}  |  session, peers, limits
  |  <------------------------ presence {snapshot} |
  |  message.send / file.offer / voice.offer ...   |
  |  <------------------- message.received, ack .. |
  |  disconnect {reason:"client_close"} ---------> |
  |  <------------------------------ disconnect    |  close 1000
```

A connection has three states: `waiting_for_hello` (10 s limit), `ready`, `closing`.

- Any message other than `hello` while in `waiting_for_hello` is answered with `reject` and close `4401`.
- A second `hello` on the same connection is an error `bad_message`. The session stays open.
- The same `device.name` plus `kind` may connect twice. Both stay connected. The server does not replace a peer silently.

## 5. Message catalog

Direction keys: `C→S` client to server, `S→C` server to client, `both` either side.

| # | `type` | Direction | Purpose |
| --- | --- | --- | --- |
| 1 | `hello` | C→S | Token and device identity, first message. |
| 2 | `welcome` | S→C | Session accepted: server info, limits, peer list. |
| 3 | `reject` | S→C | Session refused, then close. |
| 4 | `message.send` | C→S | Send a chat message. |
| 5 | `message.received` | S→C | Deliver a chat message, from the server or another peer. |
| 6 | `ack` | both | Confirm a message was handled. |
| 7 | `presence` | S→C | Peer joined, left, or a full snapshot. |
| 8 | `file.offer` | both | Announce a file before any bytes move. |
| 9 | `file.accept` | both | Receiver agrees and states how to fetch or upload. |
| 10 | `file.reject` | both | Receiver refuses. |
| 11 | `file.received` | S→C | Server stored the bytes. |
| 12 | `file.failed` | both | Transfer broke or was cancelled. |
| 13 | `voice.offer` | both | Start a call. |
| 14 | `voice.answer` | both | Accept or decline. |
| 15 | `voice.ice` | both | ICE candidate, reserved for WebRTC. |
| 16 | `voice.frame` | both | One 20 ms block of PCM audio. |
| 17 | `voice.end` | both | Hang up. |
| 18 | `screen.start` | both | Begin a screen stream. |
| 19 | `screen.stop` | both | End a screen stream. |
| 20 | `screen.frame` | S→C | One JPEG frame of the screen. |
| 21 | `input.event` | C→S | Mouse, keyboard or text input for the host. |
| 22 | `error` | both | A non-fatal or fatal problem. |
| 23 | `disconnect` | both | Graceful close with a reason. |
| 24 | `ping` | both | Latency check. |
| 25 | `pong` | both | Answer to `ping` |

A server build may answer a valid type it does not handle with `error` and code `not_implemented`. The session stays open. The first server skeleton uses this answer for file, voice, screen and input messages.

### 5.1 `hello` (C→S)

First message on the socket. No other message is allowed before it.

| Field | Type | Required | Notes |
| --- | --- | --- | --- |
| `payload.token` | string | yes | 26-character lowercase base32 shared token. |
| `payload.device` | object | yes | See section 3.4. |

```json
{
  "v": 1,
  "type": "hello",
  "id": "0f8fad5b-d9cb-469f-a165-70867728950e",
  "ts": "2026-12-14T10:15:30.250Z",
  "payload": {
    "token": "k7m2q4x3b5d6f7h2j4l6n2p4rt",
    "device": {
      "kind": "android",
      "name": "Carter Pixel",
      "appVersion": "0.1.0",
      "capabilities": ["message", "file", "voice", "screen.view", "input"]
    }
  }
}
```

### 5.2 `welcome` (S→C)

| Field | Type | Required | Notes |
| --- | --- | --- | --- |
| `payload.server.name` | string | yes | Computer name. |
| `payload.server.version` | string | yes | Desktop app version. |
| `payload.server.protocol` | integer | yes | `1`. |
| `payload.server.port` | integer | yes | `6767`. |
| `payload.server.capabilities` | string[] | yes | What the server can do. |
| `payload.session.sessionId` | string (UUID) | yes | New per connection. |
| `payload.session.peerId` | string (UUID) | yes | Identity of this client for the session. |
| `payload.peers` | object[] | yes | Other connected peers as `peer` objects. May be empty. |
| `payload.limits` | object | yes | See below. |

`limits` fields: `maxFileBytes` (integer), `maxControlBytes` (integer), `maxFrameBytes` (integer), `voiceFrameMs` (integer), `screenMaxFps` (integer).

```json
{
  "v": 1,
  "type": "welcome",
  "id": "6b5a4938-2716-4f5e-8d7c-3b2a1908f7e6",
  "ts": "2026-12-14T10:15:30.512Z",
  "replyTo": "0f8fad5b-d9cb-469f-a165-70867728950e",
  "payload": {
    "server": {
      "name": "CARTER-DESKTOP",
      "version": "0.1.0",
      "protocol": 1,
      "port": 6767,
      "capabilities": ["message", "file", "voice", "screen.share", "input"]
    },
    "session": {
      "sessionId": "9c8b7a65-4321-4fed-8cba-0987654321fe",
      "peerId": "a4b3c2d1-e5f6-4a7b-8c9d-0e1f2a3b4c5d"
    },
    "peers": [],
    "limits": {
      "maxFileBytes": 8589934592,
      "maxControlBytes": 65536,
      "maxFrameBytes": 2097152,
      "voiceFrameMs": 20,
      "screenMaxFps": 10
    }
  }
}
```

### 5.3 `reject` (S→C)

Sent once, then the server closes.

| Field | Type | Required | Notes |
| --- | --- | --- | --- |
| `payload.code` | string | yes | `auth_failed`, `version_unsupported`, `busy`, `not_allowed`. |
| `payload.message` | string | yes | Human text, safe to show. Never contains the token. |
| `payload.retryAfterMs` | integer | no | Hint for `busy`. |

```json
{
  "v": 1,
  "type": "reject",
  "id": "2a1b0c9d-8e7f-4a6b-9c0d-1e2f3a4b5c6d",
  "ts": "2026-12-14T10:15:31.004Z",
  "payload": {
    "code": "auth_failed",
    "message": "The token was not accepted. Check the token on the desktop."
  }
}
```

Close codes for `reject`: `4401` auth, `4400` version, `4429` busy.

### 5.4 `message.send` (C→S)

| Field | Type | Required | Notes |
| --- | --- | --- | --- |
| `payload.text` | string | yes | 1-8000 characters after trim. |
| `payload.to` | string (UUID) or null | no | Target `peerId`. Omit or send `null` to reach the host app. |

```json
{
  "v": 1,
  "type": "message.send",
  "id": "13e57c2a-6d94-4c0b-b3a1-77e9c2f4a8d0",
  "ts": "2026-12-14T10:16:02.118Z",
  "payload": {
    "text": "Build finished on the desktop.",
    "to": null
  }
}
```

### 5.5 `message.received` (S→C)

| Field | Type | Required | Notes |
| --- | --- | --- | --- |
| `payload.messageId` | string (UUID) | yes | Stable id for display and dedupe. |
| `payload.fromPeerId` | string (UUID) | yes | Sender. The server itself uses the nil UUID `00000000-0000-0000-0000-000000000000`. |
| `payload.fromName` | string | yes | Sender device name, or `Rigatools`. |
| `payload.text` | string | yes | Message text. |
| `payload.sentAt` | string (ISO-8601) | yes | Original send time. |

```json
{
  "v": 1,
  "type": "message.received",
  "id": "8f7e6d5c-4b3a-4291-8076-5e4d3c2b1a09",
  "ts": "2026-12-14T10:16:02.145Z",
  "payload": {
    "messageId": "13e57c2a-6d94-4c0b-b3a1-77e9c2f4a8d0",
    "fromPeerId": "a4b3c2d1-e5f6-4a7b-8c9d-0e1f2a3b4c5d",
    "fromName": "Carter Pixel",
    "text": "Build finished on the desktop.",
    "sentAt": "2026-12-14T10:16:02.118Z"
  }
}
```

### 5.6 `ack` (both)

| Field | Type | Required | Notes |
| --- | --- | --- | --- |
| `payload.status` | string | yes | `ok` or `error`. |
| `payload.detail` | string | no | Short reason for `error`. |

The confirmed message is named by the envelope `replyTo`. There is no separate id inside the payload.

```json
{
  "v": 1,
  "type": "ack",
  "id": "b2a1c0d9-8e7f-4b6a-9c5d-3e2f1a0b9c8d",
  "ts": "2026-12-14T10:16:02.150Z",
  "replyTo": "13e57c2a-6d94-4c0b-b3a1-77e9c2f4a8d0",
  "payload": { "status": "ok" }
}
```

### 5.7 `presence` (S→C)

| Field | Type | Required | Notes |
| --- | --- | --- | --- |
| `payload.event` | string | yes | `snapshot`, `joined` or `left`. |
| `payload.peers` | object[] | yes | Full list for `snapshot`; the current list for `joined` and `left`. |
| `payload.peer` | object | no | The peer that joined or left. |

```json
{
  "v": 1,
  "type": "presence",
  "id": "c3b2a1d0-9e8f-4c7b-a6d5-4f3e2d1c0b9a",
  "ts": "2026-12-14T10:17:44.008Z",
  "payload": {
    "event": "joined",
    "peer": {
      "peerId": "5e4d3c2b-1a09-4876-b5e4-3d2c1b0a9f8e",
      "device": {
        "kind": "desktop",
        "name": "CARTER-DESKTOP",
        "appVersion": "0.1.0",
        "capabilities": ["message", "file", "voice", "screen.share", "input"]
      },
      "connectedAt": "2026-12-14T10:17:44.008Z",
      "remoteAddress": "127.0.0.1"
    },
    "peers": [
      {
        "peerId": "a4b3c2d1-e5f6-4a7b-8c9d-0e1f2a3b4c5d",
        "device": {
          "kind": "android",
          "name": "Carter Pixel",
          "appVersion": "0.1.0",
          "capabilities": ["message", "file", "voice", "screen.view", "input"]
        },
        "connectedAt": "2026-12-14T10:15:30.250Z",
        "remoteAddress": "100.101.102.103"
      },
      {
        "peerId": "5e4d3c2b-1a09-4876-b5e4-3d2c1b0a9f8e",
        "device": {
          "kind": "desktop",
          "name": "CARTER-DESKTOP",
          "appVersion": "0.1.0",
          "capabilities": ["message", "file", "voice", "screen.share", "input"]
        },
        "connectedAt": "2026-12-14T10:17:44.008Z",
        "remoteAddress": "127.0.0.1"
      }
    ]
  }
}
```

### 5.8 `file.offer` (both)

Announces a file. No bytes move until `file.accept`.

Scope in version 1: every transfer is between one client and the host app, and the server relays it. A client cannot send a file to another client, and `file.offer` has no `to` field. A server offer is claimed by the first peer that accepts; a later accept gets `file.reject` with reason `busy`.

| Field | Type | Required | Notes |
| --- | --- | --- | --- |
| `payload.transferId` | string (UUID) | yes | Id for the whole transfer. |
| `payload.name` | string | yes | File name only, no folders. Sanitised by the server. |
| `payload.size` | integer | yes | Bytes. 0 allowed for an empty file. |
| `payload.mime` | string | yes | Best guess, `application/octet-stream` if unknown. |
| `payload.sha256` | string | no | Lowercase hex. Receiver verifies it when present. |
| `payload.downloadUrl` | string or null | no | Set by the server when the server sends the file. Absolute URL path, for example `/files/9f8e...`. `null` or absent when a client sends the file. |

```json
{
  "v": 1,
  "type": "file.offer",
  "id": "d4c3b2a1-e0f9-4d8c-b7a6-5e4f3d2c1b0a",
  "ts": "2026-12-14T10:20:00.000Z",
  "payload": {
    "transferId": "9f8e7d6c-5b4a-4392-8170-6f5e4d3c2b1a",
    "name": "screenshot.png",
    "size": 482113,
    "mime": "image/png",
    "sha256": "a3f1c8e0d9b7a6c5e4f3d2c1b0a9f8e7d6c5b4a39281706f5e4d3c2b1a09f8e7",
    "downloadUrl": null
  }
}
```

### 5.9 `file.accept` (both)

| Field | Type | Required | Notes |
| --- | --- | --- | --- |
| `payload.transferId` | string (UUID) | yes | From the offer. |
| `payload.uploadUrl` | string or null | no | Where the sender must `PUT` the bytes. The server sets this when it accepts a client upload: `/files/{transferId}`. Absent when the sender is the server. |
| `payload.resumeFrom` | integer | no | Byte offset the receiver already has. `0` means start. |

```json
{
  "v": 1,
  "type": "file.accept",
  "id": "e5d4c3b2-a1f0-4e9d-8c7b-6a5f4e3d2c1b",
  "ts": "2026-12-14T10:20:00.400Z",
  "replyTo": "d4c3b2a1-e0f9-4d8c-b7a6-5e4f3d2c1b0a",
  "payload": {
    "transferId": "9f8e7d6c-5b4a-4392-8170-6f5e4d3c2b1a",
    "uploadUrl": "/files/9f8e7d6c-5b4a-4392-8170-6f5e4d3c2b1a",
    "resumeFrom": 0
  }
}
```

Upload and download flows:

```
client -> server upload

 client                                                     server
   file.offer {transferId, name, size, sha256}  ---------->  checks size, name, disk space
   <-------------------------------- file.accept {uploadUrl}
   PUT /files/{transferId}  (token header, raw bytes) ----->  streams to Downloads\Rigatools
   <-------------------------------- file.received {savedPath, sha256}
   <-------------------------------- ack
```

```
server -> client download

 client                                                     server
   <-------------------------------- file.offer {downloadUrl, size, sha256}
   file.accept {transferId}  ----------------------------->  marks the transfer claimed
   GET /files/{transferId} (token header) <----------------  streams bytes, Range supported
   ack {of: offer id}  ------------------------------------>  server deletes after the TTL
```

### 5.10 `file.reject` (both)

| Field | Type | Required | Notes |
| --- | --- | --- | --- |
| `payload.transferId` | string (UUID) | yes | From the offer. |
| `payload.reason` | string | yes | `declined`, `too_large`, `no_space`, `unsupported_name`, `busy`. |

```json
{
  "v": 1,
  "type": "file.reject",
  "id": "f6e5d4c3-b2a1-4f0e-9d8c-7b6a5f4e3d2c",
  "ts": "2026-12-14T10:20:01.000Z",
  "replyTo": "d4c3b2a1-e0f9-4d8c-b7a6-5e4f3d2c1b0a",
  "payload": {
    "transferId": "9f8e7d6c-5b4a-4392-8170-6f5e4d3c2b1a",
    "reason": "too_large"
  }
}
```

### 5.11 `file.received` (S→C)

| Field | Type | Required | Notes |
| --- | --- | --- | --- |
| `payload.transferId` | string (UUID) | yes | Transfer id. |
| `payload.name` | string | yes | Name after sanitising. |
| `payload.size` | integer | yes | Bytes written. |
| `payload.sha256` | string | yes | Lowercase hex of the received bytes. |
| `payload.savedPath` | string | yes | Full path on the desktop. |
| `payload.fromPeerId` | string (UUID) | yes | Who sent it. |

```json
{
  "v": 1,
  "type": "file.received",
  "id": "0a1b2c3d-4e5f-4061-8273-8495a6b7c8d9",
  "ts": "2026-12-14T10:20:03.900Z",
  "payload": {
    "transferId": "9f8e7d6c-5b4a-4392-8170-6f5e4d3c2b1a",
    "name": "screenshot.png",
    "size": 482113,
    "sha256": "a3f1c8e0d9b7a6c5e4f3d2c1b0a9f8e7d6c5b4a39281706f5e4d3c2b1a09f8e7",
    "savedPath": "C:\\Users\\Carter\\Downloads\\Rigatools\\screenshot.png",
    "fromPeerId": "a4b3c2d1-e5f6-4a7b-8c9d-0e1f2a3b4c5d"
  }
}
```

### 5.12 `file.failed` (both)

| Field | Type | Required | Notes |
| --- | --- | --- | --- |
| `payload.transferId` | string (UUID) | yes | Transfer id. |
| `payload.reason` | string | yes | `cancelled`, `hash_mismatch`, `size_mismatch`, `io_error`, `timeout`, `token_invalid`. |

```json
{
  "v": 1,
  "type": "file.failed",
  "id": "1b2c3d4e-5f60-4172-8394-a5b6c7d8e9f0",
  "ts": "2026-12-14T10:20:05.000Z",
  "payload": {
    "transferId": "9f8e7d6c-5b4a-4392-8170-6f5e4d3c2b1a",
    "reason": "hash_mismatch"
  }
}
```

### 5.13 `voice.offer` (both)

| Field | Type | Required | Notes |
| --- | --- | --- | --- |
| `payload.callId` | string (UUID) | yes | Call id. |
| `payload.to` | string (UUID) or null | no | Target `peerId`. Omit or send `null` for the host app. |
| `payload.audio.codec` | string | yes | `pcm16` in version 1. |
| `payload.audio.sampleRate` | integer | yes | `16000`. |
| `payload.audio.channels` | integer | yes | `1`. |
| `payload.audio.frameMs` | integer | yes | `20`. |

```json
{
  "v": 1,
  "type": "voice.offer",
  "id": "2c3d4e5f-6071-4283-94a5-b6c7d8e9f0a1",
  "ts": "2026-12-14T10:25:00.000Z",
  "payload": {
    "callId": "3d4e5f60-7182-4394-a5b6-c7d8e9f0a1b2",
    "audio": { "codec": "pcm16", "sampleRate": 16000, "channels": 1, "frameMs": 20 }
  }
}
```

### 5.14 `voice.answer` (both)

| Field | Type | Required | Notes |
| --- | --- | --- | --- |
| `payload.callId` | string (UUID) | yes | Call id. |
| `payload.accept` | boolean | yes | `true` to talk, `false` to decline. |
| `payload.reason` | string | no | `declined`, `busy`, `no_microphone`, `permission_denied`. |

```json
{
  "v": 1,
  "type": "voice.answer",
  "id": "4e5f6071-8293-44a5-b6c7-d8e9f0a1b2c3",
  "ts": "2026-12-14T10:25:03.500Z",
  "replyTo": "2c3d4e5f-6071-4283-94a5-b6c7d8e9f0a1",
  "payload": { "callId": "3d4e5f60-7182-4394-a5b6-c7d8e9f0a1b2", "accept": true }
}
```

State machine: `idle → ringing` (`voice.offer`) `→ active` (`voice.answer` with `accept: true`) `→ ended` (`voice.end`). A second offer while not `idle` is `error` code `busy`. If no answer arrives in 45 s, both sides go back to `idle`.

### 5.15 `voice.ice` (both)

Reserved. Version 1 relays PCM in `voice.frame` and does not use ICE. A version 1 peer that receives `voice.ice` must parse it and ignore it. A later version uses these to build a WebRTC session.

| Field | Type | Required | Notes |
| --- | --- | --- | --- |
| `payload.callId` | string (UUID) | yes | Call id. |
| `payload.candidate` | string | yes | ICE candidate line, as in SDP. |
| `payload.sdpMid` | string | yes | Media id. |
| `payload.sdpMLineIndex` | integer | yes | Media index. |

```json
{
  "v": 1,
  "type": "voice.ice",
  "id": "5f607182-93a4-45b6-c7d8-e9f0a1b2c3d4",
  "ts": "2026-12-14T10:25:03.700Z",
  "payload": {
    "callId": "3d4e5f60-7182-4394-a5b6-c7d8e9f0a1b2",
    "candidate": "candidate:1 1 udp 2122260223 100.101.102.103 52144 typ host",
    "sdpMid": "audio",
    "sdpMLineIndex": 0
  }
}
```

### 5.16 `voice.frame` (both)

One block of audio. 20 ms of 16 kHz mono PCM16 is 640 bytes, which is 856 base64 characters.

| Field | Type | Required | Notes |
| --- | --- | --- | --- |
| `payload.callId` | string (UUID) | yes | Call id. |
| `payload.seq` | integer | yes | Starts at 0, +1 per frame. Dropped frames are gaps. |
| `payload.data` | string (base64) | yes | PCM16 little-endian, mono. Max 4 KiB after decoding. |

```json
{
  "v": 1,
  "type": "voice.frame",
  "id": "60718293-a4b5-46c7-d8e9-f0a1b2c3d4e5",
  "ts": "2026-12-14T10:25:04.020Z",
  "payload": {
    "callId": "3d4e5f60-7182-4394-a5b6-c7d8e9f0a1b2",
    "seq": 0,
    "data": "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=="
  }
}
```

### 5.17 `voice.end` (both)

| Field | Type | Required | Notes |
| --- | --- | --- | --- |
| `payload.callId` | string (UUID) | yes | Call id. |
| `payload.reason` | string | yes | `hangup`, `declined`, `timeout`, `error`, `server_shutdown`. |

```json
{
  "v": 1,
  "type": "voice.end",
  "id": "718293a4-b5c6-47d8-e9f0-a1b2c3d4e5f6",
  "ts": "2026-12-14T10:27:30.000Z",
  "payload": { "callId": "3d4e5f60-7182-4394-a5b6-c7d8e9f0a1b2", "reason": "hangup" }
}
```

### 5.18 `screen.start` (both)

| Field | Type | Required | Notes |
| --- | --- | --- | --- |
| `payload.shareId` | string (UUID) | yes | Id for this stream. |
| `payload.display` | integer | yes | Monitor index, `0` is the primary. `-1` means all monitors as one image. |
| `payload.maxWidth` | integer | yes | Downscale target. `160..3840`. |
| `payload.fps` | integer | yes | `1..10`. Server caps at `limits.screenMaxFps`. |
| `payload.format` | string | yes | `jpeg` in version 1. |
| `payload.quality` | integer | yes | `20..90`. |
| `payload.includeCursor` | boolean | yes | Draw the mouse cursor into the frame. |

```json
{
  "v": 1,
  "type": "screen.start",
  "id": "8293a4b5-c6d7-48e9-f0a1-b2c3d4e5f607",
  "ts": "2026-12-14T10:30:00.000Z",
  "payload": {
    "shareId": "93a4b5c6-d7e8-49f0-a1b2-c3d4e5f60718",
    "display": 0,
    "maxWidth": 1280,
    "fps": 8,
    "format": "jpeg",
    "quality": 60,
    "includeCursor": true
  }
}
```

The receiver answers `ack`. Then the host sends `screen.frame` for that `shareId`.

Direction rules for version 1:

- The host sends `screen.frame` for a share it started. A client never sends frames.
- A client may send `screen.start` as a request. The host answers `ack` and starts frames, or `error` with `not_allowed` or `busy`.
- The client capability `screen.share` means "can ask to view". Publishing a phone screen to the PC is not in version 1.
- A client that starts a stream against itself is a local preview and is out of scope.

### 5.19 `screen.stop` (both)

| Field | Type | Required | Notes |
| --- | --- | --- | --- |
| `payload.shareId` | string (UUID) | yes | Id from `screen.start`. |
| `payload.reason` | string | yes | `user`, `peer_left`, `permission_revoked`, `error`. |

```json
{
  "v": 1,
  "type": "screen.stop",
  "id": "a4b5c6d7-e8f9-40a1-b2c3-d4e5f6071829",
  "ts": "2026-12-14T10:32:00.000Z",
  "payload": { "shareId": "93a4b5c6-d7e8-49f0-a1b2-c3d4e5f60718", "reason": "user" }
}
```

### 5.20 `screen.frame` (S→C)

| Field | Type | Required | Notes |
| --- | --- | --- | --- |
| `payload.shareId` | string (UUID) | yes | Id from `screen.start`. |
| `payload.seq` | integer | yes | Starts at 0, +1 per frame. |
| `payload.width` | integer | yes | Pixel width of this JPEG. |
| `payload.height` | integer | yes | Pixel height of this JPEG. |
| `payload.format` | string | yes | `jpeg`. |
| `payload.data` | string (base64) | yes | JPEG bytes. Keep the whole message under 2 MiB. |

```json
{
  "v": 1,
  "type": "screen.frame",
  "id": "b5c6d7e8-f9a0-41b2-c3d4-e5f60718293a",
  "ts": "2026-12-14T10:30:00.125Z",
  "payload": {
    "shareId": "93a4b5c6-d7e8-49f0-a1b2-c3d4e5f60718",
    "seq": 0,
    "width": 1280,
    "height": 720,
    "format": "jpeg",
    "data": "/9j/4AAQSkZJRgABAQEAYABgAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0a"
  }
}
```

The `data` value above is cut short. A real frame holds the complete JPEG. Decoded size must keep the whole message under the 2 MiB limit.

Frames are best effort. A viewer shows the newest frame and skips older ones. A missing `seq` is not an error. If no frame arrives for 5 s while a share is active, the viewer shows "reconnecting" and sends `ping`.

### 5.21 `input.event` (C→S)

Remote control input for the host desktop. The server applies it only when the local user has enabled remote control. Coordinates are **normalised to the shared frame**: `0.0,0.0` is the top-left corner of the shared image, `1.0,1.0` the bottom-right. The server maps them to the desktop with its own scaling.

| Field | Type | Required | Notes |
| --- | --- | --- | --- |
| `payload.kind` | string | yes | `pointer.move`, `pointer.button`, `wheel`, `key` or `text`. |
| `payload.x` | number | for `pointer.move`, `pointer.button` | `0.0..1.0`. |
| `payload.y` | number | for `pointer.move`, `pointer.button` | `0.0..1.0`. |
| `payload.button` | string | for `pointer.button` | `left`, `right` or `middle`. |
| `payload.action` | string | for `pointer.button`, `key` | `down`, `up`, `click` (button only) or `press`. |
| `payload.dx` | number | for `wheel` | Horizontal wheel steps, `-10..10`. |
| `payload.dy` | number | for `wheel` | Vertical wheel steps, `-10..10`. |
| `payload.code` | string | for `key` | Key name: a letter/digit (`A`, `7`), or `Escape`, `Enter`, `Tab`, `Backspace`, `Delete`, `Up`, `Down`, `Left`, `Right`, `Home`, `End`, `PageUp`, `PageDown`, `F1`-`F24`, `Space`. |
| `payload.modifiers` | string[] | no | `ctrl`, `alt`, `shift`, `meta`. |
| `payload.text` | string | for `text` | 1-256 characters, typed as text. |

Samples, one per kind:

```json
{ "v": 1, "type": "input.event", "id": "c6d7e8f9-a0b1-42c3-d4e5-f6071829304b", "ts": "2026-12-14T10:31:00.010Z",
  "payload": { "kind": "pointer.move", "x": 0.4231, "y": 0.6875 } }
```

```json
{ "v": 1, "type": "input.event", "id": "d7e8f9a0-b1c2-43d4-e5f6-071829304b5c", "ts": "2026-12-14T10:31:00.060Z",
  "payload": { "kind": "pointer.button", "x": 0.4231, "y": 0.6875, "button": "left", "action": "click" } }
```

```json
{ "v": 1, "type": "input.event", "id": "e8f9a0b1-c2d3-44e5-f607-1829304b5c6d", "ts": "2026-12-14T10:31:01.200Z",
  "payload": { "kind": "wheel", "dx": 0, "dy": -3 } }
```

```json
{ "v": 1, "type": "input.event", "id": "f9a0b1c2-d3e4-45f6-0718-29304b5c6d7e", "ts": "2026-12-14T10:31:02.000Z",
  "payload": { "kind": "key", "code": "S", "action": "press", "modifiers": ["ctrl"] } }
```

```json
{ "v": 1, "type": "input.event", "id": "0b1c2d3e-4f50-4617-2839-4a5b6c7d8e9f", "ts": "2026-12-14T10:31:03.000Z",
  "payload": { "kind": "text", "text": "git status" } }
```

`ack` means the host applied the event. `error` with `not_allowed` means remote control is off.

### 5.22 `error` (both)

| Field | Type | Required | Notes |
| --- | --- | --- | --- |
| `payload.code` | string | yes | See the table in section 8. |
| `payload.message` | string | yes | Human text, safe to show. |
| `payload.fatal` | boolean | no | `true` means the server closes after this. Default `false`. |

The message that caused the error is named by the envelope `replyTo`.

```json
{
  "v": 1,
  "type": "error",
  "id": "1c2d3e4f-5061-4728-394a-5b6c7d8e9f0a",
  "ts": "2026-12-14T10:31:04.000Z",
  "payload": {
    "code": "not_allowed",
    "message": "Remote control is turned off on the desktop.",
    "fatal": false
  }
}
```

### 5.23 `disconnect` (both)

Say goodbye, then close the socket. The receiver may reply with its own `disconnect` before closing.

| Field | Type | Required | Notes |
| --- | --- | --- | --- |
| `payload.reason` | string | yes | `client_close`, `server_shutdown`, `idle_timeout`, `auth_failed`, `replaced`, `error`. |
| `payload.message` | string | no | Human text. |
| `payload.reconnectAfterMs` | integer | no | Hint for the client, typically `1000`, `5000` or `30000`. |

```json
{
  "v": 1,
  "type": "disconnect",
  "id": "2d3e4f50-6172-4839-4a5b-6c7d8e9f0a1b",
  "ts": "2026-12-14T10:40:00.000Z",
  "payload": { "reason": "server_shutdown", "reconnectAfterMs": 5000 }
}
```

### 5.24 `ping` and `pong` (both)

| Field | Type | Required | Notes |
| --- | --- | --- | --- |
| `payload.nonce` | string | yes | Random 1-32 character string chosen by the sender. |

```json
{ "v": 1, "type": "ping", "id": "3e4f5061-7283-494a-5b6c-7d8e9f0a1b2c", "ts": "2026-12-14T10:41:00.000Z", "payload": { "nonce": "8f2a" } }
```

```json
{ "v": 1, "type": "pong", "id": "4f506172-8394-4a5b-6c7d-8e9f0a1b2c3d", "ts": "2026-12-14T10:41:00.012Z", "replyTo": "3e4f5061-7283-494a-5b6c-7d8e9f0a1b2c", "payload": { "nonce": "8f2a" } }
```

WebSocket ping/pong control frames stay for keepalive. The JSON `ping` measures round-trip time for the UI.

## 6. Permission model

| Capability | Who may use it | Gate |
| --- | --- | --- |
| `message` | any authenticated peer | none |
| `file` | any authenticated peer | `maxFileBytes` |
| `voice` | any authenticated peer | the desktop must accept the call, or auto-accept if the local user enabled it |
| `screen.view` | any authenticated peer | the desktop user must start the share |
| `input` | any authenticated peer | remote control must be enabled on the desktop |

A client that asks for something outside its announced `capabilities` gets `error` with code `not_allowed`.

## 7. Timing and limits

| Limit | Value |
| --- | --- |
| `waiting_for_hello` timeout | 10 s, then close `4401` |
| WebSocket keepalive ping | every 20 s |
| Idle timeout (no frames) | 90 s, then `disconnect {idle_timeout}` and close `4408` |
| Control message size | 64 KiB |
| `screen.frame` message size | 2 MiB |
| `voice.frame` payload | 4 KiB decoded |
| `maxFileBytes` | 8 GiB default |
| Screen frame rate | 1-10 fps, default 8 |
| Chat rate | 20 messages/s per peer, then `error {limit_exceeded}` |
| Voice cadence | one frame every 20 ms; more than 60/s is `limit_exceeded` |
| File transfer minimum rate | below 64 KiB/s for 30 s is `file.failed {timeout}` |
| Upload concurrency | 2 per peer |

## 8. Error codes

| Code | Meaning | Fatal |
| --- | --- | --- |
| `bad_message` | Envelope or JSON is not valid. | after a repeat |
| `invalid_field` | A required field is missing or has the wrong type. | no |
| `unsupported_type` | Unknown `type`. | no |
| `unsupported_version` | `v` is not `1`. | yes |
| `auth_failed` | Token missing or wrong. | yes |
| `not_allowed` | Permission or capability is missing. | no |
| `not_found` | Unknown `transferId`, `shareId` or `callId`. | no |
| `busy` | Another call or share is active. | no |
| `limit_exceeded` | Size, rate or count limit hit. | no |
| `internal` | Server fault. Details go to the server log, not the client. | no |
| `timeout` | An operation took too long. | no |
| `not_implemented` | The type is valid, but this server build does not handle it yet. The session stays open. | no |

WebSocket close codes:

| Code | Meaning |
| --- | --- |
| `1000` | Normal close, `disconnect` was exchanged. |
| `1001` | Server is going away. |
| `4400` | Bad handshake or version. |
| `4401` | Token missing or wrong. |
| `4403` | Peer may not do this. |
| `4408` | Idle timeout. |
| `4429` | Rate limit or server busy. |
| `1011` | Server fault. |

## 9. Versioning and change rules

1. `v` is an integer. The server accepts exactly `1` today. Anything else gets `reject {version_unsupported}` and close `4400`.
2. Additive changes (new optional field, new message type, new capability) keep `v = 1`. Clients must ignore what they do not know.
3. A change to the meaning of a field, a removed field, or a new required field bumps `v`.
4. Both apps name the protocol version they speak in their about screen.
5. Models and field names in this file are the source of truth. When code and this file disagree, the file is wrong until it is fixed in a pull request that also bumps the version.

## 10. Not in version 1

- WebRTC audio and video. `voice.ice` is a placeholder only.
- Video codecs other than JPEG frames.
- Multiple simultaneous screen shares per peer.
- Clipboard sync, notifications, file resume beyond `Range` on download.
- MCP. It gets a separate specification and endpoint.
- TLS. The Tailscale tunnel is the transport security for now.
- End-to-end encryption above WireGuard. The server sees file names and message text.

## 11. Defaults the user may change

These defaults are in force for version 1. Change one before the server is written if you prefer the alternative.

| # | Decision | Default in version 1 | Alternative |
| --- | --- | --- | --- |
| 1 | Pairing token | 26-character base32 token, shown as text and QR | 6-digit code with a 5-minute life |
| 2 | Voice transport | PCM16 relayed in `voice.frame` | WebRTC with ICE from the start |
| 3 | Screen encoding | JPEG frames | H.264 video |
| 4 | File transport | HTTP `PUT`/`GET` on port 6767 | Bytes inside the WebSocket |
| 5 | Names | App `Rigatools`, Android label `Rigatools Remote`, package `com.rigatools.remote` | Any other name |

Change log:

| Date | Version | Change |
| --- | --- | --- |
| 2026-12-14 | 1 | First version. Foundation turn. |
