package com.rigatools.remote.net

import android.os.Handler
import android.os.Looper
import com.rigatools.remote.BuildConfig
import com.rigatools.remote.protocol.ChatMessage
import com.rigatools.remote.protocol.FileOffer
import com.rigatools.remote.protocol.Notice
import com.rigatools.remote.protocol.Protocol
import com.rigatools.remote.protocol.Welcome
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import org.json.JSONException
import org.json.JSONObject
import java.io.File
import java.io.FileOutputStream
import java.net.ConnectException
import java.net.NoRouteToHostException
import java.net.SocketTimeoutException
import java.net.UnknownHostException
import java.security.MessageDigest
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit

/** Why a connection did not reach the ready state, or why it ended. */
sealed interface Failure {
    data object MissingHost : Failure
    data object BadPort : Failure
    data object MissingToken : Failure
    data object BadTokenShape : Failure
    data object WrongToken : Failure
    data object Refused : Failure
    data object Timeout : Failure
    data object HostNotFound : Failure
    data object BadAddress : Failure
    data object VersionMismatch : Failure
    data object Busy : Failure
    data object IdleTimeout : Failure
    data object Lost : Failure
    data class Server(val detail: String) : Failure
}

enum class TransferStatus { Offered, Downloading, Saved, Failed }

data class TransferState(
    val offer: FileOffer,
    val offerId: String,
    val status: TransferStatus = TransferStatus.Offered,
    val savedPath: String? = null,
    val failure: String? = null,
    val progress: Float = 0f,
)

data class SessionState(
    val phase: Phase = Phase.Idle,
    val welcome: Welcome? = null,
    val peers: List<com.rigatools.remote.protocol.Peer> = emptyList(),
    val messages: List<ChatMessage> = emptyList(),
    val transfers: List<TransferState> = emptyList(),
    val failure: Failure? = null,
    val notice: Notice? = null,
) {
    enum class Phase { Idle, Handshaking, Ready, Closed }
}

/**
 * One WebSocket control channel to the PC, following `shared/protocol.md`:
 * hello, welcome, presence, chat, file offers, and HTTP download of offered files.
 */
class ProtocolClient(
    private val deviceName: String,
    private val downloadsDir: File,
) {

    private val http = OkHttpClient.Builder()
        .connectTimeout(CONNECT_TIMEOUT_SECONDS, TimeUnit.SECONDS)
        .pingInterval(PING_INTERVAL_SECONDS, TimeUnit.SECONDS)
        .build()

    private val handler = Handler(Looper.getMainLooper())
    private val downloads = Executors.newFixedThreadPool(2)
    private val _state = MutableStateFlow(SessionState())
    val state: StateFlow<SessionState> = _state.asStateFlow()

    private var socket: WebSocket? = null
    private var helloTimeout: Runnable? = null
    private var host: String = ""
    private var port: Int = Protocol.DEFAULT_PORT
    private var token: String = ""
    private var closedByClient = false

    fun connect(host: String, port: Int, token: String) {
        this.host = host
        this.port = port
        this.token = token
        closedByClient = false
        _state.value = SessionState(phase = SessionState.Phase.Handshaking)
        val request = try {
            Request.Builder().url("http://$host:$port${Protocol.WS_PATH}").build()
        } catch (e: IllegalArgumentException) {
            fail(Failure.BadAddress)
            return
        }
        socket = http.newWebSocket(request, listener)
    }

    fun sendText(text: String): Boolean {
        if (_state.value.phase != SessionState.Phase.Ready) return false
        val id = Protocol.newId()
        val payload = JSONObject()
            .put("text", text)
            .put("to", JSONObject.NULL)
        if (!sendEnvelope("message.send", payload, id = id)) return false
        _state.update { session ->
            session.copy(
                messages = session.messages + ChatMessage(
                    id = id,
                    fromName = deviceName,
                    text = text,
                    sentAt = Protocol.timestamp(),
                    mine = true,
                    fromServer = false,
                ),
            )
        }
        return true
    }

    fun download(transferId: String) {
        val transfer = _state.value.transfers.firstOrNull { it.offer.transferId == transferId } ?: return
        if (transfer.status == TransferStatus.Downloading) return
        val maxBytes = _state.value.welcome?.limits?.maxFileBytes ?: Long.MAX_VALUE
        if (transfer.offer.size > maxBytes) {
            setTransfer(transferId) { it.copy(status = TransferStatus.Failed, failure = "too_large") }
            sendEnvelope(
                "file.reject",
                JSONObject().put("transferId", transferId).put("reason", "too_large"),
                replyTo = transfer.offerId,
            )
            return
        }
        setTransfer(transferId) {
            it.copy(status = TransferStatus.Downloading, failure = null, progress = 0f)
        }
        sendEnvelope(
            "file.accept",
            JSONObject().put("transferId", transferId),
            replyTo = transfer.offerId,
        )
        downloads.execute { runDownload(transfer) }
    }

    fun clearNotice() {
        _state.update { it.copy(notice = null) }
    }

    fun disconnect() {
        closedByClient = true
        cancelHelloTimeout()
        sendEnvelope("disconnect", JSONObject().put("reason", "client_close"))
        socket?.close(CLOSE_NORMAL, "client_close")
        socket = null
        _state.update { it.copy(phase = SessionState.Phase.Closed) }
    }

    fun close() {
        downloads.shutdownNow()
        disconnect()
    }

    private val listener = object : WebSocketListener() {
        override fun onOpen(webSocket: WebSocket, response: Response) {
            webSocket.send(Protocol.envelope("hello", Protocol.hello(token, deviceName, BuildConfig.VERSION_NAME)))
            startHelloTimeout()
        }

        override fun onMessage(webSocket: WebSocket, text: String) {
            onEnvelope(webSocket, text)
        }

        override fun onClosing(webSocket: WebSocket, code: Int, reason: String) {
            webSocket.close(CLOSE_NORMAL, null)
            onSocketClosed(code)
        }

        override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
            onSocketClosed(code)
        }

        override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
            cancelHelloTimeout()
            if (closedByClient) {
                _state.update { it.copy(phase = SessionState.Phase.Closed) }
                return
            }
            fail(mapFailure(t))
        }
    }

    private fun onEnvelope(webSocket: WebSocket, text: String) {
        val envelope = Protocol.parse(text) ?: return
        if (envelope.optInt("v", 0) != Protocol.VERSION) {
            fail(Failure.VersionMismatch)
            webSocket.cancel()
            return
        }
        val type = envelope.optString("type")
        val payload = envelope.optJSONObject("payload") ?: JSONObject()
        val id = envelope.optString("id")

        when (type) {
            "welcome" -> {
                val welcome = Protocol.parseWelcome(payload)
                if (welcome == null) {
                    fail(Failure.VersionMismatch)
                    webSocket.close(CLOSE_NORMAL, null)
                    return
                }
                cancelHelloTimeout()
                _state.update {
                    it.copy(
                        phase = SessionState.Phase.Ready,
                        welcome = welcome,
                        peers = welcome.peers,
                        failure = null,
                    )
                }
            }

            "reject" -> {
                val code = payload.optString("code")
                val message = payload.optString("message")
                val failure = when (code) {
                    "auth_failed" -> Failure.WrongToken
                    "version_unsupported" -> Failure.VersionMismatch
                    "busy" -> Failure.Busy
                    else -> Failure.Server(message.ifEmpty { code })
                }
                _state.update { it.copy(failure = failure) }
                webSocket.close(CLOSE_NORMAL, null)
            }

            "presence" -> {
                val peers = Protocol.parsePeers(payload.optJSONArray("peers"))
                _state.update { it.copy(peers = peers) }
            }

            "message.received" -> {
                val incoming = Protocol.parseIncomingMessage(payload) ?: return
                _state.update { session ->
                    if (session.messages.any { it.id == incoming.messageId }) {
                        session
                    } else {
                        session.copy(
                            messages = session.messages + ChatMessage(
                                id = incoming.messageId,
                                fromName = incoming.fromName,
                                text = incoming.text,
                                sentAt = incoming.sentAt,
                                mine = incoming.fromPeerId == session.welcome?.session?.peerId,
                                fromServer = incoming.fromPeerId == Protocol.NIL_PEER_ID,
                            ),
                        )
                    }
                }
                if (id.isNotEmpty()) {
                    sendEnvelope("ack", JSONObject().put("status", "ok"), replyTo = id)
                }
            }

            "ack" -> {
                if (payload.optString("status") == "error") {
                    _state.update {
                        it.copy(notice = Notice("ack_error", payload.optString("detail")))
                    }
                }
            }

            "file.offer" -> {
                val offer = Protocol.parseFileOffer(payload) ?: return
                // Only downloads from the PC are handled; this app does not upload yet.
                if (offer.downloadUrl == null) return
                _state.update { session ->
                    if (session.transfers.any { it.offer.transferId == offer.transferId }) {
                        session
                    } else {
                        session.copy(transfers = session.transfers + TransferState(offer, id))
                    }
                }
            }

            "file.reject", "file.failed" -> {
                val transferId = payload.optString("transferId")
                if (transferId.isNotEmpty()) {
                    setTransfer(transferId) {
                        it.copy(
                            status = TransferStatus.Failed,
                            failure = payload.optString("reason"),
                        )
                    }
                }
            }

            "error" -> {
                val code = payload.optString("code")
                val message = payload.optString("message")
                _state.update { it.copy(notice = Notice(code, message)) }
                if (payload.optBoolean("fatal", false)) {
                    fail(Failure.Server(message.ifEmpty { code }))
                    webSocket.close(CLOSE_NORMAL, null)
                }
            }

            "disconnect" -> {
                val reason = payload.optString("reason")
                _state.update {
                    it.copy(notice = Notice("disconnect", reason))
                }
                fail(Failure.Lost)
                webSocket.close(CLOSE_NORMAL, null)
            }

            "ping" -> {
                val nonce = payload.optString("nonce")
                if (nonce.isNotEmpty()) {
                    sendEnvelope("pong", JSONObject().put("nonce", nonce), replyTo = id)
                }
            }

            "pong", "voice.ice" -> Unit

            else -> Unit
        }
    }

    private fun onSocketClosed(code: Int) {
        cancelHelloTimeout()
        val current = _state.value
        if (current.phase == SessionState.Phase.Closed) return
        val mapped = when (code) {
            CLOSE_AUTH_FAILED -> Failure.WrongToken
            CLOSE_BAD_HANDSHAKE -> Failure.VersionMismatch
            CLOSE_BUSY -> Failure.Busy
            CLOSE_IDLE -> Failure.IdleTimeout
            else -> Failure.Lost
        }
        _state.update {
            it.copy(
                phase = SessionState.Phase.Closed,
                failure = it.failure ?: mapped,
            )
        }
    }

    private fun runDownload(transfer: TransferState) {
        val offer = transfer.offer
        val path = offer.downloadUrl ?: run {
            failTransfer(transfer, "io_error")
            return
        }
        val url = if (path.startsWith("http://") || path.startsWith("https://")) {
            path
        } else {
            "http://$host:$port$path"
        }
        val target = uniqueFile(downloadsDir, offer.name)
        var written = false
        try {
            downloadsDir.mkdirs()
            val request = Request.Builder()
                .url(url)
                .header(Protocol.TOKEN_HEADER, token)
                .build()
            http.newCall(request).execute().use { response ->
                if (!response.isSuccessful) {
                    failTransfer(transfer, "io_error")
                    return
                }
                val digest = MessageDigest.getInstance("SHA-256")
                var received = 0L
                val total = if (offer.size > 0) offer.size else response.body.contentLength()
                FileOutputStream(target).use { output ->
                    response.body.byteStream().use { input ->
                        val buffer = ByteArray(BUFFER_BYTES)
                        while (true) {
                            val read = input.read(buffer)
                            if (read < 0) break
                            output.write(buffer, 0, read)
                            digest.update(buffer, 0, read)
                            received += read
                            val progress = if (total > 0) {
                                (received.toFloat() / total).coerceIn(0f, 1f)
                            } else {
                                0f
                            }
                            setTransfer(offer.transferId) { it.copy(progress = progress) }
                        }
                    }
                }
                written = true
                val hash = digest.digest().joinToString("") { byte -> "%02x".format(byte) }
                if (offer.sha256 != null && !offer.sha256.equals(hash, ignoreCase = true)) {
                    target.delete()
                    failTransfer(transfer, "hash_mismatch")
                    return
                }
                setTransfer(offer.transferId) {
                    it.copy(
                        status = TransferStatus.Saved,
                        savedPath = target.absolutePath,
                        progress = 1f,
                    )
                }
                sendEnvelope("ack", JSONObject().put("status", "ok"), replyTo = transfer.offerId)
            }
        } catch (e: Exception) {
            if (written) target.delete()
            failTransfer(transfer, "io_error")
        }
    }

    private fun failTransfer(transfer: TransferState, reason: String) {
        setTransfer(transfer.offer.transferId) {
            it.copy(status = TransferStatus.Failed, failure = reason)
        }
        sendEnvelope(
            "file.failed",
            JSONObject().put("transferId", transfer.offer.transferId).put("reason", reason),
        )
    }

    private fun setTransfer(transferId: String, change: (TransferState) -> TransferState) {
        _state.update { session ->
            session.copy(
                transfers = session.transfers.map {
                    if (it.offer.transferId == transferId) change(it) else it
                },
            )
        }
    }

    private fun uniqueFile(directory: File, rawName: String): File {
        val safe = rawName.substringAfterLast('/').substringAfterLast('\\').trim().ifEmpty { "file" }
        var candidate = File(directory, safe)
        if (!candidate.exists()) return candidate
        val dot = safe.lastIndexOf('.')
        val base = if (dot > 0) safe.substring(0, dot) else safe
        val extension = if (dot > 0) safe.substring(dot) else ""
        var index = 2
        while (candidate.exists()) {
            candidate = File(directory, "$base ($index)$extension")
            index++
        }
        return candidate
    }

    private fun sendEnvelope(type: String, payload: JSONObject, replyTo: String? = null, id: String = Protocol.newId()): Boolean {
        val socket = socket ?: return false
        return try {
            socket.send(Protocol.envelope(type, payload, replyTo, id))
        } catch (e: JSONException) {
            false
        }
    }

    private fun fail(failure: Failure) {
        cancelHelloTimeout()
        _state.update {
            it.copy(
                phase = SessionState.Phase.Closed,
                failure = it.failure ?: failure,
            )
        }
    }

    private fun mapFailure(t: Throwable): Failure = when (t) {
        is SocketTimeoutException -> Failure.Timeout
        is UnknownHostException -> Failure.HostNotFound
        is ConnectException, is NoRouteToHostException -> Failure.Refused
        else -> if (t.message?.contains("refused", ignoreCase = true) == true) {
            Failure.Refused
        } else {
            Failure.Lost
        }
    }

    private fun startHelloTimeout() {
        val runnable = Runnable {
            if (_state.value.phase == SessionState.Phase.Handshaking) {
                fail(Failure.Timeout)
                socket?.cancel()
            }
        }
        helloTimeout = runnable
        handler.postDelayed(runnable, HELLO_TIMEOUT_MS)
    }

    private fun cancelHelloTimeout() {
        helloTimeout?.let { handler.removeCallbacks(it) }
        helloTimeout = null
    }

    private companion object {
        const val CONNECT_TIMEOUT_SECONDS = 10L
        const val PING_INTERVAL_SECONDS = 20L
        const val HELLO_TIMEOUT_MS = 10_000L
        const val BUFFER_BYTES = 64 * 1024
        const val CLOSE_NORMAL = 1000
        const val CLOSE_AUTH_FAILED = 4401
        const val CLOSE_BAD_HANDSHAKE = 4400
        const val CLOSE_BUSY = 4429
        const val CLOSE_IDLE = 4408
    }
}
