package com.rigatools.remote.update

/** A published GitHub release that has an APK asset. */
data class ReleaseInfo(
    val tag: String,
    val version: String,
    val title: String,
    val notes: String,
    val assetName: String,
    val downloadUrl: String,
    val sizeBytes: Long,
)

enum class UpdateStatus { Idle, Checking, UpToDate, Available, Downloading, ReadyToInstall, Failed }

enum class UpdateFailure {
    NoRelease,
    Network,
    NoAsset,
    NotAnApk,
    Download,
    Permission,
    Install,
}

data class UpdateUiState(
    val status: UpdateStatus = UpdateStatus.Idle,
    val installedVersion: String = "",
    val release: ReleaseInfo? = null,
    val progress: Float = 0f,
    val failure: UpdateFailure? = null,
    val manual: Boolean = false,
    val promptVisible: Boolean = false,
    val downloadedPath: String? = null,
)

/**
 * Compares two dotted versions, for example `v1.2.0` and `1.1.9`.
 * A missing segment counts as zero. Text without digits counts as zero.
 */
fun compareVersions(left: String, right: String): Int {
    val a = numbers(left)
    val b = numbers(right)
    for (index in 0 until maxOf(a.size, b.size)) {
        val x = a.getOrElse(index) { 0 }
        val y = b.getOrElse(index) { 0 }
        if (x != y) return x.compareTo(y)
    }
    return 0
}

private fun numbers(value: String): List<Int> {
    val trimmed = value.trim().let { if (it.startsWith("v", ignoreCase = true)) it.substring(1) else it }
    return Regex("\\d+")
        .findAll(trimmed)
        .mapNotNull { it.value.toIntOrNull() }
        .toList()
}
