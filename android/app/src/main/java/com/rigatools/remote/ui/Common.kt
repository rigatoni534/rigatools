package com.rigatools.remote.ui

import androidx.compose.runtime.Composable
import androidx.compose.ui.res.stringResource
import com.rigatools.remote.R
import com.rigatools.remote.data.ThemeMode
import com.rigatools.remote.net.Failure
import com.rigatools.remote.protocol.Notice
import java.time.Instant
import java.time.ZoneId
import java.time.format.DateTimeFormatter

/** Human text for a connect failure. Every case has its own line so a user knows what to fix. */
@Composable
fun failureText(failure: Failure): String = when (failure) {
    Failure.MissingHost -> stringResource(R.string.error_missing_host)
    Failure.ScannedWithoutAddress -> stringResource(R.string.error_scan_without_address)
    Failure.BadPort -> stringResource(R.string.error_bad_port)
    Failure.MissingToken -> stringResource(R.string.error_missing_token)
    Failure.BadTokenShape -> stringResource(R.string.error_token_shape)
    Failure.WrongToken -> stringResource(R.string.error_wrong_token)
    Failure.Refused -> stringResource(R.string.error_refused)
    Failure.Timeout -> stringResource(R.string.error_timeout)
    Failure.HostNotFound -> stringResource(R.string.error_host_not_found)
    Failure.BadAddress -> stringResource(R.string.error_bad_address)
    Failure.VersionMismatch -> stringResource(R.string.error_version)
    Failure.Busy -> stringResource(R.string.error_busy)
    Failure.IdleTimeout -> stringResource(R.string.error_idle)
    Failure.Lost -> stringResource(R.string.error_lost)
    is Failure.Server -> stringResource(R.string.error_server, failure.detail)
}

@Composable
fun noticeText(notice: Notice): String = when (notice.code) {
    "not_implemented" -> stringResource(R.string.notice_not_implemented)
    "token_cleared" -> stringResource(R.string.notice_token_forgotten)
    "ack_error" -> stringResource(R.string.notice_rejected, notice.message)
    "disconnect" -> stringResource(R.string.notice_disconnected, notice.message)
    "file_deleted" -> stringResource(R.string.notice_file_deleted, notice.message)
    "delete_failed" -> stringResource(R.string.notice_delete_failed, transferFailureText(notice.message))
    "upload_unreadable" -> stringResource(R.string.notice_upload_unreadable)
    else -> notice.message.ifEmpty { stringResource(R.string.notice_generic) }
}

/** Text for a transfer failure code: an HTTP status code or a protocol reason. */
@Composable
fun transferFailureText(code: String?): String {
    if (code.isNullOrEmpty()) return stringResource(R.string.error_io)
    if (code.startsWith("http_")) {
        return when (val status = code.removePrefix("http_").toIntOrNull()) {
            401 -> stringResource(R.string.error_http_401)
            403 -> stringResource(R.string.error_http_403)
            404 -> stringResource(R.string.error_http_404)
            416 -> stringResource(R.string.error_http_416)
            null -> stringResource(R.string.error_transfer_network)
            else -> stringResource(R.string.error_http_other, status)
        }
    }
    return when (code) {
        "hash_mismatch" -> stringResource(R.string.error_hash_mismatch)
        "size_mismatch" -> stringResource(R.string.error_size_mismatch)
        "timeout" -> stringResource(R.string.error_transfer_timeout)
        "token_invalid" -> stringResource(R.string.error_token_invalid)
        "too_large" -> stringResource(R.string.error_too_large)
        "busy" -> stringResource(R.string.error_transfer_busy)
        "no_space" -> stringResource(R.string.error_no_space)
        "unsupported_name" -> stringResource(R.string.error_unsupported_name)
        "declined" -> stringResource(R.string.error_declined)
        "cancelled" -> stringResource(R.string.error_cancelled)
        else -> stringResource(R.string.error_io)
    }
}

@Composable
fun themeLabel(mode: ThemeMode): String = when (mode) {
    ThemeMode.Auto -> stringResource(R.string.theme_auto)
    ThemeMode.Light -> stringResource(R.string.theme_light)
    ThemeMode.Dark -> stringResource(R.string.theme_dark)
}

private val TIME_FORMAT = DateTimeFormatter.ofPattern("HH:mm").withZone(ZoneId.systemDefault())
private val DATE_FORMAT = DateTimeFormatter.ofPattern("yyyy-MM-dd HH:mm").withZone(ZoneId.systemDefault())

fun formatMessageTime(iso: String): String = try {
    TIME_FORMAT.format(Instant.parse(iso))
} catch (e: Exception) {
    ""
}

fun formatFileDate(iso: String): String = try {
    DATE_FORMAT.format(Instant.parse(iso))
} catch (e: Exception) {
    ""
}
