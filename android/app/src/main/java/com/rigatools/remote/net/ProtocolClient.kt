package com.rigatools.remote.net

import android.os.Handler
import android.os.Looper
import android.util.Log
import com.rigatools.remote.BuildConfig
import com.rigatools.remote.protocol.ChatMessage
import com.rigatools.remote.protocol.FileOffer
import com.rigatools.remote.protocol.Notice
import com.rigatools.remote.protocol.Protocol
import com.rigatools.remote.protocol.RemoteFile
import com.rigatools.remote.protocol.Welcome
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import okhttp3.HttpUrl.Companion.toHttpUrlOrNull
import okhttp3.MediaType
import okhttp3.MediaType.Companion.toMediaTypeOrNull
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import okio.BufferedSink
import org.json.JSONException
import org.json.JSONObject
import java.io.File
import java.io.FileOutputStream
import java.io.IOException
import java.io.InputStream
import java.net.ConnectException
import java.net.NoRouteToHostException
import java.net.SocketTimeoutException
import java.net.UnknownHostException
import java.security.MessageDigest
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Executors
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.TimeUnit

/** Why a connection did not reach the ready state, or why it ended. */
sealed interface Failure {
    data object MissingHost : Failure

    /** A scanned code had a token but no address, and no address was typed. */
    data object ScannedWithoutAddress : Failure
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

enum class TransferStatus { Offered, Downloading, Uploading, Confirming, Saved, Failed }

/** A file the PC offered over the WebSocket, with its live transfer state. */
data class TransferState(
    val offer: FileOffer,
    val offerId: String,
    val status: TransferStatus = TransferStatus.Offered,
    val savedPath: String? = null,
    val failure: String? = null,
    val progress: Float = 0f,
)

/** A file this phone sends to the PC through `file.offer` then `PUT`. */
data class UploadState(
    val transferId: String,
    val name: String,
    val size: Long,
    val status: TransferStatus = TransferStatus.Offered,
    val progress: Float = 0f,
    val savedPath: String? = null,
    val failure: String? = null,
)

/** One row of `GET /files`, with the state of a download started from it. */
data class FileEntry(
    val file: RemoteFile,
    val status: TransferStatus = TransferStatus.Offered,
    val progress: Float = 0f,
    val savedPath: String? = null,
    val failure: String? = null,
)

data class SessionState(
    val phase: Phase = Phase.Idle,
    val welcome: Welcome? = null,
    val peers: List<com.rigatools.remote.protocol.Peer> = emptyList(),
    val messages: List<ChatMessage> = emptyList(),
    val transfers: List<TransferState> = emptyList(),
    val uploads: List<UploadState> = emptyList(),
    val files: List<FileEntry> = emptyList(),
    val filesLoading: Boolean = false,
    val filesError: String? = null,
    val failure: Failure? = null,
    val notice: Notice? = null,
) {
    enum class Phase { Idle, Handshaking, Ready, Closed }
}

/**
 * One WebSocket control channel to the PC, following `shared/protocol.md`:
 * hello, welcome, presence, chat, `file.offer`/`file.accept` and the HTTP
 * file endpoints on the same port.
 *
 * The saved token only ever travels in the `hello` payload and in the
 * `X-Rigatools-Token` header. It is never logged and never put in a message.
 */
class ProtocolClient(
    private val deviceName: String,
    private val downloadsDir: File,
) {

    private val http = OkHttpClient.Builder()
        .connectTimeout(CONNECT_TIMEOUT_SECONDS, TimeUnit.SECONDS)
        .readTimeout(TRANSFER_TIMEOUT_SECONDS, TimeUnit.SECONDS)
        .writeTimeout(TRANSFER_TIMEOUT_SECONDS, TimeUnit.SECONDS)
        .pingInterval(PING_INTERVAL_SECONDS, TimeUnit.SECONDS)
        .build()

    private val handler = Handler(Looper.getMainLooper())
    private val workers = Executors.newFixedThreadPool(WORKER_THREADS)
    private val _state = MutableStateFlow(SessionState())
    val state: StateFlow<SessionState> = _state.asStateFlow()

    private var socket: WebSocket? = null
    private var helloTimeout: Runnable? = null
    private var host: String = ""
    private var port: Int = Protocol.DEFAULT_PORT
    private var token: String = ""
    private var closedByClient = false
    private val pendingUploads = ConcurrentHashMap<String, PendingUpload>()

    /** Ids of messages whose not_implemented answer is not worth showing to the user. */
    private val quietReplies = ConcurrentHashMap.newKeySet<String>()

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
        Log.d(TAG, "connect ws://$host:$port")
        socket = http.newWebSocket(request, listener)
    }

    fun sendText(text: String): Boolean {
        if (_state.value.phase != SessionState.Phase.Ready) return false
        val id = Protocol.newId()
        val payload = JSONObject()
            .put("text", text)
            .put("to", JSONObject.NULL)
        if (!sendEnvelope("message.send", payload, id = id)) return false
        Log.d(TAG, "message.send written id=$id")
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

    /** Retries a failed download of a live offer. New offers download by themselves. */
    fun download(transferId: String) {
        val transfer = _state.value.transfers.firstOrNull { it.offer.transferId == transferId } ?: return
        if (transfer.status == TransferStatus.Downloading) return
        startOfferDownload(transfer)
    }

    /** Downloads a row from `GET /files`. Only server offers can be fetched. */
    fun downloadListed(transferId: String) {
        val entry = _state.value.files.firstOrNull { it.file.transferId == transferId } ?: return
        if (entry.file.direction != "download") return
        if (entry.status == TransferStatus.Downloading) return
        val maxBytes = maxFileBytes()
        if (entry.file.size > maxBytes) {
            setFile(transferId) { it.copy(status = TransferStatus.Failed, failure = REASON_TOO_LARGE) }
            return
        }
        setFile(transferId) { it.copy(status = TransferStatus.Downloading, progress = 0f, failure = null) }
        submit {
            try {
                val target = targetFile(downloadsDir, entry.file.name)
                downloadsDir.mkdirs()
                val url = serverUrl("${Protocol.FILES_PATH}/$transferId")
                    ?: throw IOException("Bad file url")
                downloadTo(url, target, entry.file.size, entry.file.sha256) { progress ->
                    setFile(transferId) { it.copy(progress = progress) }
                }
                setFile(transferId) {
                    it.copy(status = TransferStatus.Saved, savedPath = target.absolutePath, progress = 1f)
                }
            } catch (e: Exception) {
                setFile(transferId) {
                    it.copy(status = TransferStatus.Failed, failure = failureCode(e))
                }
            }
        }
    }

    /** Fetches the list of transfers this session may see. */
    fun refreshFiles() {
        if (_state.value.phase != SessionState.Phase.Ready) return
        if (_state.value.filesLoading) return
        _state.update { it.copy(filesLoading = true, filesError = null) }
        submit {
            try {
                val url = serverUrl(Protocol.FILES_PATH) ?: throw IOException("Bad files url")
                val request = Request.Builder()
                    .url(url)
                    .header(Protocol.TOKEN_HEADER, token)
                    .build()
                http.newCall(request).execute().use { response ->
                    if (!response.isSuccessful) throw HttpStatusException(response.code)
                    val parsed = Protocol.parseFileList(JSONObject(response.body.string()))
                    _state.update { session ->
                        session.copy(
                            filesLoading = false,
                            files = mergeFiles(session.files, parsed),
                            filesError = null,
                        )
                    }
                }
            } catch (e: Exception) {
                _state.update {
                    it.copy(filesLoading = false, filesError = failureCode(e))
                }
            }
        }
    }

    fun deleteFile(transferId: String) {
        if (_state.value.phase != SessionState.Phase.Ready) return
        val name = _state.value.files.firstOrNull { it.file.transferId == transferId }?.file?.name.orEmpty()
        submit {
            try {
                val url = serverUrl("${Protocol.FILES_PATH}/$transferId")
                    ?: throw IOException("Bad file url")
                val request = Request.Builder()
                    .url(url)
                    .header(Protocol.TOKEN_HEADER, token)
                    .delete()
                    .build()
                http.newCall(request).execute().use { response ->
                    if (!response.isSuccessful) throw HttpStatusException(response.code)
                }
                _state.update { session ->
                    session.copy(
                        files = session.files.filterNot { it.file.transferId == transferId },
                        notice = Notice("file_deleted", name),
                    )
                }
            } catch (e: Exception) {
                _state.update {
                    it.copy(notice = Notice("delete_failed", failureCode(e)))
                }
            }
        }
    }

    /**
     * Offers a file to the PC. The bytes move only after the server sends
     * `file.accept { uploadUrl }`, and then this app sends an HTTP `PUT`.
     */
    fun offerUpload(
        name: String,
        size: Long,
        mime: String,
        sha256: String?,
        open: () -> InputStream?,
    ) {
        if (_state.value.phase != SessionState.Phase.Ready) return
        val transferId = Protocol.newId()
        val safeName = name.take(120).ifEmpty { "file" }
        if (size < 0) {
            _state.update {
                it.copy(notice = Notice("upload_unreadable", ""))
            }
            return
        }
        if (size > maxFileBytes()) {
            _state.update {
                it.copy(
                    uploads = it.uploads + UploadState(
                        transferId = transferId,
                        name = safeName,
                        size = size,
                        status = TransferStatus.Failed,
                        failure = REASON_TOO_LARGE,
                    ),
                )
            }
            return
        }
        val payload = JSONObject()
            .put("transferId", transferId)
            .put("name", safeName)
            .put("size", size)
            .put("mime", mime)
        if (!sha256.isNullOrEmpty()) payload.put("sha256", sha256)
        pendingUploads[transferId] = PendingUpload(transferId, safeName, size, mime, sha256, open)
        _state.update {
            it.copy(uploads = it.uploads + UploadState(transferId, safeName, size))
        }
        if (!sendEnvelope("file.offer", payload)) {
            pendingUploads.remove(transferId)
            setUpload(transferId) { it.copy(status = TransferStatus.Failed, failure = "io_error") }
        }
    }

    fun clearNotice() {
        _state.update { it.copy(notice = null) }
    }

    fun disconnect() {
        Log.d(TAG, "disconnect() called")
        closedByClient = true
        cancelHelloTimeout()
        sendEnvelope("disconnect", JSONObject().put("reason", "client_close"))
        socket?.close(CLOSE_NORMAL, "client_close")
        socket = null
        pendingUploads.clear()
        _state.update { it.copy(phase = SessionState.Phase.Closed) }
    }

    fun close() {
        Log.d(TAG, "close() called")
        workers.shutdownNow()
        disconnect()
    }

    private val listener = object : WebSocketListener() {
        override fun onOpen(webSocket: WebSocket, response: Response) {
            Log.d(TAG, "websocket open")
            webSocket.send(Protocol.envelope("hello", Protocol.hello(token, deviceName, BuildConfig.VERSION_NAME)))
            startHelloTimeout()
        }

        override fun onMessage(webSocket: WebSocket, text: String) {
            onEnvelope(webSocket, text)
        }

        override fun onClosing(webSocket: WebSocket, code: Int, reason: String) {
            Log.d(TAG, "onClosing code=$code reason=$reason")
            webSocket.close(CLOSE_NORMAL, null)
            onSocketClosed(code)
        }

        override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
            Log.d(TAG, "onClosed code=$code reason=$reason")
            onSocketClosed(code)
        }

        override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
            Log.w(TAG, "onFailure closedByClient=$closedByClient ${t.javaClass.name}: ${t.message}", t)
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
                refreshFiles()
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
                Log.d(TAG, "message.received id=${incoming.messageId} from=${incoming.fromName}")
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

                Log.d(TAG, "ack received status=${payload.optString("status")} replyTo=${envelope.optString("replyTo")}")
                if (payload.optString("status") == "error") {
                    _state.update {
                        it.copy(notice = Notice("ack_error", payload.optString("detail")))
                    }
                }
            }

            "file.offer" -> {
                val offer = Protocol.parseFileOffer(payload) ?: return
                // Only a server offer has a downloadUrl. A client upload is started by this app.
                if (offer.downloadUrl == null) return
                if (_state.value.transfers.any { it.offer.transferId == offer.transferId }) return
                val transfer = TransferState(offer, id)
                _state.update { it.copy(transfers = it.transfers + transfer) }
                startOfferDownload(transfer)
            }

            "file.accept" -> {
                val transferId = payload.optString("transferId")
                val pending = pendingUploads.remove(transferId) ?: return
                val uploadUrl = payload.optString("uploadUrl").ifEmpty {
                    "${Protocol.FILES_PATH}/$transferId"
                }
                setUpload(transferId) { it.copy(status = TransferStatus.Uploading, progress = 0f) }
                submit { runUpload(pending, uploadUrl) }
            }

            "file.received" -> {
                val transferId = payload.optString("transferId")
                if (transferId.isEmpty()) return
                setUpload(transferId) {
                    it.copy(
                        status = TransferStatus.Saved,
                        savedPath = payload.optString("savedPath").ifEmpty { null },
                        progress = 1f,
                        failure = null,
                    )
                }
                refreshFiles()
            }

            "file.reject", "file.failed" -> {
                val transferId = payload.optString("transferId")
                val reason = payload.optString("reason")
                if (transferId.isNotEmpty()) markFailed(transferId, reason)
            }

            "error" -> {
                val code = payload.optString("code")
                val message = payload.optString("message")
                val replyTo = envelope.optString("replyTo")
                if (code == "not_implemented" && replyTo.isNotEmpty() && quietReplies.remove(replyTo)) {
                    return
                }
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

    private fun startOfferDownload(transfer: TransferState) {
        val offer = transfer.offer
        if (offer.size > maxFileBytes()) {
            setTransfer(offer.transferId) {
                it.copy(status = TransferStatus.Failed, failure = REASON_TOO_LARGE)
            }
            sendEnvelope(
                "file.reject",
                JSONObject().put("transferId", offer.transferId).put("reason", REASON_TOO_LARGE),
                replyTo = transfer.offerId,
            )
            return
        }
        val path = offer.downloadUrl
        if (path == null) {
            setTransfer(offer.transferId) {
                it.copy(status = TransferStatus.Failed, failure = "io_error")
            }
            return
        }
        setTransfer(offer.transferId) {
            it.copy(status = TransferStatus.Downloading, progress = 0f, failure = null)
        }
        // A PC-initiated download needs no accept from this side; the GET claims it.
        submit {
            try {
                val url = serverUrl(path) ?: throw IOException("Bad file url")
                val target = targetFile(downloadsDir, offer.name)
                downloadsDir.mkdirs()
                downloadTo(url, target, offer.size, offer.sha256) { progress ->
                    setTransfer(offer.transferId) { it.copy(progress = progress) }
                }
                setTransfer(offer.transferId) {
                    it.copy(status = TransferStatus.Saved, savedPath = target.absolutePath, progress = 1f)
                }
                sendQuiet("ack", JSONObject().put("status", "ok"), replyTo = transfer.offerId)
            } catch (e: Exception) {
                val code = failureCode(e)
                setTransfer(offer.transferId) {
                    it.copy(status = TransferStatus.Failed, failure = code)
                }
                sendEnvelope(
                    "file.failed",
                    JSONObject().put("transferId", offer.transferId).put("reason", wireReason(code)),
                )
            }
        }
    }

    private fun runUpload(pending: PendingUpload, uploadUrl: String) {
        try {
            val url = serverUrl(uploadUrl) ?: throw IOException("Bad upload url")
            val body = object : RequestBody() {
                override fun contentType(): MediaType? = pending.mime.toMediaTypeOrNull()

                override fun contentLength(): Long = pending.size

                override fun writeTo(sink: BufferedSink) {
                    val input = pending.open() ?: throw IOException("Cannot read the file")
                    input.use { stream ->
                        val buffer = ByteArray(BUFFER_BYTES)
                        var sent = 0L
                        var lastPercent = -1
                        while (true) {
                            val read = stream.read(buffer)
                            if (read < 0) break
                            sink.write(buffer, 0, read)
                            sent += read
                            val percent = if (pending.size > 0) ((sent * 100) / pending.size).toInt() else 0
                            if (percent != lastPercent) {
                                lastPercent = percent
                                val progress = if (pending.size > 0) {
                                    (sent.toFloat() / pending.size).coerceIn(0f, 1f)
                                } else {
                                    0f
                                }
                                setUpload(pending.transferId) { it.copy(progress = progress) }
                            }
                        }
                    }
                }
            }
            val request = Request.Builder()
                .url(url)
                .header(Protocol.TOKEN_HEADER, token)
                .put(body)
                .build()
            http.newCall(request).execute().use { response ->
                if (!response.isSuccessful) throw HttpStatusException(response.code)
            }
            // The server confirms with file.received and the saved path.
            setUpload(pending.transferId) {
                if (it.status == TransferStatus.Uploading) {
                    it.copy(status = TransferStatus.Confirming, progress = 1f)
                } else {
                    it
                }
            }
        } catch (e: Exception) {
            val code = failureCode(e)
            setUpload(pending.transferId) {
                it.copy(status = TransferStatus.Failed, failure = code)
            }
            sendEnvelope(
                "file.failed",
                JSONObject().put("transferId", pending.transferId).put("reason", wireReason(code)),
            )
        }
    }

    private fun downloadTo(
        url: String,
        target: File,
        expectedSize: Long,
        expectedHash: String?,
        onProgress: (Float) -> Unit,
    ) {
        var success = false
        try {
            val request = Request.Builder()
                .url(url)
                .header(Protocol.TOKEN_HEADER, token)
                .build()
            http.newCall(request).execute().use { response ->
                if (!response.isSuccessful) throw HttpStatusException(response.code)
                val digest = MessageDigest.getInstance("SHA-256")
                var received = 0L
                val total = if (expectedSize > 0) expectedSize else response.body.contentLength()
                FileOutputStream(target).use { output ->
                    response.body.byteStream().use { input ->
                        val buffer = ByteArray(BUFFER_BYTES)
                        while (true) {
                            val read = input.read(buffer)
                            if (read < 0) break
                            output.write(buffer, 0, read)
                            digest.update(buffer, 0, read)
                            received += read
                            onProgress(
                                if (total > 0) (received.toFloat() / total).coerceIn(0f, 1f) else 0f,
                            )
                        }
                    }
                }
                if (expectedSize >= 0 && received != expectedSize) throw SizeMismatchException()
                val hash = digest.digest().joinToString("") { byte -> "%02x".format(byte) }
                if (expectedHash != null && !expectedHash.equals(hash, ignoreCase = true)) {
                    throw HashMismatchException()
                }
                success = true
            }
        } finally {
            if (!success) target.delete()
        }
    }

    private fun markFailed(transferId: String, reason: String) {
        val code = reason.ifEmpty { "io_error" }
        _state.update { session ->
            session.copy(
                transfers = session.transfers.map {
                    if (it.offer.transferId == transferId) {
                        it.copy(status = TransferStatus.Failed, failure = code)
                    } else {
                        it
                    }
                },
                uploads = session.uploads.map {
                    if (it.transferId == transferId) {
                        it.copy(status = TransferStatus.Failed, failure = code)
                    } else {
                        it
                    }
                },
                files = session.files.map {
                    if (it.file.transferId == transferId) {
                        it.copy(status = TransferStatus.Failed, failure = code)
                    } else {
                        it
                    }
                },
            )
        }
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

    private fun setUpload(transferId: String, change: (UploadState) -> UploadState) {
        _state.update { session ->
            session.copy(
                uploads = session.uploads.map {
                    if (it.transferId == transferId) change(it) else it
                },
            )
        }
    }

    private fun setFile(transferId: String, change: (FileEntry) -> FileEntry) {
        _state.update { session ->
            session.copy(
                files = session.files.map {
                    if (it.file.transferId == transferId) change(it) else it
                },
            )
        }
    }

    private fun mergeFiles(existing: List<FileEntry>, fresh: List<RemoteFile>): List<FileEntry> {
        val known = existing.associateBy { it.file.transferId }
        return fresh.map { file ->
            val old = known[file.transferId]
            FileEntry(
                file = file,
                status = old?.status ?: TransferStatus.Offered,
                progress = old?.progress ?: 0f,
                savedPath = old?.savedPath,
                failure = old?.failure,
            )
        }
    }

    private fun maxFileBytes(): Long =
        _state.value.welcome?.limits?.maxFileBytes?.takeIf { it > 0 } ?: Long.MAX_VALUE

    private fun serverUrl(path: String): String? {
        if (path.startsWith("/")) return "http://$host:$port$path"
        val parsed = path.toHttpUrlOrNull() ?: return null
        if (parsed.host != host || parsed.port != port) return null
        return parsed.toString()
    }

    /** The download target: the same name replaces the old copy instead of adding " (2)". */
    private fun targetFile(directory: File, rawName: String): File {
        val safe = rawName.substringAfterLast('/').substringAfterLast('\\').trim().ifEmpty { "file" }
        return File(directory, safe)
    }

    private fun sendQuiet(type: String, payload: JSONObject, replyTo: String? = null): Boolean {
        if (quietReplies.size > QUIET_REPLY_LIMIT) quietReplies.clear()
        val id = Protocol.newId()
        quietReplies.add(id)
        val sent = sendEnvelope(type, payload, replyTo, id)
        if (!sent) quietReplies.remove(id)
        return sent
    }

    private fun submit(task: () -> Unit) {
        try {
            workers.execute(task)
        } catch (e: RejectedExecutionException) {
            // The session is closing; the transfer is dropped with it.
        }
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

    private fun failureCode(e: Throwable): String = when (e) {
        is HttpStatusException -> "http_${e.code}"
        is HashMismatchException -> "hash_mismatch"
        is SizeMismatchException -> "size_mismatch"
        is SocketTimeoutException -> "timeout"
        else -> "io_error"
    }

    /** `file.failed` accepts a fixed set of reasons, so map HTTP faults to them. */
    private fun wireReason(code: String): String = when (code) {
        "hash_mismatch", "size_mismatch", "timeout", "cancelled" -> code
        "http_401" -> "token_invalid"
        else -> "io_error"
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

    private data class PendingUpload(
        val transferId: String,
        val name: String,
        val size: Long,
        val mime: String,
        val sha256: String?,
        val open: () -> InputStream?,
    )

    private class HttpStatusException(val code: Int) : Exception()

    private class HashMismatchException : Exception()

    private class SizeMismatchException : Exception()

    private companion object {
        const val CONNECT_TIMEOUT_SECONDS = 10L
        const val TRANSFER_TIMEOUT_SECONDS = 60L
        const val PING_INTERVAL_SECONDS = 20L
        const val TAG = "RigatoolsSession"
        const val HELLO_TIMEOUT_MS = 10_000L
        const val BUFFER_BYTES = 64 * 1024
        const val WORKER_THREADS = 3
        const val REASON_TOO_LARGE = "too_large"
        const val QUIET_REPLY_LIMIT = 64
        const val CLOSE_NORMAL = 1000
        const val CLOSE_AUTH_FAILED = 4401
        const val CLOSE_BAD_HANDSHAKE = 4400
        const val CLOSE_BUSY = 4429
        const val CLOSE_IDLE = 4408
    }
}
