package com.rigatools.remote.session

import android.app.Application
import android.os.Build
import android.os.Environment
import android.util.Log
import com.rigatools.remote.data.SecureTokenStore
import com.rigatools.remote.data.SettingsStore
import com.rigatools.remote.net.Failure
import com.rigatools.remote.net.ProtocolClient
import com.rigatools.remote.net.SessionState
import com.rigatools.remote.protocol.Protocol
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import java.io.File
import java.io.InputStream

/**
 * Owns the WebSocket for the whole process, not for the activity or the ViewModel.
 *
 * Home, the system file picker and an activity recreation do not touch this object,
 * so the socket stays open while the app is not visible. OkHttp keeps the connection
 * alive with its own ping every 20 s and answers the server's ping frames; the server
 * closes only after 90 s without frames, so a live process keeps the session up.
 * If Android kills the process, [sessionActive] still says a session was live, and the
 * next start connects again with the saved host, port and keystore token.
 */
class SessionRepository(private val application: Application) {

    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
    private val settings = SettingsStore(application)
    private val _session = MutableStateFlow(SessionState())
    val session: StateFlow<SessionState> = _session.asStateFlow()

    private var client: ProtocolClient? = null
    private var clientJob: Job? = null
    private var token: String = ""
    private var host: String = ""
    private var port: Int = Protocol.DEFAULT_PORT
    private var userClosed = false
    private var serviceRunning = false

    init {
        // A live session before the process died: connect again without user input.
        val savedToken = SecureTokenStore.load(application)
        val savedHost = settings.host
        if (settings.sessionActive && !savedToken.isNullOrEmpty() && savedHost.isNotEmpty()) {
            val savedPort = settings.port.toIntOrNull() ?: Protocol.DEFAULT_PORT
            Log.d(TAG, "auto-connect to saved session $savedHost:$savedPort")
            connect(savedHost, savedPort, savedToken)
        }
    }

    fun connect(host: String, port: Int, token: String) {
        userClosed = false
        startClient(host, port, token)
    }

    fun disconnect() {
        userClosed = true
        settings.sessionActive = false
        clientJob?.cancel()
        clientJob = null
        client?.close()
        client = null
        _session.value = SessionState(phase = SessionState.Phase.Closed)
    }

    fun sendText(text: String): Boolean = client?.sendText(text) ?: false

    fun downloadOffer(transferId: String) {
        client?.download(transferId)
    }

    fun downloadListed(transferId: String) {
        client?.downloadListed(transferId)
    }

    fun refreshFiles() {
        client?.refreshFiles()
    }

    fun deleteFile(transferId: String) {
        client?.deleteFile(transferId)
    }

    fun offerUpload(name: String, size: Long, mime: String, sha256: String?, open: () -> InputStream?) {
        client?.offerUpload(name, size, mime, sha256, open)
    }

    fun clearNotice() {
        client?.clearNotice()
    }

    private fun startClient(host: String, port: Int, token: String) {
        this.host = host
        this.port = port
        this.token = token
        clientJob?.cancel()
        clientJob = null
        client?.close()
        val newClient = ProtocolClient(
            deviceName = deviceName(),
            downloadsDir = downloadsDirectory(),
        )
        client = newClient
        clientJob = scope.launch {
            newClient.state.collect { state -> onSessionState(state) }
        }
        newClient.connect(host, port, token)
    }

    private fun onSessionState(state: SessionState) {
        _session.value = state
        when (state.phase) {
            SessionState.Phase.Ready -> {
                // Keep the process out of the cached state for the life of the session.
                if (!serviceRunning) {
                    serviceRunning = true
                    Log.d(TAG, "session Ready")
                    SessionService.start(application, state.welcome?.server?.name.orEmpty())
                }
                settings.sessionActive = true
                if (host.isNotEmpty()) {
                    settings.host = host
                    settings.port = port.toString()
                }
                // Save here too: the activity may already be gone when the server greets us.
                if (token.isNotEmpty()) SecureTokenStore.save(application, token)
            }

            SessionState.Phase.Closed -> {
                Log.d(TAG, "session Closed userClosed=$userClosed failure=${state.failure}")
                if (serviceRunning) {
                    serviceRunning = false
                    SessionService.stop(application)
                }
                if (userClosed) return
                // A refused token or protocol mismatch will not fix itself on the next start.
                val failure = state.failure
                if (failure is Failure.WrongToken || failure is Failure.VersionMismatch) {
                    settings.sessionActive = false
                }
            }

            else -> Unit
        }
    }

    private companion object {
        const val TAG = "RigatoolsSession"
    }

    private fun deviceName(): String =
        Build.MODEL?.trim()?.takeIf { it.isNotEmpty() }?.take(64) ?: "Android"

    private fun downloadsDirectory(): File {
        val external = application.getExternalFilesDir(Environment.DIRECTORY_DOWNLOADS)
        return external ?: File(application.filesDir, "downloads")
    }
}
