@file:OptIn(ExperimentalMaterial3Api::class, ExperimentalMaterial3ExpressiveApi::class)

package com.rigatools.remote.ui

import android.net.Uri
import android.text.format.Formatter
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.animation.AnimatedContent
import androidx.compose.animation.EnterTransition
import androidx.compose.animation.ExitTransition
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.scaleIn
import androidx.compose.animation.togetherWith
import androidx.compose.foundation.Image
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.ButtonGroupDefaults
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.ExperimentalMaterial3ExpressiveApi
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.LinearWavyProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.SnackbarHost
import androidx.compose.material3.SnackbarHostState
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.material3.TopAppBarDefaults
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.rigatools.remote.AppUiState
import com.rigatools.remote.R
import com.rigatools.remote.net.FileEntry
import com.rigatools.remote.net.TransferState
import com.rigatools.remote.net.TransferStatus
import com.rigatools.remote.net.UploadState
import com.rigatools.remote.protocol.ChatMessage
import com.rigatools.remote.protocol.Peer
import com.rigatools.remote.ui.theme.LocalAnimationsEnabled

@Composable
fun SessionScreen(
    state: AppUiState,
    snackbarHostState: SnackbarHostState,
    onSend: (String) -> Unit,
    onRetryOffer: (String) -> Unit,
    onRefreshFiles: () -> Unit,
    onDownloadFile: (String) -> Unit,
    onDeleteFile: (String) -> Unit,
    onUpload: (Uri) -> Unit,
    onDisconnect: () -> Unit,
    onOpenSettings: () -> Unit,
) {
    val welcome = state.welcome ?: return
    val listState = rememberLazyListState()
    val savedToTemplate = stringResource(R.string.notice_saved_to)
    val announced = remember { mutableSetOf<String>() }
    var draft by rememberSaveable { mutableStateOf("") }
    var pendingDelete by remember { mutableStateOf<FileEntry?>(null) }
    val uploadLauncher = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocument()) { uri ->
        if (uri != null) onUpload(uri)
    }

    val peers = state.peers.filter { it.peerId != welcome.session.peerId }

    LaunchedEffect(state.messages.size) {
        if (state.messages.isNotEmpty()) {
            val last = listState.layoutInfo.totalItemsCount - 1
            if (last >= 0) listState.animateScrollToItem(last)
        }
    }

    LaunchedEffect(state.transfers, state.files) {
        val saved = state.transfers
            .filter { it.status == TransferStatus.Saved && it.savedPath != null }
            .map { it.offer.transferId to it.savedPath!! } +
            state.files
                .filter { it.status == TransferStatus.Saved && it.savedPath != null }
                .map { it.file.transferId to it.savedPath!! }
        saved.forEach { (transferId, path) ->
            if (announced.add(transferId)) {
                snackbarHostState.showSnackbar(savedToTemplate.format(path))
            }
        }
    }

    Scaffold(
        modifier = Modifier.fillMaxSize(),
        snackbarHost = { SnackbarHost(snackbarHostState) },
        topBar = {
            TopAppBar(
                title = {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Image(
                            painter = painterResource(R.drawable.ic_badge),
                            contentDescription = null,
                            modifier = Modifier.size(28.dp),
                        )
                        Spacer(Modifier.width(10.dp))
                        Column {
                            Text(
                                text = welcome.server.name,
                                style = MaterialTheme.typography.titleLarge,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis,
                            )
                            Text(
                                text = stringResource(R.string.session_connected),
                                style = MaterialTheme.typography.labelMedium,
                                color = MaterialTheme.colorScheme.primary,
                            )
                        }
                    }
                },
                actions = {
                    TextButton(onClick = onOpenSettings) {
                        Text(stringResource(R.string.action_settings))
                    }
                    TextButton(
                        onClick = onDisconnect,
                        colors = ButtonDefaults.textButtonColors(
                            contentColor = MaterialTheme.colorScheme.error,
                        ),
                    ) {
                        Text(stringResource(R.string.action_disconnect))
                    }
                },
                colors = TopAppBarDefaults.topAppBarColors(
                    containerColor = Color.Transparent,
                ),
            )
        },
    ) { padding ->
        Column(
            modifier = Modifier
                .fillMaxSize()
                .padding(padding)
                .imePadding(),
        ) {
            LazyColumn(
                state = listState,
                modifier = Modifier
                    .fillMaxWidth()
                    .weight(1f),
                verticalArrangement = Arrangement.spacedBy(2.dp),
            ) {
                item(key = "server") {
                    ServerCard(
                        name = welcome.server.name,
                        version = welcome.server.version,
                        protocol = welcome.server.protocol,
                        port = welcome.server.port,
                        capabilities = welcome.server.capabilities,
                        peerCount = peers.size,
                        modifier = Modifier.animateItem(),
                    )
                }

                item(key = "peers-header") { SectionHeader(R.string.section_peers) }
                if (peers.isEmpty()) {
                    item(key = "peers-empty") { EmptyLine(R.string.peers_empty) }
                } else {
                    items(peers, key = { it.peerId }) { peer ->
                        PeerRow(peer = peer, modifier = Modifier.animateItem())
                    }
                }

                item(key = "files-header") {
                    Row(
                        modifier = Modifier
                            .fillMaxWidth()
                            .padding(start = 16.dp, end = 16.dp, top = 12.dp),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Text(
                            text = stringResource(R.string.section_files),
                            style = MaterialTheme.typography.titleSmall,
                            color = MaterialTheme.colorScheme.primary,
                            modifier = Modifier.weight(1f),
                        )
                        Row(
                            horizontalArrangement = Arrangement.spacedBy(2.dp),
                        ) {
                            Button(
                                onClick = { uploadLauncher.launch(arrayOf("*/*")) },
                                shape = ButtonGroupDefaults.connectedLeadingButtonShape,
                                contentPadding = PaddingValues(horizontal = 16.dp),
                            ) {
                                Text(stringResource(R.string.action_upload))
                            }
                            FilledTonalButton(
                                onClick = onRefreshFiles,
                                shape = ButtonGroupDefaults.connectedTrailingButtonShape,
                                contentPadding = PaddingValues(horizontal = 16.dp),
                            ) {
                                Text(stringResource(R.string.action_refresh))
                            }
                        }
                    }
                }
                if (state.filesLoading) {
                    item(key = "files-loading") {
                        LinearWavyProgressIndicator(
                            modifier = Modifier
                                .fillMaxWidth()
                                .padding(horizontal = 16.dp, vertical = 8.dp),
                        )
                    }
                }
                state.filesError?.let { error ->
                    item(key = "files-error") {
                        Text(
                            text = transferFailureText(error),
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.error,
                            modifier = Modifier.padding(horizontal = 16.dp, vertical = 4.dp),
                        )
                    }
                }
                if (state.files.isEmpty() && !state.filesLoading) {
                    item(key = "files-empty") { EmptyLine(R.string.files_empty) }
                } else {
                    items(state.files, key = { "file-${it.file.transferId}" }) { entry ->
                        FileListRow(
                            entry = entry,
                            modifier = Modifier.animateItem(),
                            onDownload = onDownloadFile,
                            onDeleteRequest = { pendingDelete = entry },
                        )
                    }
                }

                if (state.transfers.isNotEmpty() || state.uploads.isNotEmpty()) {
                    item(key = "transfers-header") { SectionHeader(R.string.section_transfers) }
                    items(state.transfers, key = { "offer-${it.offer.transferId}" }) { transfer ->
                        OfferRow(
                            transfer = transfer,
                            modifier = Modifier.animateItem(),
                            onRetry = onRetryOffer,
                        )
                    }
                    items(state.uploads, key = { "upload-${it.transferId}" }) { upload ->
                        UploadRow(upload = upload, modifier = Modifier.animateItem())
                    }
                }

                item(key = "not-yet-header") { SectionHeader(R.string.section_not_yet) }
                item(key = "not-yet-voice") { NotYetRow(R.string.feature_voice) }
                item(key = "not-yet-screen") { NotYetRow(R.string.feature_screen) }
                item(key = "not-yet-control") { NotYetRow(R.string.feature_control) }
                item(key = "not-yet-note") {
                    Text(
                        text = stringResource(R.string.not_yet_note),
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                        modifier = Modifier.padding(horizontal = 16.dp, vertical = 4.dp),
                    )
                }

                item(key = "messages-header") { SectionHeader(R.string.section_messages) }
                if (state.messages.isEmpty()) {
                    item(key = "messages-empty") { EmptyLine(R.string.messages_empty) }
                } else {
                    items(state.messages, key = { it.id }) { message ->
                        MessageRow(message = message, modifier = Modifier.animateItem())
                    }
                }
            }

            Composer(
                draft = draft,
                onDraftChange = { draft = it },
                onSend = {
                    if (draft.isNotBlank()) {
                        onSend(draft)
                        draft = ""
                    }
                },
            )
        }
    }

    pendingDelete?.let { entry ->
        AlertDialog(
            onDismissRequest = { pendingDelete = null },
            shape = MaterialTheme.shapes.extraLarge,
            title = { Text(stringResource(R.string.delete_title)) },
            text = { Text(stringResource(R.string.delete_message, entry.file.name)) },
            confirmButton = {
                TextButton(
                    onClick = {
                        onDeleteFile(entry.file.transferId)
                        pendingDelete = null
                    },
                ) {
                    Text(stringResource(R.string.action_delete))
                }
            },
            dismissButton = {
                TextButton(onClick = { pendingDelete = null }) {
                    Text(stringResource(R.string.action_cancel))
                }
            },
        )
    }
}

@Composable
private fun Composer(draft: String, onDraftChange: (String) -> Unit, onSend: () -> Unit) {
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .padding(horizontal = 12.dp, vertical = 8.dp),
        verticalAlignment = Alignment.Bottom,
    ) {
        OutlinedTextField(
            value = draft,
            onValueChange = onDraftChange,
            placeholder = { Text(stringResource(R.string.message_hint)) },
            maxLines = 4,
            shape = MaterialTheme.shapes.large,
            modifier = Modifier.weight(1f),
        )
        Button(
            onClick = onSend,
            enabled = draft.isNotBlank(),
            shape = MaterialTheme.shapes.large,
            modifier = Modifier.padding(start = 8.dp),
        ) {
            Text(stringResource(R.string.action_send))
        }
    }
}

@Composable
private fun ServerCard(
    name: String,
    version: String,
    protocol: Int,
    port: Int,
    capabilities: List<String>,
    peerCount: Int,
    modifier: Modifier = Modifier,
) {
    Surface(
        color = MaterialTheme.colorScheme.secondaryContainer,
        shape = MaterialTheme.shapes.extraLarge,
        modifier = modifier
            .fillMaxWidth()
            .padding(16.dp),
    ) {
        Column(modifier = Modifier.padding(20.dp)) {
            Text(
                text = stringResource(R.string.session_server, name),
                style = MaterialTheme.typography.titleLarge,
            )
            Text(
                text = stringResource(R.string.session_server_detail, version, protocol, port),
                style = MaterialTheme.typography.bodySmall,
                modifier = Modifier.padding(top = 4.dp),
            )
            if (capabilities.isNotEmpty()) {
                Text(
                    text = stringResource(R.string.session_capabilities, capabilities.joinToString(", ")),
                    style = MaterialTheme.typography.bodySmall,
                    modifier = Modifier.padding(top = 2.dp),
                )
            }
            Text(
                text = stringResource(R.string.session_peer_count, peerCount),
                style = MaterialTheme.typography.bodySmall,
                modifier = Modifier.padding(top = 2.dp),
            )
        }
    }
}

@Composable
private fun SectionHeader(label: Int) {
    Text(
        text = stringResource(label),
        style = MaterialTheme.typography.titleSmall,
        color = MaterialTheme.colorScheme.primary,
        modifier = Modifier.padding(start = 16.dp, end = 16.dp, top = 20.dp, bottom = 4.dp),
    )
}

@Composable
private fun EmptyLine(label: Int) {
    Text(
        text = stringResource(label),
        style = MaterialTheme.typography.bodyMedium,
        color = MaterialTheme.colorScheme.onSurfaceVariant,
        modifier = Modifier.padding(horizontal = 16.dp, vertical = 6.dp),
    )
}

@Composable
private fun PeerRow(peer: Peer, modifier: Modifier = Modifier) {
    Row(
        modifier = modifier
            .fillMaxWidth()
            .padding(horizontal = 16.dp, vertical = 6.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Column(modifier = Modifier.weight(1f)) {
            Text(text = peer.device.name, style = MaterialTheme.typography.bodyLarge)
            Text(
                text = stringResource(
                    R.string.peer_detail,
                    peer.device.kind,
                    peer.remoteAddress,
                ),
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
        }
    }
}

/** Springy swap between transfer states: starting, progress, saved and failed. */
@Composable
private fun <T> AnimatedStatus(target: T, content: @Composable (T) -> Unit) {
    val animations = LocalAnimationsEnabled.current
    val motion = MaterialTheme.motionScheme
    AnimatedContent(
        targetState = target,
        transitionSpec = {
            if (!animations) {
                EnterTransition.None togetherWith ExitTransition.None
            } else {
                (
                    fadeIn(motion.defaultEffectsSpec()) +
                        scaleIn(motion.defaultSpatialSpec(), initialScale = 0.94f)
                    ) togetherWith fadeOut(motion.fastEffectsSpec())
            }
        },
        content = { content(it) },
        label = "status",
    )
}

/** Wavy expressive progress while animations are on; a plain bar when they are removed. */
@Composable
private fun TransferProgress(progress: Float, modifier: Modifier = Modifier) {
    if (LocalAnimationsEnabled.current) {
        LinearWavyProgressIndicator(
            progress = { progress },
            modifier = modifier,
        )
    } else {
        LinearProgressIndicator(
            progress = { progress },
            modifier = modifier,
        )
    }
}

@Composable
private fun FileListRow(
    entry: FileEntry,
    modifier: Modifier = Modifier,
    onDownload: (String) -> Unit,
    onDeleteRequest: () -> Unit,
) {
    Surface(
        color = MaterialTheme.colorScheme.surfaceContainerLow,
        shape = MaterialTheme.shapes.large,
        modifier = modifier
            .fillMaxWidth()
            .padding(horizontal = 16.dp, vertical = 4.dp),
    ) {
        Row(
            modifier = Modifier.padding(start = 16.dp, end = 8.dp, top = 12.dp, bottom = 12.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Column(modifier = Modifier.weight(1f)) {
                Text(
                    text = entry.file.name,
                    style = MaterialTheme.typography.bodyLarge,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                )
                Text(
                    text = stringResource(
                        R.string.file_meta,
                        Formatter.formatShortFileSize(LocalContext.current, entry.file.size),
                        if (entry.file.direction == "download") {
                            stringResource(R.string.file_direction_download)
                        } else {
                            stringResource(R.string.file_direction_upload)
                        },
                    ),
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
                val date = formatFileDate(entry.file.createdAt)
                if (date.isNotEmpty()) {
                    Text(
                        text = date,
                        style = MaterialTheme.typography.labelSmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                }
                AnimatedStatus(entry.status) { status ->
                    when (status) {
                        TransferStatus.Downloading -> Column {
                            TransferProgress(
                                progress = entry.progress,
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .padding(top = 6.dp),
                            )
                            Text(
                                text = stringResource(
                                    R.string.file_downloading,
                                    (entry.progress * 100).toInt(),
                                ),
                                style = MaterialTheme.typography.labelMedium,
                                modifier = Modifier.padding(top = 4.dp),
                            )
                        }

                        TransferStatus.Saved -> Text(
                            text = stringResource(R.string.file_saved, entry.savedPath.orEmpty()),
                            style = MaterialTheme.typography.labelMedium,
                            color = MaterialTheme.colorScheme.primary,
                            modifier = Modifier.padding(top = 4.dp),
                        )

                        TransferStatus.Failed -> Text(
                            text = transferFailureText(entry.failure),
                            style = MaterialTheme.typography.labelMedium,
                            color = MaterialTheme.colorScheme.error,
                            modifier = Modifier.padding(top = 4.dp),
                        )

                        else -> Unit
                    }
                }
            }
            Column(horizontalAlignment = Alignment.End) {
                if (entry.file.direction == "download" &&
                    entry.status != TransferStatus.Downloading &&
                    entry.status != TransferStatus.Saved
                ) {
                    TextButton(onClick = { onDownload(entry.file.transferId) }) {
                        Text(
                            stringResource(
                                if (entry.status == TransferStatus.Failed) {
                                    R.string.action_retry
                                } else {
                                    R.string.action_download
                                },
                            ),
                        )
                    }
                }
                TextButton(
                    onClick = onDeleteRequest,
                    colors = ButtonDefaults.textButtonColors(
                        contentColor = MaterialTheme.colorScheme.error,
                    ),
                ) {
                    Text(stringResource(R.string.action_delete))
                }
            }
        }
    }
}

@Composable
private fun OfferRow(
    transfer: TransferState,
    modifier: Modifier = Modifier,
    onRetry: (String) -> Unit,
) {
    Surface(
        color = MaterialTheme.colorScheme.surfaceContainerLow,
        shape = MaterialTheme.shapes.large,
        modifier = modifier
            .fillMaxWidth()
            .padding(horizontal = 16.dp, vertical = 4.dp),
    ) {
        Row(
            modifier = Modifier.padding(horizontal = 16.dp, vertical = 12.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Column(modifier = Modifier.weight(1f)) {
                Text(
                    text = transfer.offer.name,
                    style = MaterialTheme.typography.bodyLarge,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                )
                Text(
                    text = Formatter.formatShortFileSize(LocalContext.current, transfer.offer.size),
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
                AnimatedStatus(transfer.status) { status ->
                    when (status) {
                        TransferStatus.Offered -> Text(
                            text = stringResource(R.string.file_starting),
                            style = MaterialTheme.typography.labelMedium,
                            modifier = Modifier.padding(top = 4.dp),
                        )

                        TransferStatus.Downloading -> Column {
                            TransferProgress(
                                progress = transfer.progress,
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .padding(top = 6.dp),
                            )
                            Text(
                                text = stringResource(
                                    R.string.file_downloading,
                                    (transfer.progress * 100).toInt(),
                                ),
                                style = MaterialTheme.typography.labelMedium,
                                modifier = Modifier.padding(top = 4.dp),
                            )
                        }

                        TransferStatus.Saved -> Text(
                            text = stringResource(
                                R.string.file_saved,
                                transfer.savedPath.orEmpty(),
                            ),
                            style = MaterialTheme.typography.labelMedium,
                            color = MaterialTheme.colorScheme.primary,
                            modifier = Modifier.padding(top = 4.dp),
                        )

                        TransferStatus.Failed -> Text(
                            text = transferFailureText(transfer.failure),
                            style = MaterialTheme.typography.labelMedium,
                            color = MaterialTheme.colorScheme.error,
                            modifier = Modifier.padding(top = 4.dp),
                        )

                        else -> Unit
                    }
                }
            }
            if (transfer.status == TransferStatus.Failed) {
                TextButton(
                    onClick = { onRetry(transfer.offer.transferId) },
                    modifier = Modifier.padding(start = 12.dp),
                ) {
                    Text(stringResource(R.string.action_retry))
                }
            }
        }
    }
}

@Composable
private fun UploadRow(upload: UploadState, modifier: Modifier = Modifier) {
    Surface(
        color = MaterialTheme.colorScheme.surfaceContainerLow,
        shape = MaterialTheme.shapes.large,
        modifier = modifier
            .fillMaxWidth()
            .padding(horizontal = 16.dp, vertical = 4.dp),
    ) {
        Column(
            modifier = Modifier
                .fillMaxWidth()
                .padding(horizontal = 16.dp, vertical = 12.dp),
        ) {
            Text(
                text = upload.name,
                style = MaterialTheme.typography.bodyLarge,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis,
            )
            Text(
                text = Formatter.formatShortFileSize(LocalContext.current, upload.size),
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
            AnimatedStatus(upload.status) { status ->
                when (status) {
                    TransferStatus.Offered -> Text(
                        text = stringResource(R.string.file_waiting_pc),
                        style = MaterialTheme.typography.labelMedium,
                        modifier = Modifier.padding(top = 4.dp),
                    )

                    TransferStatus.Uploading -> Column {
                        TransferProgress(
                            progress = upload.progress,
                            modifier = Modifier
                                .fillMaxWidth()
                                .padding(top = 6.dp),
                        )
                        Text(
                            text = stringResource(
                                R.string.file_uploading,
                                (upload.progress * 100).toInt(),
                            ),
                            style = MaterialTheme.typography.labelMedium,
                            modifier = Modifier.padding(top = 4.dp),
                        )
                    }

                    TransferStatus.Confirming -> Text(
                        text = stringResource(R.string.file_confirming),
                        style = MaterialTheme.typography.labelMedium,
                        modifier = Modifier.padding(top = 4.dp),
                    )

                    TransferStatus.Saved -> Text(
                        text = upload.savedPath?.let {
                            stringResource(R.string.file_saved_on_pc, it)
                        } ?: stringResource(R.string.file_saved_on_pc_unknown),
                        style = MaterialTheme.typography.labelMedium,
                        color = MaterialTheme.colorScheme.primary,
                        modifier = Modifier.padding(top = 4.dp),
                    )

                    TransferStatus.Failed -> Text(
                        text = transferFailureText(upload.failure),
                        style = MaterialTheme.typography.labelMedium,
                        color = MaterialTheme.colorScheme.error,
                        modifier = Modifier.padding(top = 4.dp),
                    )

                    else -> Unit
                }
            }
        }
    }
}

@Composable
private fun NotYetRow(label: Int) {
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .padding(horizontal = 16.dp, vertical = 8.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Text(
            text = stringResource(label),
            style = MaterialTheme.typography.bodyLarge,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
            modifier = Modifier.weight(1f),
        )
        Surface(
            color = MaterialTheme.colorScheme.surfaceContainerHighest,
            shape = MaterialTheme.shapes.small,
        ) {
            Text(
                text = stringResource(R.string.badge_not_yet),
                style = MaterialTheme.typography.labelMedium,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.padding(horizontal = 10.dp, vertical = 4.dp),
            )
        }
    }
}

@Composable
private fun MessageRow(message: ChatMessage, modifier: Modifier = Modifier) {
    Column(
        modifier = modifier
            .fillMaxWidth()
            .padding(horizontal = 16.dp, vertical = 4.dp),
        horizontalAlignment = if (message.mine) Alignment.End else Alignment.Start,
    ) {
        Text(
            text = if (message.mine) {
                stringResource(R.string.message_you)
            } else {
                message.fromName
            },
            style = MaterialTheme.typography.labelSmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
        )
        Surface(
            color = if (message.mine) {
                MaterialTheme.colorScheme.primaryContainer
            } else {
                MaterialTheme.colorScheme.surfaceContainerHighest
            },
            shape = if (message.mine) {
                MaterialTheme.shapes.large
            } else {
                MaterialTheme.shapes.large
            },
            modifier = Modifier
                .widthIn(max = 320.dp)
                .padding(top = 2.dp),
        ) {
            Text(
                text = message.text,
                style = MaterialTheme.typography.bodyMedium,
                modifier = Modifier.padding(horizontal = 14.dp, vertical = 10.dp),
            )
        }
        val time = formatMessageTime(message.sentAt)
        if (time.isNotEmpty()) {
            Text(
                text = time,
                style = MaterialTheme.typography.labelSmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
        }
    }
}
