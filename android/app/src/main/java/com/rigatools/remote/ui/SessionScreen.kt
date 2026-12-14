package com.rigatools.remote.ui

import android.text.format.Formatter
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.material3.Button
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.SnackbarHost
import androidx.compose.material3.SnackbarHostState
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.rigatools.remote.AppUiState
import com.rigatools.remote.R
import com.rigatools.remote.net.TransferState
import com.rigatools.remote.net.TransferStatus
import com.rigatools.remote.protocol.ChatMessage
import com.rigatools.remote.protocol.Peer

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun SessionScreen(
    state: AppUiState,
    snackbarHostState: SnackbarHostState,
    onSend: (String) -> Unit,
    onDownload: (String) -> Unit,
    onDisconnect: () -> Unit,
    onOpenSettings: () -> Unit,
) {
    val welcome = state.welcome ?: return
    val listState = rememberLazyListState()
    val context = LocalContext.current
    val announcedDownloads = remember { mutableSetOf<String>() }
    var draft by rememberSaveable { mutableStateOf("") }

    val peers = state.peers.filter { it.peerId != welcome.session.peerId }

    LaunchedEffect(state.messages.size) {
        if (state.messages.isNotEmpty()) {
            val last = listState.layoutInfo.totalItemsCount - 1
            if (last >= 0) listState.animateScrollToItem(last)
        }
    }

    LaunchedEffect(state.transfers) {
        state.transfers
            .filter { it.status == TransferStatus.Saved && it.savedPath != null }
            .forEach { transfer ->
                if (announcedDownloads.add(transfer.offer.transferId)) {
                    snackbarHostState.showSnackbar(
                        context.getString(R.string.notice_saved_to, transfer.savedPath),
                    )
                }
            }
    }

    Scaffold(
        modifier = Modifier.fillMaxSize(),
        snackbarHost = { SnackbarHost(snackbarHostState) },
        topBar = {
            TopAppBar(
                title = {
                    Column {
                        Text(welcome.server.name, style = MaterialTheme.typography.titleMedium)
                        Text(
                            text = stringResource(R.string.session_connected),
                            style = MaterialTheme.typography.labelSmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                    }
                },
                actions = {
                    TextButton(onClick = onOpenSettings) {
                        Text(stringResource(R.string.action_settings))
                    }
                    TextButton(onClick = onDisconnect) {
                        Text(stringResource(R.string.action_disconnect))
                    }
                },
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
                    )
                }

                item(key = "peers-header") { SectionHeader(R.string.section_peers) }
                if (peers.isEmpty()) {
                    item(key = "peers-empty") { EmptyLine(R.string.peers_empty) }
                } else {
                    items(peers, key = { it.peerId }) { peer -> PeerRow(peer) }
                }

                item(key = "files-header") { SectionHeader(R.string.section_files) }
                if (state.transfers.isEmpty()) {
                    item(key = "files-empty") { EmptyLine(R.string.files_empty) }
                } else {
                    items(state.transfers, key = { it.offer.transferId }) { transfer ->
                        FileRow(transfer = transfer, onDownload = onDownload)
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
                    items(state.messages, key = { it.id }) { message -> MessageRow(message) }
                }
            }

            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .padding(horizontal = 12.dp, vertical = 8.dp),
                verticalAlignment = Alignment.Bottom,
            ) {
                OutlinedTextField(
                    value = draft,
                    onValueChange = { draft = it },
                    placeholder = { Text(stringResource(R.string.message_hint)) },
                    maxLines = 4,
                    modifier = Modifier.weight(1f),
                )
                Button(
                    onClick = {
                        if (draft.isNotBlank()) {
                            onSend(draft)
                            draft = ""
                        }
                    },
                    enabled = draft.isNotBlank(),
                    modifier = Modifier.padding(start = 8.dp),
                ) {
                    Text(stringResource(R.string.action_send))
                }
            }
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
) {
    Surface(
        color = MaterialTheme.colorScheme.secondaryContainer,
        shape = MaterialTheme.shapes.extraLarge,
        modifier = Modifier
            .fillMaxWidth()
            .padding(16.dp),
    ) {
        Column(modifier = Modifier.padding(20.dp)) {
            Text(
                text = stringResource(R.string.session_server, name),
                style = MaterialTheme.typography.titleMedium,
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
        modifier = Modifier.padding(start = 16.dp, end = 16.dp, top = 16.dp, bottom = 4.dp),
    )
}

@Composable
private fun EmptyLine(label: Int) {
    Text(
        text = stringResource(label),
        style = MaterialTheme.typography.bodyMedium,
        color = MaterialTheme.colorScheme.onSurfaceVariant,
        modifier = Modifier.padding(horizontal = 16.dp, vertical = 4.dp),
    )
}

@Composable
private fun PeerRow(peer: Peer) {
    Row(
        modifier = Modifier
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

@Composable
private fun FileRow(transfer: TransferState, onDownload: (String) -> Unit) {
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .padding(horizontal = 16.dp, vertical = 6.dp),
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
            when (transfer.status) {
                TransferStatus.Downloading -> {
                    LinearProgressIndicator(
                        progress = { transfer.progress },
                        modifier = Modifier
                            .fillMaxWidth()
                            .padding(top = 4.dp),
                    )
                    Text(
                        text = stringResource(R.string.file_downloading, (transfer.progress * 100).toInt()),
                        style = MaterialTheme.typography.labelSmall,
                        modifier = Modifier.padding(top = 2.dp),
                    )
                }

                TransferStatus.Saved -> Text(
                    text = stringResource(R.string.file_saved, transfer.savedPath.orEmpty()),
                    style = MaterialTheme.typography.labelSmall,
                    color = MaterialTheme.colorScheme.primary,
                    modifier = Modifier.padding(top = 2.dp),
                )

                TransferStatus.Failed -> Text(
                    text = stringResource(R.string.file_failed, transfer.failure.orEmpty()),
                    style = MaterialTheme.typography.labelSmall,
                    color = MaterialTheme.colorScheme.error,
                    modifier = Modifier.padding(top = 2.dp),
                )

                TransferStatus.Offered -> Unit
            }
        }
        when (transfer.status) {
            TransferStatus.Offered -> Button(
                onClick = { onDownload(transfer.offer.transferId) },
                modifier = Modifier.padding(start = 12.dp),
            ) {
                Text(stringResource(R.string.action_download))
            }

            TransferStatus.Failed -> TextButton(
                onClick = { onDownload(transfer.offer.transferId) },
                modifier = Modifier.padding(start = 12.dp),
            ) {
                Text(stringResource(R.string.action_retry))
            }

            else -> Unit
        }
    }
}

@Composable
private fun NotYetRow(label: Int) {
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .alpha(0.6f)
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
                modifier = Modifier.padding(horizontal = 8.dp, vertical = 4.dp),
            )
        }
    }
}

@Composable
private fun MessageRow(message: ChatMessage) {
    Column(
        modifier = Modifier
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
            shape = MaterialTheme.shapes.large,
            modifier = Modifier
                .widthIn(max = 320.dp)
                .padding(top = 2.dp),
        ) {
            Text(
                text = message.text,
                style = MaterialTheme.typography.bodyMedium,
                modifier = Modifier.padding(horizontal = 12.dp, vertical = 8.dp),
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
