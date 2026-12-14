package com.rigatools.remote.update

import android.app.Application
import android.content.ActivityNotFoundException
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.provider.Settings
import androidx.core.content.FileProvider
import com.rigatools.remote.BuildConfig
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import okhttp3.HttpUrl.Companion.toHttpUrlOrNull
import okhttp3.OkHttpClient
import okhttp3.Request
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.io.FileOutputStream
import java.io.IOException
import java.util.concurrent.TimeUnit

/**
 * Checks the latest published GitHub release and installs its APK through the system
 * installer. State lives here, apart from the session, so an update never touches a call.
 */
class UpdateManager(private val application: Application) {

    private val http = OkHttpClient.Builder()
        .connectTimeout(15, TimeUnit.SECONDS)
        .readTimeout(30, TimeUnit.SECONDS)
        .build()

    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val _state = MutableStateFlow(UpdateUiState())
    val state: StateFlow<UpdateUiState> = _state.asStateFlow()

    private var checkJob: Job? = null
    private var downloadJob: Job? = null

    fun check(installedVersion: String, manual: Boolean) {
        if (checkJob?.isActive == true || downloadJob?.isActive == true) return
        _state.value = UpdateUiState(
            status = UpdateStatus.Checking,
            installedVersion = installedVersion,
            manual = manual,
        )
        checkJob = scope.launch {
            try {
                val release = fetchLatestRelease()
                if (release == null) {
                    _state.value = UpdateUiState(
                        status = UpdateStatus.UpToDate,
                        installedVersion = installedVersion,
                        failure = UpdateFailure.NoRelease,
                        manual = manual,
                    )
                    return@launch
                }
                val newer = compareVersions(release.version, installedVersion) > 0
                _state.value = UpdateUiState(
                    status = if (newer) UpdateStatus.Available else UpdateStatus.UpToDate,
                    installedVersion = installedVersion,
                    release = if (newer) release else null,
                    manual = manual,
                    promptVisible = newer,
                )
            } catch (e: Exception) {
                // The automatic check stays quiet; only a check the user asked for reports a fault.
                _state.value = if (manual) {
                    UpdateUiState(
                        status = UpdateStatus.Failed,
                        installedVersion = installedVersion,
                        failure = if (e is NoAssetException) UpdateFailure.NoAsset else UpdateFailure.Network,
                        manual = true,
                    )
                } else {
                    UpdateUiState(status = UpdateStatus.Idle, installedVersion = installedVersion)
                }
            }
        }
    }

    fun download() {
        val release = _state.value.release ?: return
        if (downloadJob?.isActive == true || checkJob?.isActive == true) return
        _state.update {
            it.copy(status = UpdateStatus.Downloading, progress = 0f, failure = null, promptVisible = true)
        }
        downloadJob = scope.launch {
            try {
                val directory = File(application.cacheDir, UPDATE_DIRECTORY).apply { mkdirs() }
                directory.listFiles()?.forEach { it.delete() }
                val target = File(directory, "rigatools-${safeName(release.tag)}.apk")
                val part = File(directory, target.name + ".part")
                if (!isAllowedAssetUrl(release.downloadUrl)) throw IOException("Host not allowed")
                val request = Request.Builder()
                    .url(release.downloadUrl)
                    .header("User-Agent", USER_AGENT)
                    .build()
                http.newCall(request).execute().use { response ->
                    if (!response.isSuccessful) throw IOException("HTTP ${response.code}")
                    val total = if (release.sizeBytes > 0) release.sizeBytes else response.body.contentLength()
                    var received = 0L
                    var lastPercent = -1
                    FileOutputStream(part).use { output ->
                        response.body.byteStream().use { input ->
                            val buffer = ByteArray(BUFFER_BYTES)
                            while (true) {
                                val read = input.read(buffer)
                                if (read < 0) break
                                output.write(buffer, 0, read)
                                received += read
                                val percent = if (total > 0) ((received * 100) / total).toInt() else 0
                                if (percent != lastPercent) {
                                    lastPercent = percent
                                    _state.update {
                                        it.copy(
                                            progress = if (total > 0) {
                                                (received.toFloat() / total).coerceIn(0f, 1f)
                                            } else {
                                                0f
                                            },
                                        )
                                    }
                                }
                            }
                        }
                    }
                }
                if (!isApk(part)) {
                    part.delete()
                    throw BadApkException()
                }
                if (!part.renameTo(target)) {
                    part.delete()
                    throw IOException("Could not keep the download")
                }
                _state.update {
                    it.copy(
                        status = UpdateStatus.ReadyToInstall,
                        progress = 1f,
                        failure = null,
                        downloadedPath = target.absolutePath,
                    )
                }
            } catch (e: BadApkException) {
                fail(UpdateFailure.NotAnApk)
            } catch (e: Exception) {
                fail(UpdateFailure.Download)
            }
        }
    }

    /** Opens the system installer. It is always a visible prompt, never a silent install. */
    fun install(context: Context) {
        val path = _state.value.downloadedPath ?: return
        val file = File(path)
        if (!file.exists() || !isApk(file)) {
            _state.update {
                it.copy(status = UpdateStatus.Failed, failure = UpdateFailure.Download, promptVisible = true)
            }
            return
        }
        if (!context.packageManager.canRequestPackageInstalls()) {
            _state.update {
                it.copy(status = UpdateStatus.ReadyToInstall, failure = UpdateFailure.Permission, promptVisible = true)
            }
            return
        }
        val uri = try {
            FileProvider.getUriForFile(context, "${BuildConfig.APPLICATION_ID}.fileprovider", file)
        } catch (e: Exception) {
            _state.update { it.copy(failure = UpdateFailure.Install) }
            return
        }
        val intent = Intent(Intent.ACTION_VIEW).apply {
            setDataAndType(uri, APK_MIME_TYPE)
            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
            addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        }
        try {
            context.startActivity(intent)
            _state.update {
                it.copy(
                    status = UpdateStatus.Idle,
                    promptVisible = false,
                    failure = null,
                    downloadedPath = null,
                )
            }
        } catch (e: ActivityNotFoundException) {
            _state.update { it.copy(failure = UpdateFailure.Install) }
        }
    }

    fun openInstallSettings(context: Context) {
        val intent = Intent(
            Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,
            Uri.parse("package:${context.packageName}"),
        ).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        try {
            context.startActivity(intent)
        } catch (e: ActivityNotFoundException) {
            _state.update { it.copy(failure = UpdateFailure.Permission) }
        }
    }

    fun showPrompt() {
        _state.update { if (it.release != null) it.copy(promptVisible = true) else it }
    }

    fun dismiss() {
        _state.update { it.copy(promptVisible = false) }
    }

    fun close() {
        scope.cancel()
    }

    private fun fetchLatestRelease(): ReleaseInfo? {
        val request = Request.Builder()
            .url(RELEASES_URL)
            .header("Accept", GITHUB_ACCEPT)
            .header("User-Agent", USER_AGENT)
            .build()
        http.newCall(request).execute().use { response ->
            if (response.code == 404) return null // no published release yet
            if (!response.isSuccessful) throw IOException("HTTP ${response.code}")
            val json = JSONObject(response.body.string())
            if (json.optBoolean("draft", false)) return null
            val tag = json.optString("tag_name").trim()
            if (tag.isEmpty()) throw IOException("No tag")
            val assets: JSONArray = json.optJSONArray("assets") ?: JSONArray()
            var apk: JSONObject? = null
            for (index in 0 until assets.length()) {
                val candidate = assets.optJSONObject(index) ?: continue
                if (candidate.optString("name").endsWith(".apk", ignoreCase = true)) {
                    apk = candidate
                    break
                }
            }
            val asset = apk ?: throw NoAssetException()
            val version = tag.let { if (it.startsWith("v", ignoreCase = true)) it.substring(1) else it }
            return ReleaseInfo(
                tag = tag,
                version = version,
                title = json.optString("name").ifEmpty { tag },
                notes = json.optString("body"),
                assetName = asset.optString("name"),
                downloadUrl = asset.optString("browser_download_url"),
                sizeBytes = asset.optLong("size", 0L),
            )
        }
    }

    /** The only hosts this app downloads from: the release page and GitHub's asset host. */
    private fun isAllowedAssetUrl(url: String): Boolean {
        val parsed = url.toHttpUrlOrNull() ?: return false
        if (parsed.scheme != "https") return false
        val host = parsed.host.lowercase()
        return host == "github.com" || host == "objects.githubusercontent.com"
    }

    private fun isApk(file: File): Boolean {
        if (file.length() < 4) return false
        val signature = ByteArray(4)
        file.inputStream().use { input ->
            if (input.read(signature) != 4) return false
        }
        if (signature[0] != 'P'.code.toByte() || signature[1] != 'K'.code.toByte()) return false
        val archive = application.packageManager.getPackageArchiveInfo(file.absolutePath, 0)
            ?: return false
        return archive.packageName == BuildConfig.APPLICATION_ID
    }

    private fun fail(failure: UpdateFailure) {
        _state.update {
            it.copy(status = UpdateStatus.Failed, failure = failure, promptVisible = true)
        }
    }

    private fun safeName(value: String): String =
        value.replace(Regex("[^A-Za-z0-9._-]"), "-").ifEmpty { "update" }

    private class NoAssetException : Exception()

    private class BadApkException : Exception()

    private companion object {
        const val RELEASES_URL = "https://api.github.com/repos/rigatoni534/rigatools/releases/latest"
        const val GITHUB_ACCEPT = "application/vnd.github.v3+json"
        const val USER_AGENT = "Rigatools-Remote"
        const val UPDATE_DIRECTORY = "updates"
        const val APK_MIME_TYPE = "application/vnd.android.package-archive"
        const val BUFFER_BYTES = 64 * 1024
    }
}
