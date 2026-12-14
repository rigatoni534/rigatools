package com.rigatools.remote.protocol

/** `device` object from protocol section 3.4. */
data class DeviceInfo(
    val kind: String,
    val name: String,
    val appVersion: String,
    val capabilities: List<String>,
)

/** `peer` object from protocol section 3.4. */
data class Peer(
    val peerId: String,
    val device: DeviceInfo,
    val connectedAt: String,
    val remoteAddress: String,
)

data class ServerInfo(
    val name: String,
    val version: String,
    val protocol: Int,
    val port: Int,
    val capabilities: List<String>,
)

data class SessionInfo(
    val sessionId: String,
    val peerId: String,
)

data class Limits(
    val maxFileBytes: Long,
    val maxControlBytes: Long,
    val maxFrameBytes: Long,
    val voiceFrameMs: Int,
    val screenMaxFps: Int,
)

data class Welcome(
    val server: ServerInfo,
    val session: SessionInfo,
    val peers: List<Peer>,
    val limits: Limits,
)

/** One line of the chat view. `id` equals the protocol `messageId`. */
data class ChatMessage(
    val id: String,
    val fromName: String,
    val text: String,
    val sentAt: String,
    val mine: Boolean,
    val fromServer: Boolean,
)

/** A file the PC offers, from `file.offer` with a `downloadUrl`. */
data class FileOffer(
    val transferId: String,
    val name: String,
    val size: Long,
    val mime: String,
    val sha256: String?,
    val downloadUrl: String?,
)

/** Payload of `message.received`. */
data class IncomingMessage(
    val messageId: String,
    val fromPeerId: String,
    val fromName: String,
    val text: String,
    val sentAt: String,
)

/** `error` payload shown to the user without closing the session. */
data class Notice(
    val code: String,
    val message: String,
)

/**
 * One row from `GET /files`. `direction` is `upload` when a client sent the file to
 * the PC, and `download` when the PC offers it for download.
 */
data class RemoteFile(
    val transferId: String,
    val name: String,
    val size: Long,
    val sha256: String?,
    val createdAt: String,
    val direction: String,
)
