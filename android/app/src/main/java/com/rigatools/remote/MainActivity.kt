package com.rigatools.remote

import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.material3.ExperimentalMaterial3ExpressiveApi
import androidx.compose.material3.MaterialExpressiveTheme
import androidx.compose.material3.MotionScheme
import androidx.compose.material3.SnackbarHostState
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.runtime.collectAsState
import androidx.lifecycle.viewmodel.compose.viewModel
import com.rigatools.remote.data.ThemeMode
import com.rigatools.remote.ui.ConnectScreen
import com.rigatools.remote.ui.SessionScreen
import com.rigatools.remote.ui.SettingsSheet
import com.rigatools.remote.ui.noticeText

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
    val darkTheme = when (state.themeMode) {
        ThemeMode.Auto -> isSystemInDarkTheme()
        ThemeMode.Light -> false
        ThemeMode.Dark -> true
    }
    val snackbarHostState = remember { SnackbarHostState() }
    var showSettings by rememberSaveable { mutableStateOf(false) }
    val notice = state.notice
    val noticeMessage = if (notice != null) noticeText(notice) else null

    MaterialExpressiveTheme(
        colorScheme = if (darkTheme) darkColorScheme() else lightColorScheme(),
        motionScheme = MotionScheme.expressive(),
    ) {
        LaunchedEffect(notice) {
            if (notice != null && noticeMessage != null) {
                snackbarHostState.showSnackbar(noticeMessage)
                viewModel.clearNotice()
            }
        }

        when (state.screen) {
            Screen.Connect -> ConnectScreen(
                state = state,
                snackbarHostState = snackbarHostState,
                onHostChange = viewModel::onHostChange,
                onPortChange = viewModel::onPortChange,
                onTokenChange = viewModel::onTokenChange,
                onConnect = viewModel::connect,
                onOpenSettings = { showSettings = true },
            )

            Screen.Session -> SessionScreen(
                state = state,
                snackbarHostState = snackbarHostState,
                onSend = viewModel::sendMessage,
                onDownload = viewModel::download,
                onDisconnect = viewModel::disconnect,
                onOpenSettings = { showSettings = true },
            )
        }

        if (showSettings) {
            SettingsSheet(
                themeMode = state.themeMode,
                hasSavedToken = state.hasSavedToken,
                onThemeChange = viewModel::setTheme,
                onForgetToken = viewModel::forgetToken,
                onDismiss = { showSettings = false },
            )
        }
    }
}
