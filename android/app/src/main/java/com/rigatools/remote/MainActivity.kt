package com.rigatools.remote

import android.Manifest
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.compose.animation.AnimatedContent
import androidx.compose.animation.EnterTransition
import androidx.compose.animation.ExitTransition
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.slideInHorizontally
import androidx.compose.animation.slideInVertically
import androidx.compose.animation.slideOutHorizontally
import androidx.compose.animation.slideOutVertically
import androidx.compose.animation.togetherWith
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.material3.ExperimentalMaterial3ExpressiveApi
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.SnackbarHostState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.core.content.ContextCompat
import androidx.lifecycle.viewmodel.compose.viewModel
import com.rigatools.remote.data.ThemeMode
import com.rigatools.remote.session.SessionService
import com.rigatools.remote.ui.ConnectScreen
import com.rigatools.remote.ui.SessionScreen
import com.rigatools.remote.ui.SettingsSheet
import com.rigatools.remote.ui.UpdateDialog
import com.rigatools.remote.ui.noticeText
import com.rigatools.remote.ui.scan.QrScannerScreen
import com.rigatools.remote.ui.theme.LocalAnimationsEnabled
import com.rigatools.remote.ui.theme.RigatoolsTheme
import com.rigatools.remote.update.UpdateStatus

class MainActivity : ComponentActivity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        setContent {
            RigatoolsApp()
        }
    }
}

@OptIn(ExperimentalMaterial3ExpressiveApi::class)
@Composable
fun RigatoolsApp(viewModel: AppViewModel = viewModel()) {
    val state by viewModel.ui.collectAsState()
    val update by viewModel.updateState.collectAsState()
    val context = LocalContext.current
    val darkTheme = when (state.themeMode) {
        ThemeMode.Auto -> isSystemInDarkTheme()
        ThemeMode.Light -> false
        ThemeMode.Dark -> true
    }
    val snackbarHostState = remember { SnackbarHostState() }
    var showSettings by rememberSaveable { mutableStateOf(false) }
    var showScanner by rememberSaveable { mutableStateOf(false) }
    var askedForNotifications by rememberSaveable { mutableStateOf(false) }
    val notificationPermission = rememberLauncherForActivityResult(
        ActivityResultContracts.RequestPermission(),
    ) { granted ->
        if (granted && state.screen == Screen.Session) {
            // Re-post now that the notification is visible.
            SessionService.start(context, state.welcome?.server?.name.orEmpty())
        }
    }
    val notice = state.notice
    val noticeMessage = if (notice != null) noticeText(notice) else null
    val showUpdateDialog = update.promptVisible && update.release != null

    LaunchedEffect(state.screen) {
        if (!askedForNotifications &&
            state.screen == Screen.Session &&
            Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
            ContextCompat.checkSelfPermission(
                context,
                Manifest.permission.POST_NOTIFICATIONS,
            ) != PackageManager.PERMISSION_GRANTED
        ) {
            askedForNotifications = true
            notificationPermission.launch(Manifest.permission.POST_NOTIFICATIONS)
        }
    }

    LaunchedEffect(update.status, update.downloadedPath) {
        if (update.status == UpdateStatus.ReadyToInstall && update.downloadedPath != null) {
            viewModel.installUpdate(context)
        }
    }

    RigatoolsTheme(darkTheme = darkTheme) {
        LaunchedEffect(notice) {
            if (notice != null && noticeMessage != null) {
                snackbarHostState.showSnackbar(noticeMessage)
                viewModel.clearNotice()
            }
        }

        val animations = LocalAnimationsEnabled.current
        val motion = MaterialTheme.motionScheme

        Box(modifier = Modifier.fillMaxSize()) {
            AnimatedContent(
                targetState = state.screen,
                transitionSpec = {
                    if (!animations) {
                        EnterTransition.None togetherWith ExitTransition.None
                    } else {
                        (
                            slideInHorizontally(motion.defaultSpatialSpec()) { it / 6 } +
                                fadeIn(motion.fastEffectsSpec())
                            ) togetherWith (
                            slideOutHorizontally(motion.fastSpatialSpec()) { -it / 6 } +
                                fadeOut(motion.fastEffectsSpec())
                            )
                    }
                },
                modifier = Modifier.fillMaxSize(),
                label = "screen",
            ) { screen ->
                when (screen) {
                    Screen.Connect -> ConnectScreen(
                        state = state,
                        snackbarHostState = snackbarHostState,
                        onHostChange = viewModel::onHostChange,
                        onPortChange = viewModel::onPortChange,
                        onTokenChange = viewModel::onTokenChange,
                        onScanQr = { showScanner = true },
                        onConnect = viewModel::connect,
                        onOpenSettings = { showSettings = true },
                    )

                    Screen.Session -> SessionScreen(
                        state = state,
                        snackbarHostState = snackbarHostState,
                        onSend = viewModel::sendMessage,
                        onRetryOffer = viewModel::download,
                        onRefreshFiles = viewModel::refreshFiles,
                        onDownloadFile = viewModel::downloadFile,
                        onDeleteFile = viewModel::deleteFile,
                        onUpload = viewModel::uploadFile,
                        onDisconnect = viewModel::disconnect,
                        onOpenSettings = { showSettings = true },
                    )
                }
            }

            // The scanner is a screen of its own: it rises over Connect and settles back down.
            AnimatedContent(
                targetState = showScanner,
                transitionSpec = {
                    if (!animations) {
                        EnterTransition.None togetherWith ExitTransition.None
                    } else {
                        (
                            slideInVertically(motion.defaultSpatialSpec()) { it / 3 } +
                                fadeIn(motion.fastEffectsSpec())
                            ) togetherWith (
                            slideOutVertically(motion.fastSpatialSpec()) { it / 3 } +
                                fadeOut(motion.fastEffectsSpec())
                            )
                    }
                },
                modifier = Modifier.fillMaxSize(),
                label = "scanner",
            ) { open ->
                if (open) {
                    QrScannerScreen(
                        onClose = { showScanner = false },
                        onScanned = { code ->
                            showScanner = false
                            viewModel.applyScan(code)
                        },
                    )
                }
            }
        }

        if (showSettings) {
            SettingsSheet(
                themeMode = state.themeMode,
                hasSavedToken = state.hasSavedToken,
                update = update,
                onThemeChange = viewModel::setTheme,
                onForgetToken = viewModel::forgetToken,
                onCheckForUpdates = viewModel::checkForUpdates,
                onShowUpdate = viewModel::showUpdatePrompt,
                onDismiss = { showSettings = false },
            )
        }

        if (showUpdateDialog) {
            UpdateDialog(
                state = update,
                onUpdate = viewModel::downloadUpdate,
                onInstall = { viewModel.installUpdate(context) },
                onOpenInstallSettings = { viewModel.openInstallSettings(context) },
                onDismiss = viewModel::dismissUpdate,
            )
        }
    }
}
