package com.rigatools.remote.ui

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.remember
import androidx.compose.ui.Modifier
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.unit.dp
import com.rigatools.remote.R
import com.rigatools.remote.update.UpdateFailure
import com.rigatools.remote.update.UpdateStatus
import com.rigatools.remote.update.UpdateUiState

private const val NOTES_LIMIT = 700

@Composable
fun UpdateDialog(
    state: UpdateUiState,
    onUpdate: () -> Unit,
    onInstall: () -> Unit,
    onOpenInstallSettings: () -> Unit,
    onDismiss: () -> Unit,
) {
    val release = state.release ?: return
    val notes = remember(release.notes) { shorten(release.notes) }
    val downloading = state.status == UpdateStatus.Downloading

    AlertDialog(
        onDismissRequest = { if (!downloading) onDismiss() },
        title = {
            Text(
                text = stringResource(
                    when (state.status) {
                        UpdateStatus.Downloading -> R.string.update_title_downloading
                        UpdateStatus.ReadyToInstall -> R.string.update_title_ready
                        else -> R.string.update_title
                    },
                ),
            )
        },
        text = {
            Column(
                modifier = Modifier.verticalScroll(rememberScrollState()),
                verticalArrangement = Arrangement.spacedBy(8.dp),
            ) {
                Text(
                    text = stringResource(
                        R.string.update_summary,
                        release.version,
                        state.installedVersion,
                    ),
                    style = MaterialTheme.typography.bodyMedium,
                )
                if (notes.isNotEmpty()) {
                    Text(
                        text = stringResource(R.string.update_whats_new),
                        style = MaterialTheme.typography.titleSmall,
                    )
                    Text(text = notes, style = MaterialTheme.typography.bodySmall)
                }
                when (state.status) {
                    UpdateStatus.Downloading -> {
                        LinearProgressIndicator(
                            progress = { state.progress },
                            modifier = Modifier.fillMaxWidth(),
                        )
                        Text(
                            text = stringResource(
                                R.string.update_progress,
                                (state.progress * 100).toInt(),
                            ),
                            style = MaterialTheme.typography.labelSmall,
                        )
                    }

                    UpdateStatus.ReadyToInstall -> state.failure?.let { failure ->
                        Text(
                            text = updateFailureText(failure),
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.error,
                        )
                    }

                    UpdateStatus.Failed -> state.failure?.let { failure ->
                        Text(
                            text = updateFailureText(failure),
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.error,
                        )
                    }

                    else -> Unit
                }
            }
        },
        confirmButton = {
            when (state.status) {
                UpdateStatus.Available -> TextButton(onClick = onUpdate) {
                    Text(stringResource(R.string.action_update))
                }

                UpdateStatus.Failed -> TextButton(onClick = onUpdate) {
                    Text(stringResource(R.string.action_try_again))
                }

                UpdateStatus.ReadyToInstall -> TextButton(onClick = onInstall) {
                    Text(stringResource(R.string.action_install))
                }

                else -> Unit
            }
        },
        dismissButton = {
            if (state.status == UpdateStatus.ReadyToInstall && state.failure == UpdateFailure.Permission) {
                TextButton(onClick = onOpenInstallSettings) {
                    Text(stringResource(R.string.action_open_settings))
                }
            }
            if (!downloading) {
                TextButton(onClick = onDismiss) {
                    Text(stringResource(R.string.action_later))
                }
            }
        },
    )
}

@Composable
fun updateFailureText(failure: UpdateFailure): String = when (failure) {
    UpdateFailure.NoRelease -> stringResource(R.string.update_failure_no_release)
    UpdateFailure.Network -> stringResource(R.string.update_failure_network)
    UpdateFailure.NoAsset -> stringResource(R.string.update_failure_no_asset)
    UpdateFailure.NotAnApk -> stringResource(R.string.update_failure_not_apk)
    UpdateFailure.Download -> stringResource(R.string.update_failure_download)
    UpdateFailure.Permission -> stringResource(R.string.update_failure_permission)
    UpdateFailure.Install -> stringResource(R.string.update_failure_install)
}

private fun shorten(body: String): String {
    val clean = body.trim()
    if (clean.length <= NOTES_LIMIT) return clean
    return clean.take(NOTES_LIMIT).trimEnd() + "…"
}
