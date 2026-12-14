package com.rigatools.remote

import android.app.Application
import android.content.Context
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.provider.OpenableColumns
import androidx.lifecycle.AndroidViewModel
import com.rigatools.remote.data.SecureTokenStore
import com.rigatools.remote.data.SettingsStore
import com.rigatools.remote.data.ThemeMode
import com.rigatools.remote.net.Failure
import com.rigatools.remote.net.FileEntry
import com.rigatools.remote.net.SessionState
import com.rigatools.remote.net.TransferState
import com.rigatools.remote.net.UploadState
import com.rigatools.remote.protocol.ChatMessage
import com.rigatools.remote.protocol.Notice
import com.rigatools.remote.protocol.Peer
import com.rigatools.remote.protocol.Protocol
import com.rigatools.remote.protocol.Welcome
import com.rigatools.remote.session.SessionRepository
import com.rigatools.remote.ui.scan.RigatoolsCode
import com.rigatools.remote.update.UpdateManager
import com.rigatools.remote.update.UpdateUiState
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.security.MessageDigest

enum class Screen { Connect, Session }

data class AppUiState(
    val screen: Screen = Screen.Connect,
    val host: String = "",
    val port: String = Protocol.DEFAULT_PORT.toString(),
    val token: String = "",
    val hasSavedToken: Boolean = false,
    val connecting: Boolean = false,
    val failure: Failure? = null,
    val themeMode: ThemeMode = ThemeMode.Auto,
    val welcome: Welcome? = null,
    val peers: List<Peer> = emptyList(),
    val messages: List<ChatMessage> = emptyList(),
    val transfers: List<TransferState> = emptyList(),
    val uploads: List<UploadState> = emptyList(),
    val files: List<FileEntry> = emptyList(),
    val filesLoading: Boolean = false,
    val filesError: String? = null,
    val notice: Notice? = null,
)

/**
 * Presentation state only. The session itself lives in [SessionRepository], which is
 * owned by the Application, so this ViewModel can be cleared and rebuilt without
 * closing the socket.
 */
class AppViewModel(application: Application) : AndroidViewModel(application) {

    private val settings = SettingsStore(application)
    private val sessionRepository: SessionRepository =
        (application as RigatoolsApplication).sessionRepository
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
    private val _ui = MutableStateFlow(AppUiState())
    val ui: StateFlow<AppUiState> = _ui.asStateFlow()

    // Update state is separate from the session on purpose.
    private val updates = UpdateManager(application)
    val updateState: StateFlow<UpdateUiState> = updates.state

    private var pendingToken: String? = null
    private var savedToken: String? = null

    init {
        val token = SecureTokenStore.load(application)
        savedToken = token
        _ui.value = AppUiState(
            host = settings.host,
            port = settings.port,
            // The saved token stays out of the UI; the field starts empty.
            token = "",
            hasSavedToken = token != null,
            themeMode = settings.themeMode,
        )
        // The activity may have been rebuilt while the socket stayed live.
        applySession(sessionRepository.session.value)
        scope.launch {
            sessionRepository.session.collect { session -> applySession(session) }
        }
        scope.launch {
            delay(AUTO_CHECK_DELAY_MS)
            updates.check(installedVersion(), manual = false)
        }
    }

    fun onHostChange(value: String) {
        _ui.update { it.copy(host = value, failure = null) }
    }

    fun onPortChange(value: String) {
        val digits = value.filter { it.isDigit() }.take(5)
        _ui.update { it.copy(port = digits, failure = null) }
    }

    fun onTokenChange(value: String) {
        _ui.update { it.copy(token = value, failure = null) }
    }

    /**
     * A scanned code fills the fields the manual path uses, then connects the same way.
     * A code with only a token keeps the address the user already typed.
     */
    fun applyScan(code: RigatoolsCode) {
        val state = _ui.value
        if (state.screen == Screen.Session) return
        val host = code.host ?: state.host
        _ui.update {
            it.copy(
                host = host,
                port = code.port?.toString() ?: it.port,
                token = code.token,
                failure = null,
            )
        }
        if (host.isBlank()) {
            // Older codes hold only the token. Keep it, and say what is missing.
            _ui.update { it.copy(failure = Failure.ScannedWithoutAddress) }
            return
        }
        connect()
    }

    fun connect() {
        if (_ui.value.screen == Screen.Session) return
        val state = _ui.value
        val host = normaliseHost(state.host)
        val port = state.port.trim().toIntOrNull()
        val typedToken = state.token.trim()
        val token = typedToken.ifEmpty { savedToken.orEmpty() }
        val problem = when {
            host.isEmpty() -> Failure.MissingHost
            port == null || port !in 1..65535 -> Failure.BadPort
            token.isEmpty() -> Failure.MissingToken
            !Protocol.isTokenShape(token) -> Failure.BadTokenShape
            else -> null
        }
        if (problem != null) {
            _ui.update { it.copy(failure = problem) }
            return
        }
        checkNotNull(port)

        settings.host = host
        settings.port = port.toString()
        pendingToken = token
        _ui.update { it.copy(host = host, failure = null, connecting = true) }
        sessionRepository.connect(host, port, token)
    }

    fun disconnect() {
        sessionRepository.disconnect()
        _ui.update {
            it.copy(
                screen = Screen.Connect,
                connecting = false,
                welcome = null,
                peers = emptyList(),
                messages = emptyList(),
                transfers = emptyList(),
                uploads = emptyList(),
                files = emptyList(),
                filesLoading = false,
                filesError = null,
                failure = null,
            )
        }
    }

    fun sendMessage(text: String) {
        val body = text.trim()
        if (body.isEmpty()) return
        sessionRepository.sendText(body.take(MAX_MESSAGE_LENGTH))
    }

    fun download(transferId: String) {
        sessionRepository.downloadOffer(transferId)
    }

    fun refreshFiles() {
        sessionRepository.refreshFiles()
    }

    fun downloadFile(transferId: String) {
        sessionRepository.downloadListed(transferId)
    }

    fun deleteFile(transferId: String) {
        sessionRepository.deleteFile(transferId)
    }

    /** Hashes the picked file once, then offers it; the bytes move after the PC accepts. */
    fun uploadFile(uri: Uri) {
        val resolver = getApplication<Application>().contentResolver
        scope.launch {
            val meta = withContext(Dispatchers.IO) {
                var name = "file"
                var size = -1L
                try {
                    resolver.query(
                        uri,
                        arrayOf(OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE),
                        null,
                        null,
                        null,
                    )?.use { cursor ->
                        if (cursor.moveToFirst()) {
                            val nameIndex = cursor.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                            if (nameIndex >= 0) {
                                cursor.getString(nameIndex)?.takeIf { it.isNotBlank() }?.let { name = it }
                            }
                            val sizeIndex = cursor.getColumnIndex(OpenableColumns.SIZE)
                            if (sizeIndex >= 0 && !cursor.isNull(sizeIndex)) {
                                size = cursor.getLong(sizeIndex)
                            }
                        }
                    }
                } catch (e: Exception) {
                    // The hash pass can still supply the size.
                }
                var sha = ""
                try {
                    val digest = MessageDigest.getInstance("SHA-256")
                    resolver.openInputStream(uri)?.use { input ->
                        val buffer = ByteArray(UPLOAD_BUFFER_BYTES)
                        var total = 0L
                        while (true) {
                            val read = input.read(buffer)
                            if (read < 0) break
                            digest.update(buffer, 0, read)
                            total += read
                        }
                        if (size < 0) size = total
                    }
                    sha = digest.digest().joinToString("") { byte -> "%02x".format(byte) }
                } catch (e: Exception) {
                    sha = ""
                }
                UploadMeta(name, size, sha)
            }
            if (meta.size < 0 || meta.sha.isEmpty()) {
                _ui.update { it.copy(notice = Notice("upload_unreadable", "")) }
                return@launch
            }
            val mime = resolver.getType(uri) ?: "application/octet-stream"
            sessionRepository.offerUpload(meta.name, meta.size, mime, meta.sha) {
                try {
                    resolver.openInputStream(uri)
                } catch (e: Exception) {
                    null
                }
            }
        }
    }

    fun setTheme(mode: ThemeMode) {
        settings.themeMode = mode
        _ui.update { it.copy(themeMode = mode) }
    }

    fun forgetToken() {
        SecureTokenStore.clear(getApplication())
        savedToken = null
        _ui.update {
            it.copy(
                token = "",
                hasSavedToken = false,
                notice = Notice("token_cleared", ""),
            )
        }
    }

    fun clearNotice() {
        sessionRepository.clearNotice()
        _ui.update { it.copy(notice = null) }
    }

    fun checkForUpdates() {
        updates.check(installedVersion(), manual = true)
    }

    fun downloadUpdate() {
        updates.download()
    }

    fun installUpdate(context: Context) {
        updates.install(context)
    }

    fun openInstallSettings(context: Context) {
        updates.openInstallSettings(context)
    }

    fun showUpdatePrompt() {
        updates.showPrompt()
    }

    fun dismissUpdate() {
        updates.dismiss()
    }

    override fun onCleared() {
        // Do not touch the session here: it belongs to the Application.
        updates.close()
        scope.cancel()
    }

    private fun applySession(session: SessionState) {
        val phase = session.phase
        if (phase == SessionState.Phase.Ready) {
            val typed = pendingToken
            if (typed != null && typed != savedToken) {
                SecureTokenStore.save(getApplication(), typed)
                savedToken = typed
            }
        }
        _ui.update { ui ->
            ui.copy(
                screen = when {
                    phase == SessionState.Phase.Ready -> Screen.Session
                    phase == SessionState.Phase.Handshaking -> ui.screen
                    else -> Screen.Connect
                },
                connecting = phase == SessionState.Phase.Handshaking,
                token = if (phase == SessionState.Phase.Ready) "" else ui.token,
                hasSavedToken = savedToken != null,
                failure = when {
                    session.failure != null -> session.failure
                    phase == SessionState.Phase.Ready -> null
                    else -> ui.failure
                },
                welcome = if (phase == SessionState.Phase.Ready) session.welcome else ui.welcome,
                peers = session.peers,
                messages = session.messages,
                transfers = session.transfers,
                uploads = session.uploads,
                files = session.files,
                filesLoading = session.filesLoading,
                filesError = session.filesError,
                notice = session.notice ?: ui.notice,
            )
        }
    }

    private fun installedVersion(): String = try {
        getApplication<Application>().packageManager
            .getPackageInfo(getApplication<Application>().packageName, 0)
            .versionName
            .orEmpty()
    } catch (e: PackageManager.NameNotFoundException) {
        ""
    }

    private fun normaliseHost(raw: String): String {
        var value = raw.trim()
        if (value.contains("://")) value = value.substringAfter("://")
        value = value.substringBefore('/')
        value = value.substringBefore(':')
        return value.trim()
    }

    private data class UploadMeta(val name: String, val size: Long, val sha: String)

    private companion object {
        const val MAX_MESSAGE_LENGTH = 8000
        const val AUTO_CHECK_DELAY_MS = 3_000L
        const val UPLOAD_BUFFER_BYTES = 64 * 1024
    }
}
