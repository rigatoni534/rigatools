@file:OptIn(ExperimentalMaterial3Api::class, ExperimentalMaterial3ExpressiveApi::class)

package com.rigatools.remote.ui

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.material3.ButtonGroupDefaults
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.ExperimentalMaterial3ExpressiveApi
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.ToggleButton
import androidx.compose.material3.ToggleButtonDefaults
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
                color = MaterialTheme.colorScheme.primary,
                modifier = Modifier.padding(top = 8.dp),
            )
            ThemeModeButtons(selected = themeMode, onSelect = onThemeChange)

            SectionDivider()

            Text(
                text = stringResource(R.string.settings_updates),
                style = MaterialTheme.typography.titleSmall,
                color = MaterialTheme.colorScheme.primary,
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

            SectionDivider()

            Text(
                text = stringResource(R.string.settings_security),
                style = MaterialTheme.typography.titleSmall,
                color = MaterialTheme.colorScheme.primary,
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

            SectionDivider()

            Text(
                text = stringResource(R.string.settings_about),
                style = MaterialTheme.typography.titleSmall,
                color = MaterialTheme.colorScheme.primary,
            )
            Text(
                text = stringResource(R.string.settings_about_detail, installedVersion),
                style = MaterialTheme.typography.bodyMedium,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
        }
    }
}

/** Expressive connected button group for Auto / Light / Dark. */
@Composable
private fun ThemeModeButtons(selected: ThemeMode, onSelect: (ThemeMode) -> Unit) {
    val options = ThemeMode.entries
    Row(
        horizontalArrangement = Arrangement.spacedBy(2.dp),
        modifier = Modifier.fillMaxWidth(),
    ) {
        options.forEachIndexed { index, mode ->
            ToggleButton(
                checked = mode == selected,
                onCheckedChange = { onSelect(mode) },
                shapes = when (index) {
                    0 -> ButtonGroupDefaults.connectedLeadingButtonShapes()
                    options.lastIndex -> ButtonGroupDefaults.connectedTrailingButtonShapes()
                    else -> ButtonGroupDefaults.connectedMiddleButtonShapes()
                },
                colors = ToggleButtonDefaults.colors(
                    containerColor = MaterialTheme.colorScheme.surfaceContainerHighest,
                    contentColor = MaterialTheme.colorScheme.onSurfaceVariant,
                ),
                modifier = Modifier.weight(1f),
            ) {
                Text(
                    text = themeLabel(mode),
                    style = MaterialTheme.typography.labelLarge,
                )
            }
        }
    }
}

@Composable
private fun SectionDivider() {
    HorizontalDivider(
        modifier = Modifier.padding(vertical = 4.dp),
        color = MaterialTheme.colorScheme.outlineVariant,
    )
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
