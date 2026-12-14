package com.rigatools.remote

import android.app.Application
import android.content.Context
import android.content.pm.PackageManager
import android.os.Build
import android.os.Environment
import androidx.lifecycle.AndroidViewModel
import com.rigatools.remote.data.SecureTokenStore
import com.rigatools.remote.data.SettingsStore
import com.rigatools.remote.data.ThemeMode
import com.rigatools.remote.net.Failure
import com.rigatools.remote.protocol.Notice
import com.rigatools.remote.net.ProtocolClient
import com.rigatools.remote.net.SessionState
import com.rigatools.remote.net.TransferState
import com.rigatools.remote.protocol.ChatMessage
import com.rigatools.remote.protocol.Peer
import com.rigatools.remote.protocol.Protocol
import com.rigatools.remote.protocol.Welcome
import com.rigatools.remote.update.UpdateManager
import com.rigatools.remote.update.UpdateUiState
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import java.io.File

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
    val notice: Notice? = null,
)

class AppViewModel(application: Application) : AndroidViewModel(application) {

    private val settings = SettingsStore(application)
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
    private val _ui = MutableStateFlow(AppUiState())
    val ui: StateFlow<AppUiState> = _ui.asStateFlow()

    // Update state is separate from the session on purpose.
    private val updates = UpdateManager(application)
    val updateState: StateFlow<UpdateUiState> = updates.state

    private var client: ProtocolClient? = null
    private var sessionJob: Job? = null
    private var sessionToken: String? = null
    private var savedToken: String? = null

    init {
        val token = SecureTokenStore.load(application)
        savedToken = token
        _ui.value = AppUiState(
            host = settings.host,
            port = settings.port,
            token = token.orEmpty(),
            hasSavedToken = token != null,
            themeMode = settings.themeMode,
        )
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

    fun connect() {
        if (client != null) return
        val state = _ui.value
        val host = normaliseHost(state.host)
        val port = state.port.trim().toIntOrNull()
        val token = state.token.trim()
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
        sessionToken = token
        _ui.update { it.copy(host = host, failure = null, connecting = true) }

        val newClient = ProtocolClient(
            deviceName = deviceName(),
            downloadsDir = downloadsDirectory(getApplication()),
        )
        client = newClient
        sessionJob = scope.launch {
            newClient.state.collect { session -> applySession(session) }
        }
        newClient.connect(host, port, token)
    }

    fun disconnect() {
        releaseClient()
        _ui.update {
            it.copy(
                screen = Screen.Connect,
                connecting = false,
                welcome = null,
                peers = emptyList(),
                messages = emptyList(),
                transfers = emptyList(),
                failure = null,
            )
        }
    }

    fun sendMessage(text: String) {
        val body = text.trim()
        if (body.isEmpty()) return
        client?.sendText(body.take(MAX_MESSAGE_LENGTH))
    }

    fun download(transferId: String) {
        client?.download(transferId)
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
        client?.clearNotice()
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
        releaseClient()
        updates.close()
        scope.cancel()
    }

    private fun applySession(session: SessionState) {
        val phase = session.phase
        if (phase == SessionState.Phase.Ready) {
            val token = sessionToken
            if (token != null && token != savedToken) {
                SecureTokenStore.save(getApplication(), token)
                savedToken = token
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
                notice = session.notice ?: ui.notice,
            )
        }
        if (phase == SessionState.Phase.Closed) {
            releaseClient()
        }
    }

    private fun releaseClient() {
        val current = client
        client = null
        sessionJob?.cancel()
        sessionJob = null
        sessionToken = null
        current?.close()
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

    private fun deviceName(): String =
        Build.MODEL?.trim()?.takeIf { it.isNotEmpty() }?.take(64) ?: "Android"

    private fun downloadsDirectory(application: Application): File {
        val external = application.getExternalFilesDir(Environment.DIRECTORY_DOWNLOADS)
        return external ?: File(application.filesDir, "downloads")
    }

    private companion object {
        const val MAX_MESSAGE_LENGTH = 8000
        const val AUTO_CHECK_DELAY_MS = 3_000L
    }
}
