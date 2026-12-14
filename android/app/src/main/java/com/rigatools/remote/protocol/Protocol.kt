package com.rigatools.remote.protocol

import org.json.JSONArray
import org.json.JSONException
import org.json.JSONObject
import java.time.Instant
import java.time.ZoneOffset
import java.time.format.DateTimeFormatter
import java.util.UUID

/**
 * The parts of Rigatools protocol version 1 that this client speaks.
 * `shared/protocol.md` is the source of truth; field names here match it.
 */
object Protocol {
    const val VERSION = 1
    const val DEFAULT_PORT = 6767
    const val WS_PATH = "/ws"
    const val FILES_PATH = "/files"
    const val TOKEN_HEADER = "X-Rigatools-Token"
    const val DEVICE_KIND = "android"
    const val NIL_PEER_ID = "00000000-0000-0000-0000-000000000000"

    /** This app implements chat and file transfer in protocol v1. */
    val CAPABILITIES = listOf("message", "file")

    private val TIMESTAMP: DateTimeFormatter =
        DateTimeFormatter.ofPattern("yyyy-MM-dd'T'HH:mm:ss.SSS'Z'").withZone(ZoneOffset.UTC)
    private val TOKEN = Regex("^[a-z2-7]{26}$")

    fun timestamp(): String = TIMESTAMP.format(Instant.now())

    fun newId(): String = UUID.randomUUID().toString()

    fun isTokenShape(token: String): Boolean = TOKEN.matches(token)

    fun envelope(
        type: String,
        payload: JSONObject,
        replyTo: String? = null,
        id: String = newId(),
    ): String = JSONObject().apply {
        put("v", VERSION)
        put("type", type)
        put("id", id)
        put("ts", timestamp())
        if (replyTo != null) put("replyTo", replyTo)
        put("payload", payload)
    }.toString()

    fun parse(text: String): JSONObject? = try {
        JSONObject(text)
    } catch (e: JSONException) {
        null
    }

    fun hello(token: String, deviceName: String, appVersion: String): JSONObject = JSONObject()
        .put("token", token)
        .put(
            "device",
            JSONObject()
                .put("kind", DEVICE_KIND)
                .put("name", deviceName.take(64))
                .put("appVersion", appVersion.take(32))
                .put("capabilities", JSONArray(CAPABILITIES)),
        )

    fun parseWelcome(payload: JSONObject): Welcome? {
        val server = payload.optJSONObject("server") ?: return null
        val session = payload.optJSONObject("session") ?: return null
        val limits = payload.optJSONObject("limits") ?: return null
        val serverName = server.optString("name").ifEmpty { return null }
        val serverVersion = server.optString("version").ifEmpty { return null }
        val protocol = server.optInt("protocol", -1)
        if (protocol != VERSION) return null
        val sessionId = session.optString("sessionId").ifEmpty { return null }
        val peerId = session.optString("peerId").ifEmpty { return null }
        return Welcome(
            server = ServerInfo(
                name = serverName,
                version = serverVersion,
                protocol = protocol,
                port = server.optInt("port", DEFAULT_PORT),
                capabilities = server.optJSONArray("capabilities").stringList(),
            ),
            session = SessionInfo(sessionId, peerId),
            peers = payload.optJSONArray("peers").peers(),
            limits = Limits(
                maxFileBytes = limits.optLong("maxFileBytes", 0L),
                maxControlBytes = limits.optLong("maxControlBytes", 0L),
                maxFrameBytes = limits.optLong("maxFrameBytes", 0L),
                voiceFrameMs = limits.optInt("voiceFrameMs", 20),
                screenMaxFps = limits.optInt("screenMaxFps", 8),
            ),
        )
    }

    fun parsePeers(array: JSONArray?): List<Peer> = array.peers()

    fun parseIncomingMessage(payload: JSONObject): IncomingMessage? {
        val messageId = payload.optString("messageId").ifEmpty { return null }
        val text = payload.optString("text").ifEmpty { return null }
        return IncomingMessage(
            messageId = messageId,
            fromPeerId = payload.optString("fromPeerId", NIL_PEER_ID),
            fromName = payload.optString("fromName", "Rigatools"),
            text = text,
            sentAt = payload.optString("sentAt"),
        )
    }

    fun parseFileOffer(payload: JSONObject): FileOffer? {
        val transferId = payload.optString("transferId").ifEmpty { return null }
        val name = payload.optString("name").ifEmpty { return null }
        val downloadUrl = if (payload.isNull("downloadUrl")) null else payload.optString("downloadUrl").ifEmpty { null }
        val sha256 = if (payload.isNull("sha256")) null else payload.optString("sha256").ifEmpty { null }
        return FileOffer(
            transferId = transferId,
            name = name,
            size = payload.optLong("size", 0L),
            mime = payload.optString("mime", "application/octet-stream"),
            sha256 = sha256,
            downloadUrl = downloadUrl,
        )
    }

    /** Parses the `GET /files` body: `{ "files": [ ... ] }`. */
    fun parseFileList(json: JSONObject): List<RemoteFile> {
        val array = json.optJSONArray("files") ?: return emptyList()
        return (0 until array.length()).mapNotNull { index -> parseRemoteFile(array.optJSONObject(index)) }
    }

    private fun parseRemoteFile(json: JSONObject?): RemoteFile? {
        if (json == null) return null
        val transferId = json.optString("transferId").ifEmpty { return null }
        val name = json.optString("name").ifEmpty { return null }
        val sha256 = if (json.isNull("sha256")) null else json.optString("sha256").ifEmpty { null }
        return RemoteFile(
            transferId = transferId,
            name = name,
            size = json.optLong("size", 0L),
            sha256 = sha256,
            createdAt = json.optString("createdAt"),
            direction = json.optString("direction", "download"),
        )
    }

    private fun JSONArray?.stringList(): List<String> {
        if (this == null) return emptyList()
        return (0 until length()).mapNotNull { index -> optString(index).takeIf { it.isNotEmpty() } }
    }

    private fun JSONArray?.peers(): List<Peer> {
        if (this == null) return emptyList()
        return (0 until length()).mapNotNull { index -> parsePeer(optJSONObject(index)) }
    }

    private fun parsePeer(json: JSONObject?): Peer? {
        if (json == null) return null
        val peerId = json.optString("peerId").ifEmpty { return null }
        val device = json.optJSONObject("device") ?: return null
        val name = device.optString("name").ifEmpty { return null }
        return Peer(
            peerId = peerId,
            device = DeviceInfo(
                kind = device.optString("kind", DEVICE_KIND),
                name = name,
                appVersion = device.optString("appVersion"),
                capabilities = device.optJSONArray("capabilities").stringList(),
            ),
            connectedAt = json.optString("connectedAt"),
            remoteAddress = json.optString("remoteAddress"),
        )
    }
}
