package com.rigatools.remote.ui

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.padding
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.FilterChip
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.rememberModalBottomSheetState
import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.unit.dp
import com.rigatools.remote.BuildConfig
import com.rigatools.remote.R
import com.rigatools.remote.data.ThemeMode
import com.rigatools.remote.update.UpdateFailure
import com.rigatools.remote.update.UpdateStatus
import com.rigatools.remote.update.UpdateUiState

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun SettingsSheet(
    themeMode: ThemeMode,
    hasSavedToken: Boolean,
    update: UpdateUiState,
    onThemeChange: (ThemeMode) -> Unit,
    onForgetToken: () -> Unit,
    onCheckForUpdates: () -> Unit,
    onShowUpdate: () -> Unit,
    onDismiss: () -> Unit,
) {
    val sheetState = rememberModalBottomSheetState()
    val installedVersion = BuildConfig.VERSION_NAME

    ModalBottomSheet(onDismissRequest = onDismiss, sheetState = sheetState) {
        Column(
            modifier = Modifier
                .padding(horizontal = 24.dp)
                .padding(bottom = 32.dp),
            verticalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            Text(
                text = stringResource(R.string.settings_title),
                style = MaterialTheme.typography.headlineSmall,
            )

            Text(
                text = stringResource(R.string.settings_theme),
                style = MaterialTheme.typography.titleSmall,
                modifier = Modifier.padding(top = 8.dp),
            )
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                ThemeMode.entries.forEach { mode ->
                    FilterChip(
                        selected = themeMode == mode,
                        onClick = { onThemeChange(mode) },
                        label = { Text(themeLabel(mode)) },
                    )
                }
            }

            HorizontalDivider(modifier = Modifier.padding(vertical = 8.dp))

            Text(
                text = stringResource(R.string.settings_updates),
                style = MaterialTheme.typography.titleSmall,
            )
            Text(
                text = updateSummary(update, installedVersion),
                style = MaterialTheme.typography.bodyMedium,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
            Row {
                TextButton(
                    onClick = onCheckForUpdates,
                    enabled = update.status != UpdateStatus.Checking,
                ) {
                    Text(stringResource(R.string.action_check))
                }
                if (update.release != null) {
                    TextButton(onClick = onShowUpdate) {
                        Text(stringResource(R.string.action_show_update))
                    }
                }
            }

            HorizontalDivider(modifier = Modifier.padding(vertical = 8.dp))

            Text(
                text = stringResource(R.string.settings_security),
                style = MaterialTheme.typography.titleSmall,
            )
            Text(
                text = stringResource(
                    if (hasSavedToken) R.string.settings_token_saved else R.string.settings_token_none,
                ),
                style = MaterialTheme.typography.bodyMedium,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
            TextButton(onClick = onForgetToken, enabled = hasSavedToken) {
                Text(stringResource(R.string.action_forget_token))
            }

            HorizontalDivider(modifier = Modifier.padding(vertical = 8.dp))

            Text(
                text = stringResource(R.string.settings_about),
                style = MaterialTheme.typography.titleSmall,
            )
            Text(
                text = stringResource(R.string.settings_about_detail, installedVersion),
                style = MaterialTheme.typography.bodyMedium,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
        }
    }
}

@Composable
private fun updateSummary(update: UpdateUiState, installedVersion: String): String {
    val version = update.release?.version.orEmpty()
    return when (update.status) {
        UpdateStatus.Checking -> stringResource(R.string.settings_updates_checking)
        UpdateStatus.UpToDate -> if (update.failure == UpdateFailure.NoRelease) {
            stringResource(R.string.update_failure_no_release)
        } else {
            stringResource(R.string.settings_updates_current, installedVersion)
        }
        UpdateStatus.Available -> stringResource(R.string.settings_updates_available, version)
        UpdateStatus.Downloading -> stringResource(R.string.settings_updates_downloading, version)
        UpdateStatus.ReadyToInstall -> stringResource(R.string.settings_updates_ready, version)
        UpdateStatus.Failed -> update.failure?.let { updateFailureText(it) }
            ?: stringResource(R.string.settings_updates_idle, installedVersion)

        UpdateStatus.Idle -> stringResource(R.string.settings_updates_idle, installedVersion)
    }
}
